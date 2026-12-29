using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    private void Start3DRendering(bool forceLoad)
    {
        var colorCount = _activePass.ColorCount;
        var colorInfos = stackalloc VkRenderingAttachmentInfo[8];
        var colorFormats = stackalloc VkFormat[8];
        var sampleCount = 1u;
        var width = 0;
        var height = 0;

        for (var i = 0; i < colorCount; i++)
        {
            var ca = _activePass.Colors[i];
            if (!ca.Texture.Usage.HasFlag(TextureUsage.RenderTarget))
                throw new ArgumentException("Color attachment needs TextureUsage.RenderTarget.");

            VkTextureResource texRes;
            lock (ca.Texture.Backing)
            {
                texRes = ca.Texture.Backing.Get<VkTextureResource>(device)
                         ?? ca.Texture.Backing.Set(device, new VkTextureResource(device));
                texRes.Prepare(ca.Texture, this);
                texRes.Transition(MainCommandBuffer,
                    VkImageLayout.ImageLayoutColorAttachmentOptimal,
                    VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit,
                    VkAccessFlagBits2.Access2ColorAttachmentWriteBit | VkAccessFlagBits2.Access2ColorAttachmentReadBit);
            }

            if (i == 0)
            {
                width = Math.Max(1, ca.Texture.Width >> ca.Mip);
                height = Math.Max(1, ca.Texture.Height >> ca.Mip);
                sampleCount = (uint)Math.Max(1, ca.Texture.Samples);
            }

            colorFormats[i] = texRes.VkFormat;

            var isInteger = ca.Texture.Format is TextureFormat.R8Uint or TextureFormat.R32Uint or TextureFormat.Rg32Uint;
            var clearVal = default(VkClearValue);
            if (!forceLoad && ca.Clear is { } cv)
            {
                if (isInteger)
                {
                    clearVal.color.uint32[0] = (uint)cv.X;
                    clearVal.color.uint32[1] = (uint)cv.Y;
                    clearVal.color.uint32[2] = (uint)cv.Z;
                    clearVal.color.uint32[3] = (uint)cv.W;
                }
                else
                {
                    clearVal.color.float32[0] = cv.X;
                    clearVal.color.float32[1] = cv.Y;
                    clearVal.color.float32[2] = cv.Z;
                    clearVal.color.float32[3] = cv.W;
                }
            }

            var resolveMode = VkResolveModeFlagBits.ResolveModeNone;
            var resolveView = VkImageView.Zero;
            if (ca.Resolve is { } resTex)
            {
                if (isInteger)
                    throw new ArgumentException("An integer color attachment can't resolve, as its samples have no average.");
                lock (resTex.Backing)
                {
                    var resVk = resTex.Backing.Get<VkTextureResource>(device)
                                ?? resTex.Backing.Set(device, new VkTextureResource(device));
                    resVk.Prepare(resTex, this);
                    resVk.Transition(MainCommandBuffer,
                        VkImageLayout.ImageLayoutColorAttachmentOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit,
                        VkAccessFlagBits2.Access2ColorAttachmentWriteBit |
                        VkAccessFlagBits2.Access2ColorAttachmentReadBit);
                    resolveView = resVk.GetAttachmentView(ca.Mip, ca.Layer);
                }

                resolveMode = VkResolveModeFlagBits.ResolveModeAverageBit;
            }

            colorInfos[i] = new VkRenderingAttachmentInfo
            {
                sType = VkStructureType.StructureTypeRenderingAttachmentInfo,
                imageView = texRes.GetAttachmentView(ca.Mip, ca.Layer),
                imageLayout = VkImageLayout.ImageLayoutColorAttachmentOptimal,
                resolveMode = resolveMode,
                resolveImageView = resolveView,
                resolveImageLayout = resolveView != VkImageView.Zero
                    ? VkImageLayout.ImageLayoutColorAttachmentOptimal
                    : VkImageLayout.ImageLayoutUndefined,
                loadOp = !forceLoad && ca.Clear.HasValue
                    ? VkAttachmentLoadOp.AttachmentLoadOpClear
                    : VkAttachmentLoadOp.AttachmentLoadOpLoad,
                storeOp = VkAttachmentStoreOp.AttachmentStoreOpStore,
                clearValue = clearVal
            };
        }

        var depthFmt = VkFormat.FormatUndefined;
        VkRenderingAttachmentInfo depthInfo = default;
        var hasDepth = _activePass.Depth.HasValue;
        if (_activePass.Depth is { } da)
        {
            if (!da.Texture.Usage.HasFlag(TextureUsage.DepthTarget))
                throw new ArgumentException("Depth attachment needs TextureUsage.DepthTarget.");

            VkTextureResource depthRes;
            lock (da.Texture.Backing)
            {
                depthRes = da.Texture.Backing.Get<VkTextureResource>(device)
                           ?? da.Texture.Backing.Set(device, new VkTextureResource(device));
                depthRes.Prepare(da.Texture, this);
                if (da.Texture.DepthOrLayers > 1)
                {
                    depthRes.TransitionLayer(MainCommandBuffer, da.Layer,
                        VkImageLayout.ImageLayoutDepthAttachmentOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2EarlyFragmentTestsBit |
                        VkPipelineStageFlagBits2.PipelineStage2LateFragmentTestsBit,
                        VkAccessFlagBits2.Access2DepthStencilAttachmentWriteBit |
                        VkAccessFlagBits2.Access2DepthStencilAttachmentReadBit);
                }
                else
                {
                    depthRes.Transition(MainCommandBuffer,
                        VkImageLayout.ImageLayoutDepthAttachmentOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2EarlyFragmentTestsBit |
                        VkPipelineStageFlagBits2.PipelineStage2LateFragmentTestsBit,
                        VkAccessFlagBits2.Access2DepthStencilAttachmentWriteBit |
                        VkAccessFlagBits2.Access2DepthStencilAttachmentReadBit);
                }
            }

            if (colorCount == 0)
            {
                width = da.Texture.Width;
                height = da.Texture.Height;
                sampleCount = (uint)Math.Max(1, da.Texture.Samples);
            }

            depthFmt = depthRes.VkFormat;

            var depthResolveView = VkImageView.Zero;
            if (da.Resolve is { } resolve)
            {
                lock (resolve.Backing)
                {
                    var resolveRes = resolve.Backing.Get<VkTextureResource>(device)
                                     ?? resolve.Backing.Set(device, new VkTextureResource(device));
                    resolveRes.Prepare(resolve, this);
                    // Resolves write in the colour output stage, whatever the attachment's aspect.
                    resolveRes.Transition(MainCommandBuffer,
                        VkImageLayout.ImageLayoutDepthAttachmentOptimal,
                        VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit |
                        VkPipelineStageFlagBits2.PipelineStage2LateFragmentTestsBit,
                        VkAccessFlagBits2.Access2ColorAttachmentWriteBit |
                        VkAccessFlagBits2.Access2DepthStencilAttachmentWriteBit);
                    depthResolveView = resolveRes.GetAttachmentView(0, 0);
                }
            }

            var dClear = default(VkClearValue);
            dClear.depthStencil.depth = da.Clear ?? 0f;
            depthInfo = new VkRenderingAttachmentInfo
            {
                sType = VkStructureType.StructureTypeRenderingAttachmentInfo,
                imageView = depthRes.GetAttachmentView(0, da.Layer),
                imageLayout = VkImageLayout.ImageLayoutDepthAttachmentOptimal,
                // ponytail: MIN is optional in Vulkan but RADV, NVIDIA and Intel all have it; check
                // supportedDepthResolveModes if a device without it turns up.
                resolveMode = depthResolveView != VkImageView.Zero
                    ? VkResolveModeFlagBits.ResolveModeMinBit
                    : VkResolveModeFlagBits.ResolveModeNone,
                resolveImageView = depthResolveView,
                resolveImageLayout = depthResolveView != VkImageView.Zero
                    ? VkImageLayout.ImageLayoutDepthAttachmentOptimal
                    : VkImageLayout.ImageLayoutUndefined,
                loadOp = !forceLoad && da.Clear.HasValue
                    ? VkAttachmentLoadOp.AttachmentLoadOpClear
                    : VkAttachmentLoadOp.AttachmentLoadOpLoad,
                storeOp = da.Store
                    ? VkAttachmentStoreOp.AttachmentStoreOpStore
                    : VkAttachmentStoreOp.AttachmentStoreOpDontCare,
                clearValue = dClear
            };
        }

        _skipPass = false;
        TargetSize = new Vector2i(width, height);
        _activeAttachments = new VkAttachmentFormats(
            colorCount,
            colorFormats[0], colorFormats[1], colorFormats[2], colorFormats[3],
            colorFormats[4], colorFormats[5], colorFormats[6], colorFormats[7],
            depthFmt, sampleCount, _activePass.ShadingRate is not null);

        var rateInfo = new VkRenderingFragmentShadingRateAttachmentInfoKHR
        {
            sType = VkStructureType.StructureTypeRenderingFragmentShadingRateAttachmentInfoKhr
        };
        if (_activePass.ShadingRate is { } rate)
        {
            if (!rate.Usage.HasFlag(TextureUsage.ShadingRate))
                throw new ArgumentException("The shading rate texture needs TextureUsage.ShadingRate.");
            lock (rate.Backing)
            {
                var rateRes = rate.Backing.Get<VkTextureResource>(device)
                              ?? rate.Backing.Set(device, new VkTextureResource(device));
                rateRes.Prepare(rate, this);
                rateRes.Transition(MainCommandBuffer,
                    VkImageLayout.ImageLayoutFragmentShadingRateAttachmentOptimalKhr,
                    VkPipelineStageFlagBits2.PipelineStage2FragmentShadingRateAttachmentBitKhr,
                    VkAccessFlagBits2.Access2FragmentShadingRateAttachmentReadBitKhr);
                rateInfo.imageView = rateRes.View;
            }
            var texel = (uint)device.Capabilities.ShadingRateTexelSize;
            rateInfo.imageLayout = VkImageLayout.ImageLayoutFragmentShadingRateAttachmentOptimalKhr;
            rateInfo.shadingRateAttachmentTexelSize = new VkExtent2D { width = texel, height = texel };
        }

        var renderInfo = new VkRenderingInfo
        {
            sType = VkStructureType.StructureTypeRenderingInfo,
            pNext = _activePass.ShadingRate is null ? null : &rateInfo,
            renderArea = new VkRect2D
            {
                offset = default,
                extent = new VkExtent2D { width = (uint)width, height = (uint)height }
            },
            layerCount = 1,
            colorAttachmentCount = (uint)colorCount,
            pColorAttachments = colorCount > 0 ? colorInfos : null,
            pDepthAttachment = hasDepth ? &depthInfo : null
        };
        Vk.CmdBeginRendering(MainCommandBuffer, &renderInfo);
        SetNegativeViewport(width, height);
        ApplyScissor();
        Vk.CmdSetDepthBias(MainCommandBuffer, 0f, 0f, 0f);
        ForgetPipeline();
    }
}
