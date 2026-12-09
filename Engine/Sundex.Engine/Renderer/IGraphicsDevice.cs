using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer;

public interface IGraphicsDevice : IDisposable
{
    DeviceCapabilities Capabilities { get; }

    /// <summary>Each heap's size, budget and usage, refreshed at BeginFrame. Empty on GL.</summary>
    ReadOnlySpan<MemoryHeapStats> MemoryStats => ReadOnlySpan<MemoryHeapStats>.Empty;

    /// <summary>Releases retired resources and starts a frame on the render thread.</summary>
    ICommandList BeginFrame();
    void EndFrame();
    void Resize(int framebufferWidth, int framebufferHeight);

    /// <summary>
    ///     Reads tightly packed, top-down RGBA8 pixels from the target of the last pass, between EndPass
    ///     and EndFrame. The rectangle uses top-left physical pixels.
    /// </summary>
    void ReadPixels(Box2i rectangle, Span<byte> rgba8);
    GpuTimer CreateGpuTimer();
    void WarmPipeline(Pipeline pipeline, in AttachmentSignature signature) { }
    int RegisterBindless(Textures.GPUTexture texture) => -1;

    /// <summary>
    ///     Added to the mip level that <see cref="Sampler.AnisotropicRepeat" /> picks, from the next frame on. A
    ///     temporal upscaler sets it negative so textures keep their detail at a lower render size. A change waits
    ///     for the GPU to go idle. Only the Vulkan backend applies it.
    /// </summary>
    float MipLodBias { get => 0f; set { } }
    void Preload(Textures.GPUTexture texture) { }
    bool IsResident(Textures.GPUTexture texture) => true;
    IReadOnlyList<(string Name, double GpuMs)> LastPassTimings => [];
}

public readonly record struct AttachmentSignature(
    Textures.TextureFormat ColorFormat = Textures.TextureFormat.Rgba8Unorm,
    bool HasDepth = false,
    int SampleCount = 1,
    Textures.TextureFormat DepthFormat = Textures.TextureFormat.Depth32Float);

public readonly record struct MemoryHeapStats(bool DeviceLocal, long Size, long Budget, long Usage, long SundexUsage);

public sealed record DeviceCapabilities
{
    public string Vendor { get; init; } = "";
    public string Renderer { get; init; } = "";
    public string Version { get; init; } = "";
    public int MaxTexture2DSize { get; init; }
    public int MaxTexture2DLayers { get; init; }
    public bool SupportsCompute { get; init; }
    public bool SupportsDebug { get; init; }
    public bool Supports3D { get; init; }
    public bool SupportsMeshShaders { get; init; }
    public bool SupportsRayQuery { get; init; }
    public bool SupportsAsyncCompute { get; init; }
    public bool SupportsAccelerationStructure { get; init; }
    public bool SupportsOpacityMicromap { get; init; }
}
