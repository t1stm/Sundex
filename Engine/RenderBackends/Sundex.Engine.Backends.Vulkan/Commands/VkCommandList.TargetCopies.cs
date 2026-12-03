using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    public void CopyFromTarget(Box2i physicalPixels, GPUTexture destination)
    {
        RequirePass();
        var (min, max, size) = (physicalPixels.Min, physicalPixels.Max, physicalPixels.Size);
        if (min.X < 0 || min.Y < 0 || max.X > TargetSize.X || max.Y > TargetSize.Y)
            throw new ArgumentOutOfRangeException(nameof(physicalPixels), "The region must lie inside the target.");
        if (size.X > destination.Width || size.Y > destination.Height)
            throw new ArgumentException("The region must fit in the destination.", nameof(destination));
        if (ReferenceEquals(destination, _target))
            throw new ArgumentException("A pass cannot copy into its own target.", nameof(destination));
        if (_skipPass || size.X <= 0 || size.Y <= 0) return;

        Vk.CmdEndRendering(MainCommandBuffer);

        var (srcImg, srcFmt, _, _, _) = GetActiveTargetInfo();
        VkTextureResource dstTex;
        lock (destination.Backing)
        {
            dstTex = destination.Backing.Get<VkTextureResource>(device)
                     ?? destination.Backing.Set(device, new VkTextureResource(device));
            dstTex.Prepare(destination, this);
            dstTex.Transition(MainCommandBuffer,
                VkImageLayout.ImageLayoutTransferDstOptimal,
                VkPipelineStageFlagBits2.PipelineStage2TransferBit,
                VkAccessFlagBits2.Access2TransferWriteBit);
        }

        TransitionActiveTarget(VkImageLayout.ImageLayoutTransferSrcOptimal,
            VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            VkAccessFlagBits2.Access2TransferReadBit);

        CopyOrBlitImage(srcImg, srcFmt, dstTex.Image, dstTex.VkFormat, min.X, min.Y, 0, 0, size.X, size.Y);

        lock (destination.Backing)
        {
            dstTex.Transition(MainCommandBuffer,
                VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                VkAccessFlagBits2.Access2ShaderReadBit);
        }

        StartRendering(clearColor: null, forceLoad: true);
    }

    public void CopyToTarget(GPUTexture source)
    {
        RequirePass();
        if (!source.Usage.HasFlag(TextureUsage.RenderTarget))
            throw new ArgumentException("The source needs TextureUsage.RenderTarget.", nameof(source));
        if (ReferenceEquals(source, _target))
            throw new ArgumentException("A pass cannot copy its own target.", nameof(source));
        if (_skipPass) return;

        var width = Math.Min(source.Width, TargetSize.X);
        var height = Math.Min(source.Height, TargetSize.Y);
        if (width <= 0 || height <= 0) return;

        Vk.CmdEndRendering(MainCommandBuffer);

        var (dstImg, dstFmt, _, _, _) = GetActiveTargetInfo();
        VkTextureResource srcTex;
        lock (source.Backing)
        {
            srcTex = source.Backing.Get<VkTextureResource>(device)
                     ?? source.Backing.Set(device, new VkTextureResource(device));
            srcTex.Prepare(source, this);
            srcTex.Transition(MainCommandBuffer,
                VkImageLayout.ImageLayoutTransferSrcOptimal,
                VkPipelineStageFlagBits2.PipelineStage2TransferBit,
                VkAccessFlagBits2.Access2TransferReadBit);
        }

        TransitionActiveTarget(VkImageLayout.ImageLayoutTransferDstOptimal,
            VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            VkAccessFlagBits2.Access2TransferWriteBit);

        CopyOrBlitImage(srcTex.Image, srcTex.VkFormat, dstImg, dstFmt, 0, 0, 0, 0, width, height);

        lock (source.Backing)
        {
            srcTex.Transition(MainCommandBuffer,
                VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit |
                VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                VkAccessFlagBits2.Access2ShaderReadBit);
        }

        StartRendering(clearColor: null, forceLoad: true);
    }

    public void GenerateMipmaps(GPUTexture texture)
    {
        RequirePass();
        if (_skipPass) return;

        Vk.CmdEndRendering(MainCommandBuffer);
        lock (texture.Backing)
        {
            var texRes = texture.Backing.Get<VkTextureResource>(device)
                         ?? texture.Backing.Set(device, new VkTextureResource(device));
            texRes.Prepare(texture, this);
            texRes.GenerateMipmapsNow(MainCommandBuffer);
        }

        StartRendering(clearColor: null, forceLoad: true);
    }

    private void CopyOrBlitImage(
        VkImage srcImg, VkFormat srcFmt,
        VkImage dstImg, VkFormat dstFmt,
        int srcX, int srcY, int dstX, int dstY, int width, int height)
    {
        if (srcFmt == dstFmt)
        {
            var copy = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers
                    { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, layerCount = 1 },
                srcOffset = new VkOffset3D { x = srcX, y = srcY, z = 0 },
                dstSubresource = new VkImageSubresourceLayers
                    { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, layerCount = 1 },
                dstOffset = new VkOffset3D { x = dstX, y = dstY, z = 0 },
                extent = new VkExtent3D { width = (uint)width, height = (uint)height, depth = 1 }
            };
            Vk.CmdCopyImage(MainCommandBuffer, srcImg, VkImageLayout.ImageLayoutTransferSrcOptimal,
                dstImg, VkImageLayout.ImageLayoutTransferDstOptimal, 1, &copy);
            return;
        }

        var blit = new VkImageBlit
        {
            srcSubresource = new VkImageSubresourceLayers
                { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, layerCount = 1 },
            dstSubresource = new VkImageSubresourceLayers
                { aspectMask = VkImageAspectFlagBits.ImageAspectColorBit, layerCount = 1 }
        };
        blit.srcOffsets[0] = new VkOffset3D { x = srcX, y = srcY, z = 0 };
        blit.srcOffsets[1] = new VkOffset3D { x = srcX + width, y = srcY + height, z = 1 };
        blit.dstOffsets[0] = new VkOffset3D { x = dstX, y = dstY, z = 0 };
        blit.dstOffsets[1] = new VkOffset3D { x = dstX + width, y = dstY + height, z = 1 };
        Vk.CmdBlitImage(MainCommandBuffer, srcImg, VkImageLayout.ImageLayoutTransferSrcOptimal,
            dstImg, VkImageLayout.ImageLayoutTransferDstOptimal, 1, &blit, VkFilter.FilterNearest);
    }
}
