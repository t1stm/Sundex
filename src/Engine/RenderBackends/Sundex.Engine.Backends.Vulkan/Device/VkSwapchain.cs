using OpenTK.Graphics.Vulkan;
using OpenTK.Windowing.Common;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkSwapchain(
    VkPhysicalDevice physicalDevice,
    VkDevice device,
    VkSurfaceKHR initialSurface,
    bool hdr,
    bool hasHdrMetadata) : IDisposable
{
    // ponytail: four times HdrWindow.slang's white, ReferenceRenderer3D.HdrHeadroom's default. Pass it in once an app
    // can set its own.
    private const float MaxNits = 812f;

    private VkSwapchainKHR _swapchain;

    /// <summary>What it presents to. Changing it needs <see cref="Recreate" /> with a size of 0 before.</summary>
    public VkSurfaceKHR Surface { get; set; } = initialSurface;

    private VkImage[] _images = [];
    private VkImageView[] _views = [];
    private VkSemaphore[] _renderFinished = [];

    public VkFormat Format { get; private set; }

    /// <summary>Whether a suboptimal swapchain is as good as it gets, because the system rotates the picture.</summary>
    public bool IsRotated { get; private set; }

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
        VkGraphicsDevice.Check(Vk.GetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, Surface, &caps),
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

        var fmts = SurfaceFormats(physicalDevice, Surface);
        var chosen = fmts[0];
        foreach (var f in fmts)
        {
            if (f.format is not (VkFormat.FormatB8g8r8a8Unorm or VkFormat.FormatR8g8b8a8Unorm) ||
                f.colorSpace != VkColorSpaceKHR.ColorSpaceSrgbNonlinearKhr)
                continue;
            chosen = f;
            break;
        }
        if (hdr && FindHdrFormat(fmts) is { } hdrFormat) chosen = hdrFormat;

        uint modeCount = 0;
        Vk.GetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, Surface, &modeCount, null);
        var modes = new VkPresentModeKHR[modeCount];
        fixed (VkPresentModeKHR* pModes = modes)
            Vk.GetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, Surface, &modeCount, pModes);

        var presentMode = PickPresentMode(modes, vsync);
        var minImages = Math.Max(2u, caps.minImageCount);
        // Android's compositor holds on to the smallest number, and the GPU would wait for the display between frames.
        if (OperatingSystem.IsAndroid()) minImages++;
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
            surface = Surface,
            minImageCount = minImages,
            imageFormat = chosen.format,
            imageColorSpace = chosen.colorSpace,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = usage,
            imageSharingMode = VkSharingMode.SharingModeExclusive,
            // A phone held sideways rotates the picture itself then, and the app needn't.
            preTransform = caps.supportedTransforms.HasFlag(VkSurfaceTransformFlagBitsKHR.SurfaceTransformIdentityBitKhr)
                ? VkSurfaceTransformFlagBitsKHR.SurfaceTransformIdentityBitKhr
                : caps.currentTransform,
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
        if (hasHdrMetadata && chosen.colorSpace == VkColorSpaceKHR.ColorSpaceHdr10St2084Ext) SetHdrMetadata();
        Format = chosen.format;
        Extent = extent;
        IsRotated = createInfo.preTransform != caps.currentTransform;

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

    public static VkSurfaceFormatKHR[] SurfaceFormats(VkPhysicalDevice physicalDevice, VkSurfaceKHR surface)
    {
        uint count = 0;
        Vk.GetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, &count, null);
        var formats = new VkSurfaceFormatKHR[count];
        fixed (VkSurfaceFormatKHR* pFormats = formats)
            Vk.GetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, &count, pFormats);
        return formats;
    }

    /// <summary>A 10-bit HDR10 format, the one HDR format that KDE, GNOME and Windows all offer.</summary>
    public static VkSurfaceFormatKHR? FindHdrFormat(VkSurfaceFormatKHR[] formats)
    {
        foreach (var f in formats)
        {
            if (f.colorSpace == VkColorSpaceKHR.ColorSpaceHdr10St2084Ext &&
                f.format is VkFormat.FormatA2b10g10r10UnormPack32 or VkFormat.FormatA2r10g10b10UnormPack32)
                return f;
        }
        return null;
    }

    // Tells the desktop how bright the content gets, so it can fit that to the display. The colors stay within sRGB's.
    private void SetHdrMetadata()
    {
        var sc = _swapchain;
        var metadata = new VkHdrMetadataEXT
        {
            sType = VkStructureType.StructureTypeHdrMetadataExt,
            displayPrimaryRed = new VkXYColorEXT { x = 0.64f, y = 0.33f },
            displayPrimaryGreen = new VkXYColorEXT { x = 0.30f, y = 0.60f },
            displayPrimaryBlue = new VkXYColorEXT { x = 0.15f, y = 0.06f },
            whitePoint = new VkXYColorEXT { x = 0.3127f, y = 0.3290f },
            maxLuminance = MaxNits,
            maxContentLightLevel = MaxNits
        };
        Vk.SetHdrMetadataEXT(device, 1, &sc, &metadata);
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
