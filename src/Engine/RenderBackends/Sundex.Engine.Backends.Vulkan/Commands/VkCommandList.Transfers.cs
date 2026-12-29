using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    public void CopyBuffer(GpuBuffer source, int sourceOffset, GpuBuffer destination, int destinationOffset,
        int byteCount)
    {
        RequireOutsidePass();
        if (byteCount <= 0) return;
        var srcRes = PrepareBuffer(source, source.Usage);
        var dstRes = PrepareBuffer(destination, destination.Usage);
        EnsureBufferReadable(srcRes, VkPipelineStageFlagBits2.PipelineStage2CopyBit,
            VkAccessFlagBits2.Access2TransferReadBit);
        EnsureBufferReadable(dstRes, VkPipelineStageFlagBits2.PipelineStage2CopyBit,
            VkAccessFlagBits2.Access2TransferWriteBit);

        var region = new VkBufferCopy
        {
            srcOffset = (ulong)sourceOffset,
            dstOffset = (ulong)destinationOffset,
            size = (ulong)byteCount
        };
        Vk.CmdCopyBuffer(MainCommandBuffer, srcRes.ActiveBuffer, dstRes.ActiveBuffer, 1, &region);
        MarkBufferWritten(dstRes, VkPipelineStageFlagBits2.PipelineStage2CopyBit,
            VkAccessFlagBits2.Access2TransferWriteBit);
    }

    public void CopyToReadback(GpuBuffer source, int sourceOffset, ReadbackBuffer destination, int byteCount)
    {
        RequireOutsidePass();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(byteCount, destination.ByteSize);
        if (byteCount <= 0) return;
        var srcRes = PrepareBuffer(source, source.Usage);
        EnsureBufferReadable(srcRes, VkPipelineStageFlagBits2.PipelineStage2CopyBit,
            VkAccessFlagBits2.Access2TransferReadBit);

        VkReadbackResource rbRes;
        lock (destination.Backing)
        {
            rbRes = destination.Backing.Get<VkReadbackResource>(device)
                    ?? destination.Backing.Set(device, new VkReadbackResource(device, destination.ByteSize));
            destination.ReadbackImpl = rbRes;
        }

        var region = new VkBufferCopy
        {
            srcOffset = (ulong)sourceOffset,
            dstOffset = 0,
            size = (ulong)byteCount
        };
        Vk.CmdCopyBuffer(MainCommandBuffer, srcRes.ActiveBuffer, rbRes.Buffer, 1, &region);

        var hostBarrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = VkPipelineStageFlagBits2.PipelineStage2CopyBit,
            srcAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2HostBit,
            dstAccessMask = VkAccessFlagBits2.Access2HostReadBit
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &hostBarrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
        device.TrackPendingReadback(rbRes);
    }

    public void FillBuffer(GpuBuffer buffer, int byteOffset, int byteCount, uint value)
    {
        RequireOutsidePass();
        if (byteCount <= 0) return;
        var res = PrepareBuffer(buffer, buffer.Usage);
        EnsureBufferReadable(res, VkPipelineStageFlagBits2.PipelineStage2ClearBit,
            VkAccessFlagBits2.Access2TransferWriteBit);
        Vk.CmdFillBuffer(MainCommandBuffer, res.ActiveBuffer, (ulong)byteOffset, (ulong)byteCount, value);
        MarkBufferWritten(res, VkPipelineStageFlagBits2.PipelineStage2ClearBit,
            VkAccessFlagBits2.Access2TransferWriteBit);
    }

    public void ClearTexture(GPUTexture texture, Vector4 color)
    {
        RequireOutsidePass();
        lock (texture.Backing)
        {
            var res = texture.Backing.Get<VkTextureResource>(device)
                      ?? texture.Backing.Set(device, new VkTextureResource(device));
            res.Prepare(texture, this);
            res.Transition(MainCommandBuffer, VkImageLayout.ImageLayoutGeneral,
                VkPipelineStageFlagBits2.PipelineStage2ClearBit, VkAccessFlagBits2.Access2TransferWriteBit);
            var value = new VkClearColorValue();
            value.float32[0] = color.X;
            value.float32[1] = color.Y;
            value.float32[2] = color.Z;
            value.float32[3] = color.W;
            var range = new VkImageSubresourceRange
            {
                aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                levelCount = res.MipLevels,
                layerCount = res.Layers
            };
            Vk.CmdClearColorImage(MainCommandBuffer, res.ImageHandle, VkImageLayout.ImageLayoutGeneral, &value, 1, &range);
        }
        if (texture.Usage.HasFlag(TextureUsage.Sampled)) _writtenStorageImages.Add(texture);
    }
}
