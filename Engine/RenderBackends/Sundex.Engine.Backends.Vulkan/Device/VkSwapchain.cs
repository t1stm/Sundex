using OpenTK.Graphics.Vulkan;
using OpenTK.Windowing.Common;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkSwapchain(
    VkPhysicalDevice physicalDevice,
    VkDevice device,
    VkSurfaceKHR surface) : IDisposable
{
    private VkSwapchainKHR _swapchain;
    private VkImage[] _images = [];
    private VkImageView[] _views = [];
    private VkSemaphore[] _renderFinished = [];

    public VkFormat Format { get; private set; }
    public VkExtent2D Extent { get; private set; }
    public bool SupportsTransferSrc { get; private set; }
    public bool IsValid => _swapchain != VkSwapchainKHR.Zero && Extent is { width: > 0, height: > 0 };

    public VkImage Image(uint index) => _images[index];
    public VkImageView View(uint index) => _views[index];
    public VkSemaphore RenderFinishedSemaphore(uint index) => _renderFinished[index];

    public void Recreate(int width, int height, VSyncMode vsync)
    {
        if (width <= 0 || height <= 0)
        {
            DestroyImagesAndSemaphores();
            if (_swapchain != VkSwapchainKHR.Zero)
            {
                Vk.DestroySwapchainKHR(device, _swapchain, null);
                _swapchain = VkSwapchainKHR.Zero;
            }
            Extent = default;
            return;
        }

        VkSurfaceCapabilitiesKHR caps;
        VkGraphicsDevice.Check(Vk.GetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, &caps),
            "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");

        var extent = caps.currentExtent.width != uint.MaxValue
            ? caps.currentExtent
            : new VkExtent2D
            {
                width = Math.Clamp((uint)width, caps.minImageExtent.width, caps.maxImageExtent.width),
                height = Math.Clamp((uint)height, caps.minImageExtent.height, caps.maxImageExtent.height)
            };

        if (extent.width == 0 || extent.height == 0)
        {
            Extent = default;
            return;
        }

        uint fmtCount = 0;
        Vk.GetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, &fmtCount, null);
        var fmts = new VkSurfaceFormatKHR[fmtCount];
        fixed (VkSurfaceFormatKHR* pFmts = fmts)
            Vk.GetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, &fmtCount, pFmts);

        var chosen = fmts[0];
        foreach (var f in fmts)
        {
            if (f.format is not (VkFormat.FormatB8g8r8a8Unorm or VkFormat.FormatR8g8b8a8Unorm) ||
                f.colorSpace != VkColorSpaceKHR.ColorSpaceSrgbNonlinearKhr)
                continue;
            chosen = f;
            break;
        }

        uint modeCount = 0;
        Vk.GetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, &modeCount, null);
        var modes = new VkPresentModeKHR[modeCount];
        fixed (VkPresentModeKHR* pModes = modes)
            Vk.GetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, &modeCount, pModes);

        var presentMode = PickPresentMode(modes, vsync);
        var minImages = Math.Max(2u, caps.minImageCount);
        if (caps.maxImageCount > 0) minImages = Math.Min(minImages, caps.maxImageCount);

        SupportsTransferSrc = caps.supportedUsageFlags.HasFlag(VkImageUsageFlagBits.ImageUsageTransferSrcBit);
        var usage = VkImageUsageFlagBits.ImageUsageColorAttachmentBit;
        if (SupportsTransferSrc) usage |= VkImageUsageFlagBits.ImageUsageTransferSrcBit;
        if (caps.supportedUsageFlags.HasFlag(VkImageUsageFlagBits.ImageUsageTransferDstBit))
            usage |= VkImageUsageFlagBits.ImageUsageTransferDstBit;

        var oldSwapchain = _swapchain;
        var createInfo = new VkSwapchainCreateInfoKHR
        {
            sType = VkStructureType.StructureTypeSwapchainCreateInfoKhr,
            surface = surface,
            minImageCount = minImages,
            imageFormat = chosen.format,
            imageColorSpace = chosen.colorSpace,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = usage,
            imageSharingMode = VkSharingMode.SharingModeExclusive,
            preTransform = caps.currentTransform,
            compositeAlpha = PickCompositeAlpha(caps.supportedCompositeAlpha),
            presentMode = presentMode,
            clipped = 1,
            oldSwapchain = oldSwapchain
        };

        VkSwapchainKHR newSwapchain;
        VkGraphicsDevice.Check(Vk.CreateSwapchainKHR(device, &createInfo, null, &newSwapchain), "vkCreateSwapchainKHR");

        DestroyImagesAndSemaphores();
        if (oldSwapchain != VkSwapchainKHR.Zero)
            Vk.DestroySwapchainKHR(device, oldSwapchain, null);

        _swapchain = newSwapchain;
        Format = chosen.format;
        Extent = extent;

        uint imgCount = 0;
        Vk.GetSwapchainImagesKHR(device, _swapchain, &imgCount, null);
        _images = new VkImage[imgCount];
        fixed (VkImage* pImgs = _images)
            Vk.GetSwapchainImagesKHR(device, _swapchain, &imgCount, pImgs);

        _views = new VkImageView[imgCount];
        _renderFinished = new VkSemaphore[imgCount];
        var semInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.StructureTypeSemaphoreCreateInfo };

        for (var i = 0; i < imgCount; i++)
        {
            var viewInfo = new VkImageViewCreateInfo
            {
                sType = VkStructureType.StructureTypeImageViewCreateInfo,
                image = _images[i],
                viewType = VkImageViewType.ImageViewType2D,
                format = Format,
                subresourceRange = new VkImageSubresourceRange
                {
                    aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                    baseMipLevel = 0,
                    levelCount = 1,
                    baseArrayLayer = 0,
                    layerCount = 1
                }
            };
            fixed (VkImageView* pV = &_views[i])
                VkGraphicsDevice.Check(Vk.CreateImageView(device, &viewInfo, null, pV), "vkCreateImageView");
            fixed (VkSemaphore* pS = &_renderFinished[i])
                VkGraphicsDevice.Check(Vk.CreateSemaphore(device, &semInfo, null, pS), "vkCreateSemaphore");
        }
    }

    public VkResult AcquireNextImage(VkSemaphore acquireSemaphore, out uint imageIndex)
    {
        uint idx = 0;
        var res = Vk.AcquireNextImageKHR(device, _swapchain, ulong.MaxValue, acquireSemaphore, VkFence.Zero, &idx);
        imageIndex = idx;
        return res;
    }

    public VkResult Present(VkQueue queue, uint imageIndex)
    {
        var sc = _swapchain;
        var sem = _renderFinished[imageIndex];
        var presentInfo = new VkPresentInfoKHR
        {
            sType = VkStructureType.StructureTypePresentInfoKhr,
            waitSemaphoreCount = 1,
            pWaitSemaphores = &sem,
            swapchainCount = 1,
            pSwapchains = &sc,
            pImageIndices = &imageIndex
        };
        return Vk.QueuePresentKHR(queue, &presentInfo);
    }

    private static VkPresentModeKHR PickPresentMode(VkPresentModeKHR[] modes, VSyncMode vsync)
    {
        if (vsync != VSyncMode.Off) return VkPresentModeKHR.PresentModeFifoKhr;
        foreach (var m in modes)
            if (m == VkPresentModeKHR.PresentModeMailboxKhr)
                return m;
        foreach (var m in modes)
            if (m == VkPresentModeKHR.PresentModeImmediateKhr)
                return m;
        return VkPresentModeKHR.PresentModeFifoKhr;
    }

    private static VkCompositeAlphaFlagBitsKHR PickCompositeAlpha(VkCompositeAlphaFlagBitsKHR supported)
    {
        if (supported.HasFlag(VkCompositeAlphaFlagBitsKHR.CompositeAlphaOpaqueBitKhr))
            return VkCompositeAlphaFlagBitsKHR.CompositeAlphaOpaqueBitKhr;
        if (supported.HasFlag(VkCompositeAlphaFlagBitsKHR.CompositeAlphaPreMultipliedBitKhr))
            return VkCompositeAlphaFlagBitsKHR.CompositeAlphaPreMultipliedBitKhr;
        return supported.HasFlag(VkCompositeAlphaFlagBitsKHR.CompositeAlphaPostMultipliedBitKhr)
            ? VkCompositeAlphaFlagBitsKHR.CompositeAlphaPostMultipliedBitKhr
            : VkCompositeAlphaFlagBitsKHR.CompositeAlphaInheritBitKhr;
    }

    private void DestroyImagesAndSemaphores()
    {
        foreach (var v in _views)
            if (v != VkImageView.Zero)
                Vk.DestroyImageView(device, v, null);
        foreach (var s in _renderFinished)
            if (s != VkSemaphore.Zero)
                Vk.DestroySemaphore(device, s, null);
        _views = [];
        _renderFinished = [];
        _images = [];
    }

    public void Dispose()
    {
        DestroyImagesAndSemaphores();
        if (_swapchain == VkSwapchainKHR.Zero) return;
        Vk.DestroySwapchainKHR(device, _swapchain, null);
        _swapchain = VkSwapchainKHR.Zero;
    }
}
