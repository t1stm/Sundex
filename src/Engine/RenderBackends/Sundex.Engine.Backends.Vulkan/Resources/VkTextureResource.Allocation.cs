using System.Numerics;
using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkTextureResource
{
    private void AllocateImage(GPUTexture texture, bool concurrentTransfer = false)
    {
        Width = texture.Width;
        Height = texture.Height;
        _unpacks = !vk.SamplesBlocks && BlockDecoder.Unpacked(texture.Format) != texture.Format;
        _format = texture.Format;
        VkFormat = MapTextureFormat(_unpacks ? BlockDecoder.Unpacked(texture.Format) : texture.Format);
        IsDepth = texture.Format is TextureFormat.Depth16Unorm or TextureFormat.Depth32Float or TextureFormat.Depth32FloatStencil8;
        Aspect = texture.Format switch
        {
            TextureFormat.Depth16Unorm or TextureFormat.Depth32Float => VkImageAspectFlagBits.ImageAspectDepthBit,
            TextureFormat.Depth32FloatStencil8 => VkImageAspectFlagBits.ImageAspectDepthBit | VkImageAspectFlagBits.ImageAspectStencilBit,
            _ => VkImageAspectFlagBits.ImageAspectColorBit
        };
        MipLevels = texture.MipLevels > 0
            ? (uint)texture.MipLevels
            : texture is { MipmapMode: MipmapMode.Enabled, Samples: <= 1 }
                ? (uint)(BitOperations.Log2((uint)Math.Max(Width, Height)) + 1)
                : 1u;

        var is3D = texture.Dimension == TextureDimension.Texture3D;
        Layers = is3D ? 1u : (uint)Math.Max(1, texture.DepthOrLayers);
        if (texture.Dimension == TextureDimension.Cube && Layers < 6) Layers = 6;
        var depth = is3D ? (uint)Math.Max(1, texture.DepthOrLayers) : 1u;
        Depth = depth;

        var samples = texture.Samples switch
        {
            1 => VkSampleCountFlagBits.SampleCount1Bit,
            2 => VkSampleCountFlagBits.SampleCount2Bit,
            4 => VkSampleCountFlagBits.SampleCount4Bit,
            8 => VkSampleCountFlagBits.SampleCount8Bit,
            _ => throw new ArgumentOutOfRangeException(nameof(texture), "Samples must be 1, 2, 4, or 8.")
        };

        var usage = VkImageUsageFlagBits.ImageUsageTransferDstBit | VkImageUsageFlagBits.ImageUsageTransferSrcBit;
        if (texture.Usage.HasFlag(TextureUsage.Sampled))
            usage |= VkImageUsageFlagBits.ImageUsageSampledBit;
        if (texture.Usage.HasFlag(TextureUsage.RenderTarget))
            usage |= VkImageUsageFlagBits.ImageUsageColorAttachmentBit;
        if (texture.Usage.HasFlag(TextureUsage.DepthTarget))
            usage |= VkImageUsageFlagBits.ImageUsageDepthStencilAttachmentBit;
        if (texture.Usage.HasFlag(TextureUsage.Storage))
            usage |= VkImageUsageFlagBits.ImageUsageStorageBit;
        if (texture.Usage.HasFlag(TextureUsage.ShadingRate))
            usage |= VkImageUsageFlagBits.ImageUsageFragmentShadingRateAttachmentBitKhr;

        var flags = texture.Dimension is TextureDimension.Cube or TextureDimension.CubeArray
            ? VkImageCreateFlagBits.ImageCreateCubeCompatibleBit
            : 0;

        var qfams = stackalloc uint[2];
        qfams[0] = vk.GraphicsFamily;
        qfams[1] = vk.TransferFamily;
        var useConcurrent = concurrentTransfer && vk.HasTransferQueue && vk.TransferFamily != vk.GraphicsFamily;

        var imgInfo = new VkImageCreateInfo
        {
            sType = VkStructureType.StructureTypeImageCreateInfo,
            flags = flags,
            imageType = is3D ? VkImageType.ImageType3D : VkImageType.ImageType2D,
            format = VkFormat,
            extent = new VkExtent3D { width = (uint)Width, height = (uint)Height, depth = depth },
            mipLevels = MipLevels,
            arrayLayers = Layers,
            samples = samples,
            tiling = VkImageTiling.ImageTilingOptimal,
            usage = usage,
            sharingMode = useConcurrent ? VkSharingMode.SharingModeConcurrent : VkSharingMode.SharingModeExclusive,
            queueFamilyIndexCount = useConcurrent ? 2u : 0u,
            pQueueFamilyIndices = useConcurrent ? qfams : null,
            initialLayout = VkImageLayout.ImageLayoutUndefined
        };

        fixed (VkImage* pImg = &_image)
            VkGraphicsDevice.Check(Vk.CreateImage(vk.Device, &imgInfo, null, pImg), "vkCreateImage");
        _allocation = _allocator.AllocateImage(_image);
        VkGraphicsDevice.Check(Vk.BindImageMemory(vk.Device, _image, _allocation.Memory, _allocation.Offset),
            "vkBindImageMemory");

        var viewType = texture.Dimension switch
        {
            TextureDimension.Texture2D => VkImageViewType.ImageViewType2D,
            TextureDimension.Texture2DArray => VkImageViewType.ImageViewType2DArray,
            TextureDimension.Cube => VkImageViewType.ImageViewTypeCube,
            TextureDimension.CubeArray => VkImageViewType.ImageViewTypeCubeArray,
            TextureDimension.Texture3D => VkImageViewType.ImageViewType3D,
            _ => VkImageViewType.ImageViewType2D
        };

        var viewInfo = new VkImageViewCreateInfo
        {
            sType = VkStructureType.StructureTypeImageViewCreateInfo,
            image = _image,
            viewType = viewType,
            format = VkFormat,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = IsDepth ? VkImageAspectFlagBits.ImageAspectDepthBit : VkImageAspectFlagBits.ImageAspectColorBit,
                baseMipLevel = 0,
                levelCount = MipLevels,
                baseArrayLayer = 0,
                layerCount = Layers
            }
        };
        fixed (VkImageView* pView = &_view)
            VkGraphicsDevice.Check(Vk.CreateImageView(vk.Device, &viewInfo, null, pView), "vkCreateImageView");

        if (MipLevels > 1 && (texture.Usage.HasFlag(TextureUsage.RenderTarget) || texture.Usage.HasFlag(TextureUsage.DepthTarget)))
        {
            var rtViewInfo = viewInfo;
            rtViewInfo.viewType = Layers > 1 ? VkImageViewType.ImageViewType2DArray : VkImageViewType.ImageViewType2D;
            rtViewInfo.subresourceRange.levelCount = 1;
            rtViewInfo.subresourceRange.layerCount = 1;
            fixed (VkImageView* pRtView = &_rtView)
                VkGraphicsDevice.Check(Vk.CreateImageView(vk.Device, &rtViewInfo, null, pRtView), "vkCreateImageView(rt)");
        }

        _allocated = true;
        _layerLayouts = new VkImageLayout[Layers];
        _layerStages = new VkPipelineStageFlagBits2[Layers];
        _layerAccesses = new VkAccessFlagBits2[Layers];
    }
}
