using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkCommandList
{
    private (VkImage Image, VkFormat Format, VkImageLayout Layout, VkPipelineStageFlagBits2 Stage, VkAccessFlagBits2
        Access) GetActiveTargetInfo()
    {
        if (_target is { } t)
        {
            lock (t.Backing)
            {
                var tex = t.Backing.Get<VkTextureResource>(device)!;
                return (tex.Image, tex.VkFormat, tex.CurrentLayout, tex.LastStage, tex.LastAccess);
            }
        }

        if (!device.UsesFallbackWindowTarget)
            return (device.Swapchain.Image(device.AcquiredImageIndex), device.Swapchain.Format,
                device.SwapchainImageLayout, device.SwapchainLastStage, device.SwapchainLastAccess);

        var (fbImg, _, fbFmt) = device.EnsureFallbackWindowTarget(TargetSize.X, TargetSize.Y);
        return (fbImg, fbFmt, device.FallbackImageLayout, device.FallbackLastStage, device.FallbackLastAccess);
    }

    private void TransitionActiveTarget(VkImageLayout newLayout, VkPipelineStageFlagBits2 dstStage,
        VkAccessFlagBits2 dstAccess)
    {
        if (_target is { } t)
        {
            lock (t.Backing)
                t.Backing.Get<VkTextureResource>(device)!.Transition(MainCommandBuffer, newLayout, dstStage, dstAccess);
            return;
        }

        if (device.UsesFallbackWindowTarget)
        {
            var (fbImg, _, _) = device.EnsureFallbackWindowTarget(TargetSize.X, TargetSize.Y);
            TransitionRawImage(fbImg, device.FallbackImageLayout, newLayout, device.FallbackLastStage,
                device.FallbackLastAccess, dstStage, dstAccess);
            device.FallbackImageLayout = newLayout;
            device.FallbackLastStage = dstStage;
            device.FallbackLastAccess = dstAccess;
            return;
        }

        var scImg = device.Swapchain.Image(device.AcquiredImageIndex);
        TransitionRawImage(scImg, device.SwapchainImageLayout, newLayout, device.SwapchainLastStage,
            device.SwapchainLastAccess, dstStage, dstAccess);
        device.SwapchainImageLayout = newLayout;
        device.SwapchainLastStage = dstStage;
        device.SwapchainLastAccess = dstAccess;
    }

    internal (VkImage Image, VkFormat Format, VkImageLayout Layout, VkPipelineStageFlagBits2 Stage, VkAccessFlagBits2
        Access) GetLastPassTargetForRead()
    {
        if (LastPassTarget is { } t)
        {
            lock (t.Backing)
            {
                var tex = t.Backing.Get<VkTextureResource>(device)!;
                return (tex.Image, tex.VkFormat, tex.CurrentLayout, tex.LastStage, tex.LastAccess);
            }
        }

        if (!device.HasAcquiredSwapchainImage)
            return default;
        if (!device.UsesFallbackWindowTarget)
            return (device.Swapchain.Image(device.AcquiredImageIndex), device.Swapchain.Format,
                device.SwapchainImageLayout, device.SwapchainLastStage, device.SwapchainLastAccess);

        var (fbImg, _, fbFmt) = device.EnsureFallbackWindowTarget(LastPassSize.X, LastPassSize.Y);
        return (fbImg, fbFmt, device.FallbackImageLayout, device.FallbackLastStage, device.FallbackLastAccess);
    }

    internal void UpdateLastPassTargetState(VkImageLayout layout, VkPipelineStageFlagBits2 stage,
        VkAccessFlagBits2 access)
    {
        if (LastPassTarget is { } t)
        {
            lock (t.Backing)
            {
                var tex = t.Backing.Get<VkTextureResource>(device);
                if (tex is null) return;

                tex.CurrentLayout = layout;
                tex.LastStage = stage;
                tex.LastAccess = access;
            }

            return;
        }

        if (device.UsesFallbackWindowTarget)
        {
            device.FallbackImageLayout = layout;
            device.FallbackLastStage = stage;
            device.FallbackLastAccess = access;
            return;
        }

        device.SwapchainImageLayout = layout;
        device.SwapchainLastStage = stage;
        device.SwapchainLastAccess = access;
    }
}
