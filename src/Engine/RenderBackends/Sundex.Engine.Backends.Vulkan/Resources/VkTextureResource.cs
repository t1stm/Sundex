using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkTextureResource(VkGraphicsDevice vk) : IDisposable, ITextureUploader
{
    private readonly VkMemoryAllocator _allocator = vk.Allocator!;
    private readonly Dictionary<(int Mip, int Layer), VkImageView> _sliceViews = [];
    private VkImageLayout[]? _layerLayouts;
    private VkPipelineStageFlagBits2[]? _layerStages;
    private VkAccessFlagBits2[]? _layerAccesses;
    private VkImage _image;
    private VkImageView _view;
    private VkImageView _rtView;
    private VkMemoryAllocation? _allocation;
    private VkCommandBuffer _activeUploadCmd;
    private bool _allocated;
    private bool _unpacks;
    private TextureFormat _format;

    public VkImage Image => _image;
    public VkImageView View => _view;
    public VkImageView RenderTargetView => _rtView != VkImageView.Zero ? _rtView : _view;
    public VkFormat VkFormat { get; private set; }

    public VkImageAspectFlagBits Aspect { get; private set; } = VkImageAspectFlagBits.ImageAspectColorBit;

    public bool IsDepth { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public uint MipLevels { get; private set; } = 1;

    public uint Layers { get; private set; } = 1;

    /// <summary>Depth of a 3D texture's first mip; 1 for every other kind.</summary>
    public uint Depth { get; private set; } = 1;

    public VkImageLayout CurrentLayout { get; set; } = VkImageLayout.ImageLayoutUndefined;
    public VkPipelineStageFlagBits2 LastStage { get; set; } = VkPipelineStageFlagBits2.PipelineStage2None;
    public VkAccessFlagBits2 LastAccess { get; set; } = 0;
    internal bool IsStreamedResident { get; set; } = true;
    internal int BindlessSlot { get; set; } = -1;
    internal bool BindlessIsCube { get; set; }
    internal VkImage ImageHandle => _image;

    /// <summary>One mip level's data as the image holds it, unpacked when the GPU can't sample its blocks.</summary>
    internal ReadOnlySpan<byte> ImageData(int mip, ReadOnlySpan<byte> data) => _unpacks
        ? BlockDecoder.Decode(_format, data, Math.Max(1, Width >> mip), Math.Max(1, Height >> mip))
        : data;

    internal void EnsureAllocated(GPUTexture texture, bool concurrentTransfer = false)
    {
        if (!_allocated)
            AllocateImage(texture, concurrentTransfer);
    }

    public void Prepare(GPUTexture texture, VkCommandList commands)
    {
        var isNew = !_allocated;
        if (isNew)
            AllocateImage(texture);

        _activeUploadCmd = commands.UploadCommandBuffer;
        var uploaded = texture.Upload(this);
        _activeUploadCmd = default;

        if (uploaded)
        {
            var readStage = VkPipelineStageFlagBits2.PipelineStage2VertexShaderBit
                            | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit
                            | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit;
            if (vk.MeshShadersEnabled)
                readStage |= VkPipelineStageFlagBits2.PipelineStage2TaskShaderBitExt
                             | VkPipelineStageFlagBits2.PipelineStage2MeshShaderBitExt;
            if (texture.MipmapMode == MipmapMode.Enabled && MipLevels > 1)
                GenerateMipmapsInternal(commands.UploadCommandBuffer);
            else
                TransitionLayout(commands.UploadCommandBuffer,
                    VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                    readStage,
                    VkAccessFlagBits2.Access2ShaderReadBit,
                    0, MipLevels);
        }
        else if (isNew)
        {
            var readStage = VkPipelineStageFlagBits2.PipelineStage2VertexShaderBit
                            | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit
                            | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit;
            if (vk.MeshShadersEnabled)
                readStage |= VkPipelineStageFlagBits2.PipelineStage2TaskShaderBitExt
                             | VkPipelineStageFlagBits2.PipelineStage2MeshShaderBitExt;
            var targetLayout = texture.Usage.HasFlag(TextureUsage.DepthTarget)
                ? VkImageLayout.ImageLayoutDepthAttachmentOptimal
                : texture.Usage.HasFlag(TextureUsage.RenderTarget)
                    ? VkImageLayout.ImageLayoutColorAttachmentOptimal
                    : texture.Usage.HasFlag(TextureUsage.Sampled)
                        ? VkImageLayout.ImageLayoutShaderReadOnlyOptimal
                        : VkImageLayout.ImageLayoutGeneral;
            var dstStage = texture.Usage.HasFlag(TextureUsage.DepthTarget)
                ? VkPipelineStageFlagBits2.PipelineStage2EarlyFragmentTestsBit | VkPipelineStageFlagBits2.PipelineStage2LateFragmentTestsBit
                : texture.Usage.HasFlag(TextureUsage.RenderTarget)
                    ? VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit
                    : readStage;
            var dstAccess = texture.Usage.HasFlag(TextureUsage.DepthTarget)
                ? VkAccessFlagBits2.Access2DepthStencilAttachmentWriteBit | VkAccessFlagBits2.Access2DepthStencilAttachmentReadBit
                : texture.Usage.HasFlag(TextureUsage.RenderTarget)
                    ? VkAccessFlagBits2.Access2ColorAttachmentWriteBit | VkAccessFlagBits2.Access2ColorAttachmentReadBit
                    : VkAccessFlagBits2.Access2ShaderReadBit;
            TransitionLayout(commands.UploadCommandBuffer, targetLayout, dstStage, dstAccess, 0, MipLevels);
        }
    }

    internal static VkFormat MapTextureFormat(TextureFormat format) => format switch
    {
        TextureFormat.Rgba8Unorm => VkFormat.FormatR8g8b8a8Unorm,
        TextureFormat.Rgba32Float => VkFormat.FormatR32g32b32a32Sfloat,
        TextureFormat.Rgba8Srgb => VkFormat.FormatR8g8b8a8Srgb,
        TextureFormat.R8Unorm => VkFormat.FormatR8Unorm,
        TextureFormat.Rg8Unorm => VkFormat.FormatR8g8Unorm,
        TextureFormat.Rgba16Float => VkFormat.FormatR16g16b16a16Sfloat,
        TextureFormat.Rg16Float => VkFormat.FormatR16g16Sfloat,
        TextureFormat.R16Float => VkFormat.FormatR16Sfloat,
        TextureFormat.R11G11B10Float => VkFormat.FormatB10g11r11UfloatPack32,
        TextureFormat.Rgb10A2Unorm => VkFormat.FormatA2b10g10r10UnormPack32,
        TextureFormat.R32Float => VkFormat.FormatR32Sfloat,
        TextureFormat.R8Uint => VkFormat.FormatR8Uint,
        TextureFormat.R32Uint => VkFormat.FormatR32Uint,
        TextureFormat.Rg32Uint => VkFormat.FormatR32g32Uint,
        TextureFormat.Depth16Unorm => VkFormat.FormatD16Unorm,
        TextureFormat.Depth32Float => VkFormat.FormatD32Sfloat,
        TextureFormat.Depth32FloatStencil8 => VkFormat.FormatD32SfloatS8Uint,
        TextureFormat.Bc1Srgb => VkFormat.FormatBc1RgbaSrgbBlock,
        TextureFormat.Bc4Unorm => VkFormat.FormatBc4UnormBlock,
        TextureFormat.Bc5Unorm => VkFormat.FormatBc5UnormBlock,
        TextureFormat.Bc6hUfloat => VkFormat.FormatBc6hUfloatBlock,
        TextureFormat.Bc7Unorm => VkFormat.FormatBc7UnormBlock,
        TextureFormat.Bc7Srgb => VkFormat.FormatBc7SrgbBlock,
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    internal VkImageView GetAttachmentView(int mip, int layer)
    {
        if (mip == 0 && layer == 0)
        {
            if (MipLevels == 1 && Layers == 1) return _view;
            if (_rtView != VkImageView.Zero) return _rtView;
        }

        var key = (mip, layer);
        if (_sliceViews.TryGetValue(key, out var cached))
            return cached;

        var viewInfo = new VkImageViewCreateInfo
        {
            sType = VkStructureType.StructureTypeImageViewCreateInfo,
            image = _image,
            viewType = VkImageViewType.ImageViewType2D,
            format = VkFormat,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = IsDepth ? VkImageAspectFlagBits.ImageAspectDepthBit : VkImageAspectFlagBits.ImageAspectColorBit,
                baseMipLevel = (uint)mip,
                levelCount = 1,
                baseArrayLayer = (uint)layer,
                layerCount = 1
            }
        };
        VkImageView view;
        VkGraphicsDevice.Check(Vk.CreateImageView(vk.Device, &viewInfo, null, &view), "vkCreateImageView(slice)");
        _sliceViews[key] = view;
        return view;
    }

    public void Dispose()
    {
        var view = _view;
        var rtView = _rtView;
        var extraViews = _sliceViews.Count > 0 ? _sliceViews.Values.ToArray() : [];
        _sliceViews.Clear();
        var img = _image;
        var alloc = _allocation;
        var bindlessSlot = BindlessSlot;
        var bindlessCube = BindlessIsCube;
        BindlessSlot = -1;
        _view = default;
        _rtView = default;
        _image = default;
        _allocation = null;
        _allocated = false;

        if (img == VkImage.Zero && view == VkImageView.Zero && rtView == VkImageView.Zero && extraViews.Length == 0 && bindlessSlot < 0) return;
        vk.Retire(() =>
        {
            if (bindlessSlot >= 0) vk.Bindless?.UnregisterTexture(bindlessSlot, bindlessCube);
            foreach (var v in extraViews)
                if (v != VkImageView.Zero)
                    Vk.DestroyImageView(vk.Device, v, null);
            if (rtView != VkImageView.Zero) Vk.DestroyImageView(vk.Device, rtView, null);
            if (view != VkImageView.Zero) Vk.DestroyImageView(vk.Device, view, null);
            if (img != VkImage.Zero) Vk.DestroyImage(vk.Device, img, null);
            if (alloc is not null) _allocator.Free(alloc);
        });
    }
}
