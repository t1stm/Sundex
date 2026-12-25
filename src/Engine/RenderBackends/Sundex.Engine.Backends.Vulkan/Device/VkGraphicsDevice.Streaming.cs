using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    private ulong _transferTimelineValue;
    private VkCommandPool _transferPool;
    private readonly List<PendingStream> _pendingStreams = [];

    private sealed class PendingStream
    {
        public required VkTextureResource Resource;
        public required VkCommandBuffer CommandBuffer;
        public required VkBuffer StagingBuffer;
        public required VkMemoryAllocation StagingAlloc;
        public required ulong TimelineValue;
    }

    public void Preload(GPUTexture texture)
    {
        VkTextureResource texRes;
        StreamingTextureUploader uploader;
        lock (texture.Backing)
        {
            texRes = texture.Backing.Get<VkTextureResource>(this)
                  ?? texture.Backing.Set(this, new VkTextureResource(this));
            uploader = new StreamingTextureUploader(texRes);
            texRes.EnsureAllocated(texture, concurrentTransfer: true);
            if (!texture.Upload(uploader))
            {
                texRes.IsStreamedResident = true;
                return;
            }
            texRes.IsStreamedResident = false;
        }

        var totalBytes = uploader.TotalBytes;
        var stgInfo = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = (ulong)Math.Max(16, totalBytes),
            usage = VkBufferUsageFlagBits.BufferUsageTransferSrcBit,
            sharingMode = VkSharingMode.SharingModeExclusive
        };
        VkBuffer stgBuf;
        Check(Vk.CreateBuffer(_device, &stgInfo, null, &stgBuf), "vkCreateBuffer(preloadStaging)");
        var stgAlloc = Allocator!.AllocateBuffer(stgBuf, MemoryPlacement.Host);
        Check(Vk.BindBufferMemory(_device, stgBuf, stgAlloc.Memory, stgAlloc.Offset), "vkBindBufferMemory(preloadStaging)");

        var regions = stackalloc VkBufferImageCopy[uploader.Regions.Count];
        var cursor = 0;
        for (var i = 0; i < uploader.Regions.Count; i++)
        {
            var r = uploader.Regions[i];
            fixed (byte* pSrc = r.Data)
                Buffer.MemoryCopy(pSrc, stgAlloc.MappedPtr + cursor, r.Data.Length, r.Data.Length);
            regions[i] = new VkBufferImageCopy
            {
                bufferOffset = (ulong)cursor,
                bufferRowLength = 0,
                bufferImageHeight = 0,
                imageSubresource = new VkImageSubresourceLayers
                {
                    aspectMask = texRes.Aspect,
                    mipLevel = (uint)r.Mip,
                    baseArrayLayer = (uint)r.Layer,
                    layerCount = 1
                },
                imageOffset = default,
                imageExtent = new VkExtent3D
                {
                    width = (uint)Math.Max(1, texture.Width >> r.Mip),
                    height = (uint)Math.Max(1, texture.Height >> r.Mip),
                    depth = 1
                }
            };
            cursor += (r.Data.Length + 15) & ~15;
        }

        VkCommandBuffer cmd;
        var allocInfo = new VkCommandBufferAllocateInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferAllocateInfo,
            commandPool = _transferPool,
            level = VkCommandBufferLevel.CommandBufferLevelPrimary,
            commandBufferCount = 1
        };
        Check(Vk.AllocateCommandBuffers(_device, &allocInfo, &cmd), "vkAllocateCommandBuffers(preload)");

        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
        };
        Check(Vk.BeginCommandBuffer(cmd, &begin), "vkBeginCommandBuffer(preload)");

        var toDst = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = VkPipelineStageFlagBits2.PipelineStage2TopOfPipeBit,
            srcAccessMask = 0,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            dstAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
            oldLayout = VkImageLayout.ImageLayoutUndefined,
            newLayout = VkImageLayout.ImageLayoutTransferDstOptimal,
            srcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            dstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            image = texRes.ImageHandle,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = texRes.Aspect,
                baseMipLevel = 0,
                levelCount = texRes.MipLevels,
                baseArrayLayer = 0,
                layerCount = texRes.Layers
            }
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &toDst
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);
        Vk.CmdCopyBufferToImage(cmd, stgBuf, texRes.ImageHandle, VkImageLayout.ImageLayoutTransferDstOptimal,
            (uint)uploader.Regions.Count, regions);
        Check(Vk.EndCommandBuffer(cmd), "vkEndCommandBuffer(preload)");

        var sigVal = ++_transferTimelineValue;
        var cmdInfo = new VkCommandBufferSubmitInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferSubmitInfo,
            commandBuffer = cmd
        };
        var sigInfo = new VkSemaphoreSubmitInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
            semaphore = _transferTimeline,
            value = sigVal,
            stageMask = VkPipelineStageFlagBits2.PipelineStage2TransferBit
        };
        var submit = new VkSubmitInfo2
        {
            sType = VkStructureType.StructureTypeSubmitInfo2,
            commandBufferInfoCount = 1,
            pCommandBufferInfos = &cmdInfo,
            signalSemaphoreInfoCount = 1,
            pSignalSemaphoreInfos = &sigInfo
        };
        Check(Vk.QueueSubmit2(_transferQueue, 1, &submit, VkFence.Zero), "vkQueueSubmit2(preload)");

        _pendingStreams.Add(new PendingStream
        {
            Resource = texRes,
            CommandBuffer = cmd,
            StagingBuffer = stgBuf,
            StagingAlloc = stgAlloc,
            TimelineValue = sigVal
        });
    }

    public bool IsResident(GPUTexture texture)
    {
        lock (texture.Backing)
        {
            var texRes = texture.Backing.Get<VkTextureResource>(this);
            return texRes is not null && texRes.IsStreamedResident;
        }
    }

    private void FlushCompletedStreams()
    {
        if (_pendingStreams.Count == 0) return;
        ulong completed = 0;
        Check(Vk.GetSemaphoreCounterValue(_device, _transferTimeline, &completed), "vkGetSemaphoreCounterValue(transfer)");

        for (var i = _pendingStreams.Count - 1; i >= 0; i--)
        {
            var ps = _pendingStreams[i];
            if (ps.TimelineValue > completed) continue;

            var toShader = new VkImageMemoryBarrier2
            {
                sType = VkStructureType.StructureTypeImageMemoryBarrier2,
                srcStageMask = VkPipelineStageFlagBits2.PipelineStage2TopOfPipeBit,
                srcAccessMask = 0,
                dstStageMask = VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                dstAccessMask = VkAccessFlagBits2.Access2ShaderReadBit,
                oldLayout = VkImageLayout.ImageLayoutTransferDstOptimal,
                newLayout = VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                srcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                dstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                image = ps.Resource.ImageHandle,
                subresourceRange = new VkImageSubresourceRange
                {
                    aspectMask = ps.Resource.Aspect,
                    baseMipLevel = 0,
                    levelCount = ps.Resource.MipLevels,
                    baseArrayLayer = 0,
                    layerCount = ps.Resource.Layers
                }
            };
            var dep = new VkDependencyInfo
            {
                sType = VkStructureType.StructureTypeDependencyInfo,
                imageMemoryBarrierCount = 1,
                pImageMemoryBarriers = &toShader
            };
            Vk.CmdPipelineBarrier2(_commands.MainCommandBuffer, &dep);
            ps.Resource.UpdateLayoutState(
                VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                VkAccessFlagBits2.Access2ShaderReadBit);
            ps.Resource.IsStreamedResident = true;

            var cmdToFree = ps.CommandBuffer;
            var bufToFree = ps.StagingBuffer;
            var allocToFree = ps.StagingAlloc;
            var tp = _transferPool;
            Retire(() =>
            {
                var c = cmdToFree;
                Vk.FreeCommandBuffers(_device, tp, 1, &c);
                Vk.DestroyBuffer(_device, bufToFree, null);
                Allocator?.Free(allocToFree);
            });
            _pendingStreams.RemoveAt(i);
        }
    }

    private sealed class StreamingTextureUploader(VkTextureResource texture) : ITextureUploader
    {
        public readonly List<(int Mip, int Layer, byte[] Data)> Regions = [];
        public int TotalBytes { get; private set; }

        public void Upload<TPixel>(ImageFrame<TPixel> frame, Rectangle region)
            where TPixel : unmanaged, IPixel, IPixel<TPixel>
        {
            var rgba = new byte[frame.Width * frame.Height * 4];
            frame.CopyPixelDataTo(MemoryMarshal.Cast<byte, TPixel>(rgba.AsSpan()));
            UploadRaw(0, 0, rgba);
        }

        public void UploadRaw(int mip, int layer, ReadOnlySpan<byte> data)
        {
            data = texture.ImageData(mip, data);
            Regions.Add((mip, layer, [.. data]));
            TotalBytes += (data.Length + 15) & ~15;
        }
    }
}
