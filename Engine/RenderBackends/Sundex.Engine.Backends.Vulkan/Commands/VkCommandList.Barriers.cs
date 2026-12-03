using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    internal void EmitUploadBarrier()
    {
        if (_uploadBarrierEmitted) return;
        _uploadBarrierEmitted = true;
        var memBarrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            srcAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2VertexInputBit
                           | VkPipelineStageFlagBits2.PipelineStage2VertexShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            dstAccessMask = VkAccessFlagBits2.Access2VertexAttributeReadBit
                            | VkAccessFlagBits2.Access2IndexReadBit
                            | VkAccessFlagBits2.Access2UniformReadBit
                            | VkAccessFlagBits2.Access2ShaderReadBit
                            | VkAccessFlagBits2.Access2TransferReadBit
                            | VkAccessFlagBits2.Access2TransferWriteBit
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &memBarrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
    }

    private void EnsureBufferReadable(VkBufferResource res, VkPipelineStageFlagBits2 dstStage,
        VkAccessFlagBits2 dstAccess)
    {
        if (res.LastWriteAccess == 0) return;
        // Buffers are only written outside passes, and BeginPass flushed every pending write with a global
        // barrier. A buffer barrier isn't allowed inside dynamic rendering anyway.
        if (InPass)
        {
            res.LastWriteAccess = 0;
            return;
        }

        var barrier = new VkBufferMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeBufferMemoryBarrier2,
            srcStageMask = res.LastWriteStage,
            srcAccessMask = res.LastWriteAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            buffer = res.ActiveBuffer,
            offset = 0,
            size = ulong.MaxValue
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            bufferMemoryBarrierCount = 1,
            pBufferMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
        res.LastWriteAccess = 0;
    }

    private void MarkBufferWritten(VkBufferResource res, VkPipelineStageFlagBits2 stage, VkAccessFlagBits2 access)
    {
        res.LastWriteStage = stage;
        res.LastWriteAccess = access;
        _pendingBufWriteStage |= stage;
        _pendingBufWriteAccess |= access;
    }

    private void FlushPendingBufferBarriersForPass()
    {
        if (_pendingBufWriteAccess == 0) return;
        var memBarrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = _pendingBufWriteStage,
            srcAccessMask = _pendingBufWriteAccess,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2DrawIndirectBit
                           | VkPipelineStageFlagBits2.PipelineStage2IndexInputBit
                           | VkPipelineStageFlagBits2.PipelineStage2VertexInputBit
                           | VkPipelineStageFlagBits2.PipelineStage2VertexShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit
                           | VkPipelineStageFlagBits2.PipelineStage2AllGraphicsBit,
            dstAccessMask = VkAccessFlagBits2.Access2IndirectCommandReadBit
                            | VkAccessFlagBits2.Access2IndexReadBit
                            | VkAccessFlagBits2.Access2VertexAttributeReadBit
                            | VkAccessFlagBits2.Access2UniformReadBit
                            | VkAccessFlagBits2.Access2ShaderReadBit
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &memBarrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
        _pendingBufWriteStage = 0;
        _pendingBufWriteAccess = 0;
    }

    private void TransitionRawImage(
        VkImage image,
        VkImageLayout oldLayout,
        VkImageLayout newLayout,
        VkPipelineStageFlagBits2 srcStage,
        VkAccessFlagBits2 srcAccess,
        VkPipelineStageFlagBits2 dstStage,
        VkAccessFlagBits2 dstAccess)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            image = image,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                levelCount = 1,
                layerCount = 1
            }
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
    }
}
