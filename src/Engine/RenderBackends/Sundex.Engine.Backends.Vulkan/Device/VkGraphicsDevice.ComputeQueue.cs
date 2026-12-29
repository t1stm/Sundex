using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    // What a queue without graphics can wait for, of the stages that the backend uses.
    private const VkPipelineStageFlagBits2 ComputeQueueStages =
        VkPipelineStageFlagBits2.PipelineStage2TopOfPipeBit
        | VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit
        | VkPipelineStageFlagBits2.PipelineStage2DrawIndirectBit
        | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
        | VkPipelineStageFlagBits2.PipelineStage2AllTransferBit
        | VkPipelineStageFlagBits2.PipelineStage2CopyBit
        | VkPipelineStageFlagBits2.PipelineStage2ClearBit
        | VkPipelineStageFlagBits2.PipelineStage2HostBit
        | VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit;

    /// <summary>The command buffer that is being recorded for the compute queue, if any.</summary>
    internal VkCommandBuffer ComputeCommandBuffer { get; set; }

    /// <summary>
    ///     Writes the queue families, up to 3, that a resource has to be shared between, and returns how many. 0 leaves it to the
    ///     graphics queue. With async compute, everything is shared: both queues read the same materials, vertices and depth at
    ///     the same time, which an ownership transfer doesn't allow.
    /// </summary>
    internal uint SharingFamilies(uint* families, bool transfer = false)
    {
        var count = 1u;
        families[0] = GraphicsFamily;
        if (HasAsyncComputeQueue && ComputeFamily != GraphicsFamily) families[count++] = ComputeFamily;
        if (transfer && HasTransferQueue && TransferFamily != GraphicsFamily && TransferFamily != families[count - 1])
            families[count++] = TransferFamily;
        return count > 1 ? count : 0;
    }

    /// <summary>
    ///     Records a barrier. Resources remember the stages that used them last on the graphics queue, and name the ones that may
    ///     read them next, which aren't all allowed in a command buffer of the compute queue.
    /// </summary>
    internal void PipelineBarrier(VkCommandBuffer commands, VkDependencyInfo* dependency)
    {
        if (ComputeCommandBuffer != VkCommandBuffer.Zero && commands == ComputeCommandBuffer)
        {
            for (var i = 0; i < dependency->memoryBarrierCount; i++)
            {
                ref var b = ref dependency->pMemoryBarriers[i];
                (b.srcStageMask, b.srcAccessMask) = ForComputeQueue(b.srcStageMask, b.srcAccessMask);
                (b.dstStageMask, b.dstAccessMask) = ForComputeQueue(b.dstStageMask, b.dstAccessMask);
            }
            for (var i = 0; i < dependency->bufferMemoryBarrierCount; i++)
            {
                ref var b = ref dependency->pBufferMemoryBarriers[i];
                (b.srcStageMask, b.srcAccessMask) = ForComputeQueue(b.srcStageMask, b.srcAccessMask);
                (b.dstStageMask, b.dstAccessMask) = ForComputeQueue(b.dstStageMask, b.dstAccessMask);
            }
            for (var i = 0; i < dependency->imageMemoryBarrierCount; i++)
            {
                ref var b = ref dependency->pImageMemoryBarriers[i];
                (b.srcStageMask, b.srcAccessMask) = ForComputeQueue(b.srcStageMask, b.srcAccessMask);
                (b.dstStageMask, b.dstAccessMask) = ForComputeQueue(b.dstStageMask, b.dstAccessMask);
            }
        }
        Vk.CmdPipelineBarrier2(commands, dependency);
    }

    /// <summary>The same barrier side for a queue without graphics: everything, when it names a stage that only graphics has.</summary>
    internal static (VkPipelineStageFlagBits2 Stages, VkAccessFlagBits2 Access) ForComputeQueue(
        VkPipelineStageFlagBits2 stages, VkAccessFlagBits2 access)
    {
        if ((stages & ~ComputeQueueStages) == 0) return (stages, access);
        // All commands also reaches the semaphore that the batch waits for, which is what the graphics stages were done by.
        return (VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit,
            access == 0 ? 0 : VkAccessFlagBits2.Access2MemoryReadBit | VkAccessFlagBits2.Access2MemoryWriteBit);
    }
}
