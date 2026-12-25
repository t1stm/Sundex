using OpenTK.Graphics.Vulkan;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkTextureResource
{
    public void UploadRaw(int mip, int layer, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        data = ImageData(mip, data);
        var cmd = _activeUploadCmd;
        var slice = vk.CurrentFrame.HostRing!.Allocate(data.Length);
        fixed (byte* pSrc = data)
            Buffer.MemoryCopy(pSrc, slice.MappedPtr, data.Length, data.Length);

        TransitionLayout(cmd,
            VkImageLayout.ImageLayoutTransferDstOptimal,
            VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            VkAccessFlagBits2.Access2TransferWriteBit,
            0, MipLevels);

        var mw = (uint)Math.Max(1, Width >> mip);
        var mh = (uint)Math.Max(1, Height >> mip);
        var copyRegion = new VkBufferImageCopy
        {
            bufferOffset = slice.Offset,
            bufferRowLength = 0,
            bufferImageHeight = 0,
            imageSubresource = new VkImageSubresourceLayers
            {
                aspectMask = Aspect,
                mipLevel = (uint)mip,
                baseArrayLayer = (uint)layer,
                layerCount = 1
            },
            imageOffset = default,
            // A 3D texture's data holds every slice of the mip.
            imageExtent = new VkExtent3D { width = mw, height = mh, depth = Math.Max(1u, Depth >> mip) }
        };
        Vk.CmdCopyBufferToImage(cmd, slice.Buffer, _image, VkImageLayout.ImageLayoutTransferDstOptimal, 1, &copyRegion);
    }

    public void Upload<TPixel>(ImageFrame<TPixel> frame, Rectangle region)
        where TPixel : unmanaged, IPixel, IPixel<TPixel>
    {
        var cmd = _activeUploadCmd;
        var bpp = VkFormat == VkFormat.FormatR32g32b32a32Sfloat ? 16 : 4;
        var byteCount = region.Width * region.Height * bpp;
        var slice = vk.CurrentFrame.HostRing!.Allocate(byteCount);

        CopyPixelsToRing(frame, region, slice.MappedPtr);

        TransitionLayout(cmd,
            VkImageLayout.ImageLayoutTransferDstOptimal,
            VkPipelineStageFlagBits2.PipelineStage2TransferBit,
            VkAccessFlagBits2.Access2TransferWriteBit,
            0, MipLevels);

        var copyRegion = new VkBufferImageCopy
        {
            bufferOffset = slice.Offset,
            bufferRowLength = 0,
            bufferImageHeight = 0,
            imageSubresource = new VkImageSubresourceLayers
            {
                aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                mipLevel = 0,
                baseArrayLayer = 0,
                layerCount = 1
            },
            imageOffset = new VkOffset3D { x = region.X, y = region.Y, z = 0 },
            imageExtent = new VkExtent3D { width = (uint)region.Width, height = (uint)region.Height, depth = 1 }
        };
        Vk.CmdCopyBufferToImage(cmd, slice.Buffer, _image, VkImageLayout.ImageLayoutTransferDstOptimal, 1, &copyRegion);
    }

    private void CopyPixelsToRing<TPixel>(ImageFrame<TPixel> frame, Rectangle region, byte* dst)
        where TPixel : unmanaged, IPixel, IPixel<TPixel>
    {
        if (!frame.DangerousTryGetSinglePixelMemory(out var pixels))
        {
            var copy = new TPixel[frame.Width * frame.Height];
            frame.CopyPixelDataTo(copy);
            pixels = copy;
        }

        using var handle = pixels.Pin();
        var src = (byte*)handle.Pointer;
        var count = region.Width * region.Height;

        if (VkFormat == VkFormat.FormatR32g32b32a32Sfloat)
        {
            if (typeof(TPixel) == typeof(RgbaVector))
            {
                Buffer.MemoryCopy(src, dst, count * 16L, count * 16L);
                return;
            }
            var outVec = (RgbaVector*)dst;
            var span = pixels.Span;
            for (var i = 0; i < count; i++)
            {
                var v = span[i].ToScaledVector4();
                outVec[i] = new RgbaVector(v.X, v.Y, v.Z, v.W);
            }
            return;
        }

        if (typeof(TPixel) == typeof(Rgba32))
        {
            Buffer.MemoryCopy(src, dst, count * 4L, count * 4L);
            return;
        }

        var outRgba = (Rgba32*)dst;
        var srcSpan = pixels.Span;
        for (var i = 0; i < count; i++)
            outRgba[i] = Rgba32.FromScaledVector4(srcSpan[i].ToScaledVector4());
    }

    internal void GenerateMipmapsNow(VkCommandBuffer cmd)
    {
        if (MipLevels <= 1)
        {
            TransitionLayout(cmd,
                VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                VkAccessFlagBits2.Access2ShaderReadBit,
                0, MipLevels);
            return;
        }

        if (CurrentLayout != VkImageLayout.ImageLayoutTransferDstOptimal)
        {
            TransitionSingleMip(cmd, 0, CurrentLayout, VkImageLayout.ImageLayoutTransferDstOptimal,
                LastStage, LastAccess,
                VkPipelineStageFlagBits2.PipelineStage2TransferBit, VkAccessFlagBits2.Access2TransferWriteBit);
            for (uint m = 1; m < MipLevels; m++)
            {
                TransitionSingleMip(cmd, m, CurrentLayout, VkImageLayout.ImageLayoutTransferDstOptimal,
                    LastStage, LastAccess,
                    VkPipelineStageFlagBits2.PipelineStage2TransferBit, VkAccessFlagBits2.Access2TransferWriteBit);
            }
        }

        GenerateMipmapsInternal(cmd);
    }

    private void GenerateMipmapsInternal(VkCommandBuffer cmd)
    {
        var mipW = Width;
        var mipH = Height;

        for (uint level = 1; level < MipLevels; level++)
        {
            TransitionSingleMip(cmd, level - 1,
                VkImageLayout.ImageLayoutTransferDstOptimal, VkImageLayout.ImageLayoutTransferSrcOptimal,
                VkPipelineStageFlagBits2.PipelineStage2TransferBit, VkAccessFlagBits2.Access2TransferWriteBit,
                VkPipelineStageFlagBits2.PipelineStage2TransferBit, VkAccessFlagBits2.Access2TransferReadBit);

            var nextW = Math.Max(1, mipW >> 1);
            var nextH = Math.Max(1, mipH >> 1);

            var blit = new VkImageBlit
            {
                srcSubresource = new VkImageSubresourceLayers
                {
                    aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                    mipLevel = level - 1,
                    baseArrayLayer = 0,
                    layerCount = 1
                },
                dstSubresource = new VkImageSubresourceLayers
                {
                    aspectMask = VkImageAspectFlagBits.ImageAspectColorBit,
                    mipLevel = level,
                    baseArrayLayer = 0,
                    layerCount = 1
                }
            };
            blit.srcOffsets[0] = new VkOffset3D { x = 0, y = 0, z = 0 };
            blit.srcOffsets[1] = new VkOffset3D { x = mipW, y = mipH, z = 1 };
            blit.dstOffsets[0] = new VkOffset3D { x = 0, y = 0, z = 0 };
            blit.dstOffsets[1] = new VkOffset3D { x = nextW, y = nextH, z = 1 };

            Vk.CmdBlitImage(cmd,
                _image, VkImageLayout.ImageLayoutTransferSrcOptimal,
                _image, VkImageLayout.ImageLayoutTransferDstOptimal,
                1, &blit, VkFilter.FilterLinear);

            TransitionSingleMip(cmd, level - 1,
                VkImageLayout.ImageLayoutTransferSrcOptimal, VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                VkPipelineStageFlagBits2.PipelineStage2TransferBit, VkAccessFlagBits2.Access2TransferReadBit,
                VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                VkAccessFlagBits2.Access2ShaderReadBit);

            mipW = nextW;
            mipH = nextH;
        }

        TransitionSingleMip(cmd, MipLevels - 1,
            VkImageLayout.ImageLayoutTransferDstOptimal, VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
            VkPipelineStageFlagBits2.PipelineStage2TransferBit, VkAccessFlagBits2.Access2TransferWriteBit,
            VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
            VkAccessFlagBits2.Access2ShaderReadBit);

        CurrentLayout = VkImageLayout.ImageLayoutShaderReadOnlyOptimal;
        LastStage = VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit;
        LastAccess = VkAccessFlagBits2.Access2ShaderReadBit;
    }
}
