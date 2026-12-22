using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkTextureResource
{
    internal void UpdateLayoutState(VkImageLayout layout, VkPipelineStageFlagBits2 stage, VkAccessFlagBits2 access)
    {
        CurrentLayout = layout;
        LastStage = stage;
        LastAccess = access;
    }

    internal void Transition(
        VkCommandBuffer cmd,
        VkImageLayout newLayout,
        VkPipelineStageFlagBits2 dstStage,
        VkAccessFlagBits2 dstAccess)
    {
        // Layers drawn on their own can each be in another layout than the rest.
        if (_layerLayouts is { Length: > 1 } layouts && layouts.AsSpan().ContainsAnyExcept(layouts[0]))
        {
            for (var layer = 0; layer < Layers; layer++) TransitionLayer(cmd, layer, newLayout, dstStage, dstAccess);
            return;
        }
        TransitionLayout(cmd, newLayout, dstStage, dstAccess, 0, MipLevels);
    }

    public void TransitionLayer(
        VkCommandBuffer cmd,
        int layer,
        VkImageLayout newLayout,
        VkPipelineStageFlagBits2 dstStage,
        VkAccessFlagBits2 dstAccess)
    {
        if (!_allocated || _image == VkImage.Zero) return;
        if (_layerLayouts is null || Layers <= 1)
        {
            Transition(cmd, newLayout, dstStage, dstAccess);
            return;
        }

        var oldLayout = _layerLayouts[layer];
        var srcStage = _layerStages![layer];
        var srcAccess = _layerAccesses![layer];
        const VkAccessFlagBits2 writeHazardMask =
            VkAccessFlagBits2.Access2ShaderStorageWriteBit | VkAccessFlagBits2.Access2TransferWriteBit;
        if (oldLayout == newLayout && srcStage == dstStage && srcAccess == dstAccess &&
            (srcAccess & writeHazardMask) == 0) return;

        var barrier = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            image = _image,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = Aspect,
                baseMipLevel = 0,
                levelCount = MipLevels,
                baseArrayLayer = (uint)layer,
                layerCount = 1
            }
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);

        _layerLayouts[layer] = newLayout;
        _layerStages[layer] = dstStage;
        _layerAccesses[layer] = dstAccess;

        for (var i = 0; i < Layers; i++)
        {
            if (_layerLayouts[i] != newLayout) return;
        }

        CurrentLayout = newLayout;
        LastStage = dstStage;
        LastAccess = dstAccess;
    }

    private void TransitionLayout(
        VkCommandBuffer cmd,
        VkImageLayout newLayout,
        VkPipelineStageFlagBits2 dstStage,
        VkAccessFlagBits2 dstAccess,
        uint baseMip,
        uint levelCount)
    {
        // Storage and transfer writes need a barrier even when layout and masks stay the same
        // (e.g., consecutive mip dispatches or multi-upload copies into the same texture).
        const VkAccessFlagBits2 writeHazardMask =
            VkAccessFlagBits2.Access2ShaderStorageWriteBit | VkAccessFlagBits2.Access2TransferWriteBit;
        if (CurrentLayout == newLayout && LastStage == dstStage && LastAccess == dstAccess &&
            (LastAccess & writeHazardMask) == 0) return;

        var barrier = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = LastStage,
            srcAccessMask = LastAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
            oldLayout = CurrentLayout,
            newLayout = newLayout,
            image = _image,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = Aspect,
                baseMipLevel = baseMip,
                levelCount = levelCount,
                baseArrayLayer = 0,
                layerCount = Layers
            }
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);

        CurrentLayout = newLayout;
        LastStage = dstStage;
        LastAccess = dstAccess;
        if (_layerLayouts is null) return;
        for (var i = 0; i < Layers; i++)
        {
            _layerLayouts[i] = newLayout;
            _layerStages![i] = dstStage;
            _layerAccesses![i] = dstAccess;
        }
    }

    private void TransitionSingleMip(
        VkCommandBuffer cmd,
        uint mip,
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
            image = _image,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                baseMipLevel = mip,
                levelCount = 1,
                baseArrayLayer = 0,
                layerCount = 1
            }
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            imageMemoryBarrierCount = 1,
            pImageMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);
    }
}
