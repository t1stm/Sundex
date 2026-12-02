using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer;

public interface IGraphicsDevice : IDisposable
{
    DeviceCapabilities Capabilities { get; }

    /// <summary>Whether the last frame copied from its pass target. The runtime then draws the next frame offscreen.</summary>
    bool CopiedFromTargetLastFrame { get; }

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
}

public sealed record DeviceCapabilities
{
    public string Vendor { get; init; } = "";
    public string Renderer { get; init; } = "";
    public string Version { get; init; } = "";
    public int MaxTexture2DSize { get; init; }
    public int MaxTexture2DLayers { get; init; }
    public bool SupportsCompute { get; init; }
    public bool SupportsDebug { get; init; }
}
