using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Sundex.Engine.Renderer.Textures;

public enum TextureFormat
{
    Rgba8Unorm,
    Rgba32Float,
    Rgba8Srgb,
    R8Unorm,
    Rg8Unorm,
    Rgba16Float,
    Rg16Float,
    R16Float,
    R11G11B10Float,
    Rgb10A2Unorm,
    R32Float,
    R8Uint,
    R32Uint,
    Rg32Uint,
    Depth32Float,
    Depth32FloatStencil8,
    Bc1Srgb,
    Bc4Unorm,
    Bc5Unorm,
    Bc6hUfloat,
    Bc7Unorm,
    Bc7Srgb,
    Depth16Unorm
}

public enum TextureDimension { Texture2D, Texture2DArray, Cube, CubeArray, Texture3D }

[Flags]
public enum TextureUsage { Sampled = 1, RenderTarget = 2, DepthTarget = 4, Storage = 8, ShadingRate = 16 }

public class GPUTexture : IDisposable
{
    private readonly Queue<Action<ITextureUploader>> _uploads = [];
    internal ResourceBacking Backing { get; } = new();

    public required int Width { get; init; }
    public required int Height { get; init; }
    public TextureFormat Format { get; init; } = TextureFormat.Rgba8Unorm;
    public TextureDimension Dimension { get; init; } = TextureDimension.Texture2D;
    public int DepthOrLayers { get; init; } = 1;
    public int MipLevels { get; init; }
    public int Samples { get; init; } = 1;
    public TextureUsage Usage { get; init; } = TextureUsage.Sampled;
    public MipmapMode MipmapMode { get; init; } = MipmapMode.Enabled;
    public int BindlessIndex { get; internal set; } = -1;
    public Sampler DefaultSampler => MipmapMode == MipmapMode.Enabled ? Sampler.LinearMipmapClamp : Sampler.LinearClamp;

    /// <summary>Queues pre-compressed or pre-mipped data, such as a KTX2 level, for the next use.</summary>
    public void QueueUpload(int mip, int layer, ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            Backing.CheckWrite(this);
            _uploads.Enqueue(uploader => uploader.UploadRaw(mip, layer, copy));
        }
    }

    /// <summary>Queues pixels for the next use. Keep the frame alive until upload or texture disposal.</summary>
    public void QueueUploadToGPU<TPixel>(ImageFrame<TPixel> frame, Rectangle? rect = null)
        where TPixel : unmanaged, IPixel, IPixel<TPixel>
    {
        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            Backing.CheckWrite(this);
            var region = rect ?? new Rectangle(0, 0, Width, Height);
            _uploads.Enqueue(uploader => uploader.Upload(frame, region));
        }
    }

    /// <summary>Runs the queued uploads under <see cref="Backing" />, which guards the queue.</summary>
    internal bool Upload(ITextureUploader uploader)
    {
        lock (Backing)
        {
            var changed = _uploads.Count > 0;
            while (_uploads.TryPeek(out var upload))
            {
                upload(uploader);
                _uploads.Dequeue();
            }
            return changed;
        }
    }

    public void Dispose()
    {
        lock (Backing)
        {
            Backing.Dispose();
            _uploads.Clear();
        }
        GC.SuppressFinalize(this);
    }
}

internal interface ITextureUploader
{
    void Upload<TPixel>(ImageFrame<TPixel> frame, Rectangle region)
        where TPixel : unmanaged, IPixel, IPixel<TPixel>;

    void UploadRaw(int mip, int layer, ReadOnlySpan<byte> data);
}
