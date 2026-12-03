using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    private void StartRendering(Vector4? clearColor, bool forceLoad)
    {
        if (_activePass.ColorCount > 0 || _activePass.Depth.HasValue)
            Start3DRendering(forceLoad);
        else if (_target is { } target)
            StartTargetRendering(target, clearColor, forceLoad);
        else
            StartWindowRendering(clearColor, forceLoad);
    }

    private void StartTargetRendering(GPUTexture target, Vector4? clearColor, bool forceLoad)
    {
        VkTextureResource texRes;
        lock (target.Backing)
        {
            texRes = target.Backing.Get<VkTextureResource>(device)
                     ?? target.Backing.Set(device, new VkTextureResource(device));
            texRes.Prepare(target, this);
            texRes.Transition(MainCommandBuffer,
                VkImageLayout.ImageLayoutColorAttachmentOptimal,
                VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit,
                VkAccessFlagBits2.Access2ColorAttachmentWriteBit | VkAccessFlagBits2.Access2ColorAttachmentReadBit);
        }

        _skipPass = false;
        TargetSize = new Vector2i(target.Width, target.Height);
        _activeAttachments = VkAttachmentFormats.Single(texRes.VkFormat, VkFormat.FormatUndefined,
            (uint)Math.Max(1, target.Samples));
        BeginColorRendering(texRes.RenderTargetView, clearColor, forceLoad);
    }

    private void StartWindowRendering(Vector4? clearColor, bool forceLoad)
    {
        if (!device.AcquireSwapchainImageForFrame())
        {
            _skipPass = true;
            TargetSize = Vector2i.Zero;
            return;
        }

        _skipPass = false;
        var extent = device.Swapchain.Extent;
        TargetSize = new Vector2i((int)extent.width, (int)extent.height);

        VkImageView view;
        if (device.UsesFallbackWindowTarget)
        {
            var (fbImg, fbView, fbFmt) = device.EnsureFallbackWindowTarget(TargetSize.X, TargetSize.Y);
            view = fbView;
            _activeAttachments = VkAttachmentFormats.Single(fbFmt, VkFormat.FormatUndefined, 1u);
            if (forceLoad || device.FallbackImageLayout != VkImageLayout.ImageLayoutColorAttachmentOptimal)
            {
                TransitionRawImage(fbImg,
                    device.FallbackImageLayout, VkImageLayout.ImageLayoutColorAttachmentOptimal,
                    device.FallbackLastStage, device.FallbackLastAccess,
                    VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit,
                    VkAccessFlagBits2.Access2ColorAttachmentWriteBit | VkAccessFlagBits2.Access2ColorAttachmentReadBit);
                device.FallbackImageLayout = VkImageLayout.ImageLayoutColorAttachmentOptimal;
                device.FallbackLastStage = VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit;
                device.FallbackLastAccess = VkAccessFlagBits2.Access2ColorAttachmentWriteBit;
            }
        }
        else
        {
            var img = device.Swapchain.Image(device.AcquiredImageIndex);
            view = device.Swapchain.View(device.AcquiredImageIndex);
            _activeAttachments = VkAttachmentFormats.Single(device.Swapchain.Format, VkFormat.FormatUndefined, 1u);
            if (forceLoad || device.SwapchainImageLayout != VkImageLayout.ImageLayoutColorAttachmentOptimal)
            {
                TransitionRawImage(img,
                    device.SwapchainImageLayout, VkImageLayout.ImageLayoutColorAttachmentOptimal,
                    device.SwapchainLastStage, device.SwapchainLastAccess,
                    VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit,
                    VkAccessFlagBits2.Access2ColorAttachmentWriteBit | VkAccessFlagBits2.Access2ColorAttachmentReadBit);
                device.SwapchainImageLayout = VkImageLayout.ImageLayoutColorAttachmentOptimal;
                device.SwapchainLastStage = VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit;
                device.SwapchainLastAccess = VkAccessFlagBits2.Access2ColorAttachmentWriteBit;
            }
        }

        BeginColorRendering(view, clearColor, forceLoad);
    }

    private void BeginColorRendering(VkImageView view, Vector4? clearColor, bool forceLoad)
    {
        var clearVal = default(VkClearValue);
        if (!forceLoad && clearColor is { } c)
        {
            clearVal.color.float32[0] = c.X;
            clearVal.color.float32[1] = c.Y;
            clearVal.color.float32[2] = c.Z;
            clearVal.color.float32[3] = c.W;
        }

        var colorAttach = new VkRenderingAttachmentInfo
        {
            sType = VkStructureType.StructureTypeRenderingAttachmentInfo,
            imageView = view,
            imageLayout = VkImageLayout.ImageLayoutColorAttachmentOptimal,
            loadOp = !forceLoad && clearColor.HasValue
                ? VkAttachmentLoadOp.AttachmentLoadOpClear
                : VkAttachmentLoadOp.AttachmentLoadOpLoad,
            storeOp = VkAttachmentStoreOp.AttachmentStoreOpStore,
            clearValue = clearVal
        };
        var renderInfo = new VkRenderingInfo
        {
            sType = VkStructureType.StructureTypeRenderingInfo,
            renderArea = new VkRect2D
            {
                offset = default,
                extent = new VkExtent2D { width = (uint)TargetSize.X, height = (uint)TargetSize.Y }
            },
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &colorAttach
        };
        Vk.CmdBeginRendering(MainCommandBuffer, &renderInfo);
        SetNegativeViewport(TargetSize.X, TargetSize.Y);
        ApplyScissor();
        Vk.CmdSetDepthBias(MainCommandBuffer, 0f, 0f, 0f);
        ForgetPipeline();
    }
}
