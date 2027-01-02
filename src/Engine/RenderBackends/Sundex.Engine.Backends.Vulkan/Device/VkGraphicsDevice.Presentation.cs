using System.Diagnostics;
using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    private VkImage _fallbackImage;
    private VkImageView _fallbackView;
    private VkMemoryAllocation? _fallbackAlloc;
    private int _fallbackWidth;
    private int _fallbackHeight;
    internal VkImageLayout FallbackImageLayout { get; set; } = VkImageLayout.ImageLayoutUndefined;
    internal VkPipelineStageFlagBits2 FallbackLastStage { get; set; } = VkPipelineStageFlagBits2.PipelineStage2None;
    internal VkAccessFlagBits2 FallbackLastAccess { get; set; } = 0;

    internal bool HasAcquiredSwapchainImage { get; private set; }
    internal uint AcquiredImageIndex { get; private set; }
    internal bool SwapchainWaitConsumedThisFrame { get; set; }
    internal VkImageLayout SwapchainImageLayout { get; set; } = VkImageLayout.ImageLayoutUndefined;
    internal VkPipelineStageFlagBits2 SwapchainLastStage { get; set; } = VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit;
    internal VkAccessFlagBits2 SwapchainLastAccess { get; set; } = 0;

    internal bool UsesFallbackWindowTarget => HasAcquiredSwapchainImage && !Swapchain.SupportsTransferSrc;

    internal bool AcquireSwapchainImageForFrame()
    {
        if (HasAcquiredSwapchainImage) return true;
        if (Width <= 0 || Height <= 0) return false;

        if (_swapchainDirty || !Swapchain.IsValid)
        {
            Vk.DeviceWaitIdle(_device);
            Swapchain.Recreate(Width, Height, _vsync);
            _swapchainDirty = false;
        }

        if (!Swapchain.IsValid) return false;

        // Android's drivers hold back all of a submission until the display gives the image back, whatever stage waits for it.
        // Everything before the first pass that draws on it goes ahead.
        if (OperatingSystem.IsAndroid()) FlushGraphicsMidFrame();

        var res = AcquireNextImage(out var idx);
        if (res == VkResult.ErrorOutOfDateKhr || (res == VkResult.SuboptimalKhr && !Swapchain.IsRotated))
        {
            Vk.DeviceWaitIdle(_device);
            Swapchain.Recreate(Width, Height, _vsync);
            _swapchainDirty = false;
            if (!Swapchain.IsValid) return false;
            res = AcquireNextImage(out idx);
        }

        if (res != VkResult.Success && res != VkResult.SuboptimalKhr)
            Check(res, "vkAcquireNextImageKHR");

        AcquiredImageIndex = idx;
        HasAcquiredSwapchainImage = true;
        return true;
    }

    private VkResult AcquireNextImage(out uint index)
    {
        var start = Stopwatch.GetTimestamp();
        var result = Swapchain.AcquireNextImage(CurrentFrame.AcquireSemaphore, out index);
        _frameWaitTicks += Stopwatch.GetTimestamp() - start;
        return result;
    }

    private void TransitionSwapchainToPresent(VkCommandBuffer cmd)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = SwapchainLastStage,
            srcAccessMask = SwapchainLastAccess,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2None,
            dstAccessMask = 0,
            oldLayout = SwapchainImageLayout,
            newLayout = VkImageLayout.ImageLayoutPresentSrcKhr,
            image = Swapchain.Image(AcquiredImageIndex),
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
        Vk.CmdPipelineBarrier2(cmd, &dep);
        SwapchainImageLayout = VkImageLayout.ImageLayoutPresentSrcKhr;
        SwapchainLastStage = VkPipelineStageFlagBits2.PipelineStage2None;
        SwapchainLastAccess = 0;
    }

    internal (VkImage Image, VkImageView View, VkFormat Format) EnsureFallbackWindowTarget(int width, int height)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        if (_fallbackImage != VkImage.Zero && _fallbackWidth == w && _fallbackHeight == h)
            return (_fallbackImage, _fallbackView, VkFormat.FormatR8g8b8a8Unorm);

        DestroyFallbackWindowTarget();

        var imgInfo = new VkImageCreateInfo
        {
            sType = VkStructureType.StructureTypeImageCreateInfo,
            imageType = VkImageType.ImageType2D,
            format = VkFormat.FormatR8g8b8a8Unorm,
            extent = new VkExtent3D { width = (uint)w, height = (uint)h, depth = 1 },
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlagBits.SampleCount1Bit,
            tiling = VkImageTiling.ImageTilingOptimal,
            usage = VkImageUsageFlagBits.ImageUsageColorAttachmentBit
                  | VkImageUsageFlagBits.ImageUsageTransferSrcBit
                  | VkImageUsageFlagBits.ImageUsageTransferDstBit,
            sharingMode = VkSharingMode.SharingModeExclusive,
            initialLayout = VkImageLayout.ImageLayoutUndefined
        };
        fixed (VkImage* pImg = &_fallbackImage)
            Check(Vk.CreateImage(_device, &imgInfo, null, pImg), "vkCreateImage(fallback)");
        _fallbackAlloc = Allocator!.AllocateImage(_fallbackImage);
        Check(Vk.BindImageMemory(_device, _fallbackImage, _fallbackAlloc.Memory, _fallbackAlloc.Offset),
            "vkBindImageMemory(fallback)");

        var viewInfo = new VkImageViewCreateInfo
        {
            sType = VkStructureType.StructureTypeImageViewCreateInfo,
            image = _fallbackImage,
            viewType = VkImageViewType.ImageViewType2D,
            format = VkFormat.FormatR8g8b8a8Unorm,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                levelCount = 1,
                layerCount = 1
            }
        };
        fixed (VkImageView* pView = &_fallbackView)
            Check(Vk.CreateImageView(_device, &viewInfo, null, pView), "vkCreateImageView(fallback)");

        _fallbackWidth = w;
        _fallbackHeight = h;
        FallbackImageLayout = VkImageLayout.ImageLayoutUndefined;
        FallbackLastStage = VkPipelineStageFlagBits2.PipelineStage2None;
        FallbackLastAccess = 0;
        return (_fallbackImage, _fallbackView, VkFormat.FormatR8g8b8a8Unorm);
    }

    private void DestroyFallbackWindowTarget()
    {
        var view = _fallbackView;
        var img = _fallbackImage;
        var alloc = _fallbackAlloc;
        _fallbackView = default;
        _fallbackImage = default;
        _fallbackAlloc = null;
        if (view == VkImageView.Zero && img == VkImage.Zero) return;
        Retire(() =>
        {
            if (view != VkImageView.Zero) Vk.DestroyImageView(_device, view, null);
            if (img != VkImage.Zero) Vk.DestroyImage(_device, img, null);
            if (alloc is not null) Allocator?.Free(alloc);
        });
    }

    private void CopyFallbackToSwapchain(VkCommandBuffer cmd)
    {
        var scImg = Swapchain.Image(AcquiredImageIndex);
        var barriers = stackalloc VkImageMemoryBarrier2[2];
        barriers[0] = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = FallbackLastStage,
            srcAccessMask = FallbackLastAccess,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2BlitBit,
            dstAccessMask = VkAccessFlagBits2.Access2TransferReadBit,
            oldLayout = FallbackImageLayout,
            newLayout = VkImageLayout.ImageLayoutTransferSrcOptimal,
            image = _fallbackImage,
            subresourceRange = new VkImageSubresourceRange { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, levelCount = 1, layerCount = 1 }
        };
        barriers[1] = new VkImageMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeImageMemoryBarrier2,
            srcStageMask = SwapchainLastStage,
            srcAccessMask = SwapchainLastAccess,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2BlitBit,
            dstAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
            oldLayout = SwapchainImageLayout,
            newLayout = VkImageLayout.ImageLayoutTransferDstOptimal,
            image = scImg,
            subresourceRange = new VkImageSubresourceRange { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, levelCount = 1, layerCount = 1 }
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            imageMemoryBarrierCount = 2,
            pImageMemoryBarriers = barriers
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);

        var blit = new VkImageBlit
        {
            srcSubresource = new VkImageSubresourceLayers { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, layerCount = 1 },
            dstSubresource = new VkImageSubresourceLayers { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, layerCount = 1 }
        };
        blit.srcOffsets[1] = new VkOffset3D { x = _fallbackWidth, y = _fallbackHeight, z = 1 };
        blit.dstOffsets[1] = new VkOffset3D { x = (int)Swapchain.Extent.width, y = (int)Swapchain.Extent.height, z = 1 };
        Vk.CmdBlitImage(cmd, _fallbackImage, VkImageLayout.ImageLayoutTransferSrcOptimal,
            scImg, VkImageLayout.ImageLayoutTransferDstOptimal, 1, &blit, VkFilter.FilterNearest);

        FallbackImageLayout = VkImageLayout.ImageLayoutTransferSrcOptimal;
        FallbackLastStage = VkPipelineStageFlagBits2.PipelineStage2BlitBit;
        FallbackLastAccess = VkAccessFlagBits2.Access2TransferReadBit;

        SwapchainImageLayout = VkImageLayout.ImageLayoutTransferDstOptimal;
        SwapchainLastStage = VkPipelineStageFlagBits2.PipelineStage2BlitBit;
        SwapchainLastAccess = VkAccessFlagBits2.Access2TransferWriteBit;
    }
}
