using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    public void ReadPixels(Box2i rectangle, Span<byte> rgba8)
    {
        if (!_inFrame || _commands.InPass)
            throw new InvalidOperationException("ReadPixels requires an open frame outside a render pass.");

        var lastSize = _commands.LastPassSize;
        var (min, max, size) = (rectangle.Min, rectangle.Max, rectangle.Size);
        if (min.X < 0 || min.Y < 0 || max.X > lastSize.X || max.Y > lastSize.Y)
            throw new ArgumentOutOfRangeException(nameof(rectangle), "The rectangle must lie inside the last pass target.");
        if (size.X <= 0 || size.Y <= 0) return;

        var requiredBytes = size.X * size.Y * 4;
        if (rgba8.Length < requiredBytes)
            throw new ArgumentException("Destination span is too small for the requested rectangle.", nameof(rgba8));

        var (srcImg, srcFmt, srcLayout, srcStage, srcAccess) = _commands.GetLastPassTargetForRead();
        if (srcImg == VkImage.Zero) return;

        var bpp = srcFmt switch
        {
            VkFormat.FormatR32g32b32a32Sfloat => 16,
            VkFormat.FormatR16g16b16a16Sfloat => 8,
            _ => 4
        };
        var stagingBytes = (ulong)(size.X * size.Y * bpp);

        var bufInfo = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = stagingBytes,
            usage = VkBufferUsageFlagBits.BufferUsageTransferDstBit,
            sharingMode = VkSharingMode.SharingModeExclusive
        };
        VkBuffer stagingBuf;
        Check(Vk.CreateBuffer(_device, &bufInfo, null, &stagingBuf), "vkCreateBuffer(readback)");
        var stagingAlloc = Allocator!.AllocateBuffer(stagingBuf, MemoryPlacement.HostCached, deviceAddress: false);
        Check(Vk.BindBufferMemory(_device, stagingBuf, stagingAlloc.Memory, stagingAlloc.Offset),
            "vkBindBufferMemory(readback)");

        try
        {
            var cmd = _commands.MainCommandBuffer;
            var toSrc = new VkImageMemoryBarrier2
            {
                sType = VkStructureType.StructureTypeImageMemoryBarrier2,
                srcStageMask = srcStage,
                srcAccessMask = srcAccess,
                dstStageMask = VkPipelineStageFlagBits2.PipelineStage2CopyBit,
                dstAccessMask = VkAccessFlagBits2.Access2TransferReadBit,
                oldLayout = srcLayout,
                newLayout = VkImageLayout.ImageLayoutTransferSrcOptimal,
                image = srcImg,
                subresourceRange = new VkImageSubresourceRange
                {
                    aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                    levelCount = 1,
                    layerCount = 1
                }
            };
            var dep1 = new VkDependencyInfo
            {
                sType = VkStructureType.StructureTypeDependencyInfo,
                imageMemoryBarrierCount = 1,
                pImageMemoryBarriers = &toSrc
            };
            Vk.CmdPipelineBarrier2(cmd, &dep1);

            var copyRegion = new VkBufferImageCopy
            {
                bufferOffset = 0,
                bufferRowLength = 0,
                bufferImageHeight = 0,
                imageSubresource = new VkImageSubresourceLayers
                {
                    aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                    mipLevel = 0,
                    baseArrayLayer = 0,
                    layerCount = 1
                },
                imageOffset = new VkOffset3D { x = min.X, y = min.Y, z = 0 },
                imageExtent = new VkExtent3D { width = (uint)size.X, height = (uint)size.Y, depth = 1 }
            };
            Vk.CmdCopyImageToBuffer(cmd, srcImg, VkImageLayout.ImageLayoutTransferSrcOptimal, stagingBuf, 1, &copyRegion);

            var hostBarrier = new VkMemoryBarrier2
            {
                sType = VkStructureType.StructureTypeMemoryBarrier2,
                srcStageMask = VkPipelineStageFlagBits2.PipelineStage2CopyBit,
                srcAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
                dstStageMask = VkPipelineStageFlagBits2.PipelineStage2HostBit,
                dstAccessMask = VkAccessFlagBits2.Access2HostReadBit
            };
            var restoreLayout = _commands.LastPassTarget is null
                ? VkImageLayout.ImageLayoutColorAttachmentOptimal
                : VkImageLayout.ImageLayoutShaderReadOnlyOptimal;
            var restoreStage = _commands.LastPassTarget is null
                ? VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit
                : VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit;
            var restoreAccess = _commands.LastPassTarget is null
                ? VkAccessFlagBits2.Access2ColorAttachmentWriteBit
                : VkAccessFlagBits2.Access2ShaderReadBit;
            var toBack = new VkImageMemoryBarrier2
            {
                sType = VkStructureType.StructureTypeImageMemoryBarrier2,
                srcStageMask = VkPipelineStageFlagBits2.PipelineStage2CopyBit,
                srcAccessMask = VkAccessFlagBits2.Access2TransferReadBit,
                dstStageMask = restoreStage,
                dstAccessMask = restoreAccess,
                oldLayout = VkImageLayout.ImageLayoutTransferSrcOptimal,
                newLayout = restoreLayout,
                image = srcImg,
                subresourceRange = new VkImageSubresourceRange
                {
                    aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                    levelCount = 1,
                    layerCount = 1
                }
            };
            var dep2 = new VkDependencyInfo
            {
                sType = VkStructureType.StructureTypeDependencyInfo,
                memoryBarrierCount = 1,
                pMemoryBarriers = &hostBarrier,
                imageMemoryBarrierCount = 1,
                pImageMemoryBarriers = &toBack
            };
            Vk.CmdPipelineBarrier2(cmd, &dep2);
            _commands.UpdateLastPassTargetState(restoreLayout, restoreStage, restoreAccess);

            _commands.InFrameEndSubmit = false;
            var waitVal = SubmitCurrentCommandBuffers();
            _commands.InFrameEndSubmit = true;
            WaitForTimeline(waitVal);

            ConvertToRgba8(stagingAlloc.MappedPtr, srcFmt, rgba8, size.X * size.Y);

            // Reset command pools & start fresh command buffer for the remainder of the frame.
            HasRecordedUploadsThisFrame = false;
            CurrentFrame.ResetCommandPools();
            _commands.ResumeAfterReadPixels();
        }
        finally
        {
            Vk.DestroyBuffer(_device, stagingBuf, null);
            Allocator!.Free(stagingAlloc);
        }
    }

    private static void ConvertToRgba8(byte* src, VkFormat format, Span<byte> rgba8, int pixelCount)
    {
        switch (format)
        {
            case VkFormat.FormatB8g8r8a8Unorm:
                for (var i = 0; i < pixelCount; i++)
                {
                    var off = i * 4;
                    rgba8[off + 0] = src[off + 2];
                    rgba8[off + 1] = src[off + 1];
                    rgba8[off + 2] = src[off + 0];
                    rgba8[off + 3] = src[off + 3];
                }

                break;
            case VkFormat.FormatR32g32b32a32Sfloat:
            {
                var pF = (float*)src;
                for (var i = 0; i < pixelCount; i++)
                {
                    var off = i * 4;
                    rgba8[off + 0] = (byte)Math.Clamp(pF[off + 0] * 255f + 0.5f, 0f, 255f);
                    rgba8[off + 1] = (byte)Math.Clamp(pF[off + 1] * 255f + 0.5f, 0f, 255f);
                    rgba8[off + 2] = (byte)Math.Clamp(pF[off + 2] * 255f + 0.5f, 0f, 255f);
                    rgba8[off + 3] = (byte)Math.Clamp(pF[off + 3] * 255f + 0.5f, 0f, 255f);
                }

                break;
            }
            case VkFormat.FormatR16g16b16a16Sfloat:
            {
                var pH = (Half*)src;
                for (var i = 0; i < pixelCount * 4; i++)
                    rgba8[i] = (byte)Math.Clamp((float)pH[i] * 255f + 0.5f, 0f, 255f);
                break;
            }
            default:
                fixed (byte* pDst = rgba8)
                    Buffer.MemoryCopy(src, pDst, rgba8.Length, pixelCount * 4);
                break;
        }
    }
}
