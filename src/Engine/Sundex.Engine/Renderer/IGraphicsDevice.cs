using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer;

public interface IGraphicsDevice : IDisposable
{
    DeviceCapabilities Capabilities { get; }

    /// <summary>Each heap's size, budget and usage, asked of the driver on every read. Empty on GL.</summary>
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

    /// <summary>
    ///     Starts compiling a pipeline on a worker thread, for passes with these attachments. Its first use waits for
    ///     what is left of the compile.
    /// </summary>
    void WarmPipeline(Pipeline pipeline, in AttachmentSignature signature) { }

    /// <inheritdoc cref="WarmPipeline(Pipeline, in AttachmentSignature)" />
    void WarmPipeline(ComputePipeline pipeline) { }

    int RegisterBindless(GPUTexture texture) => -1;

    /// <summary>
    ///     Added to the mip level that <see cref="Sampler.AnisotropicRepeat" /> picks, from the next frame on. A
    ///     temporal upscaler sets it negative so textures keep their detail at a lower render size. A change waits
    ///     for the GPU to go idle. Only the Vulkan backend applies it.
    /// </summary>
    float MipLodBias { get => 0f; set { } }
    void Preload(GPUTexture texture) { }
    bool IsResident(GPUTexture texture) => true;
    IReadOnlyList<GpuPassTiming> LastPassTimings => [];
    double LastFrameGpuMs => 0.0;

    /// <summary>
    ///     The time the CPU took to record and submit the last frame, without waits for the GPU or the display. Zero on GL.
    /// </summary>
    double LastFrameCpuMs => 0.0;
}

public enum GpuPassQueue
{
    Graphics = 0,
    AsyncCompute = 1,
    ParallelBatch = 2
}

public readonly record struct GpuPassTiming(string Name, double GpuMs, GpuPassQueue Queue = GpuPassQueue.Graphics)
{
    public void Deconstruct(out string name, out double gpuMs)
    {
        name = Name;
        gpuMs = GpuMs;
    }
}

public readonly record struct AttachmentSignature(
    TextureFormat ColorFormat = TextureFormat.Rgba8Unorm,
    bool HasDepth = false,
    int SampleCount = 1,
    TextureFormat DepthFormat = TextureFormat.Depth32Float,
    TextureFormat? SecondColorFormat = null,
    bool ShadingRate = false);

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

    /// <summary>Whether fragment shaders can read which triangle they shade (<c>SV_PrimitiveID</c>).</summary>
    public bool SupportsPrimitiveId { get; init; }

    /// <summary>Whether fragment shaders can run for each sample of a pixel (<c>SV_SampleIndex</c>).</summary>
    public bool SupportsSampleShading { get; init; }

    /// <summary>
    ///     Whether <see cref="TextureFormat.Rg32Uint" /> render targets can have 4 samples per pixel that shaders read, at the
    ///     positions that Vulkan names standard.
    /// </summary>
    public bool SupportsMultisampledIds { get; init; }

    /// <summary>Whether mesh shaders get their work from a task stage; without one they cull it themselves.</summary>
    public bool SupportsTaskShaders { get; init; }
    public bool SupportsRayQuery { get; init; }
    public bool SupportsAsyncCompute { get; init; }
    public bool SupportsAccelerationStructure { get; init; }
    public bool SupportsOpacityMicromap { get; init; }

    /// <summary>
    ///     How many threads a <see cref="ComputePipeline.FixedSubgroupSize" /> shader runs together: 64 where the device
    ///     can, else 32. 0 leaves the size to the driver.
    /// </summary>
    public int ComputeSubgroupSize { get; init; }

    /// <summary>The pixels along each side of a <see cref="PassDescription.ShadingRate" /> texel, 0 without support.</summary>
    public int ShadingRateTexelSize { get; init; }

    /// <summary>The most samples per pixel a pass with a <see cref="PassDescription.ShadingRate" /> can have.</summary>
    public int ShadingRateMaxSamples { get; init; }

    /// <summary>Whether the window shows HDR: <c>SUNDEX_HDR</c> asks for it and the desktop offers HDR10.</summary>
    public bool HdrOutput { get; init; }

    /// <summary>The format for a frame that is copied to the window. With HDR it holds highlights above 1.</summary>
    public TextureFormat WindowFormat =>
        HdrOutput ? TextureFormat.Rgba16Float : TextureFormat.Rgba8Unorm;
}
