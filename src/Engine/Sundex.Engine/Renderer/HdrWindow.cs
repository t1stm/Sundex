using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer;

/// <summary>
///     Stands in for the window when it shows HDR (<see cref="DeviceCapabilities.HdrOutput" />). Scenes and UI draw into
///     <see cref="Target" /> as they would into an SDR window, with highlights above 1, and <see cref="Present" />
///     encodes the result for the display.
/// </summary>
internal sealed class HdrWindow(Shader shader) : IDisposable
{
    private readonly Pipeline _encode = new(new PipelineDescription(shader, [], BlendMode.Opaque));
    private GPUTexture? _target;

    public GPUTexture Target(Vector2i size)
    {
        if (_target is { } target && target.Width == size.X && target.Height == size.Y) return target;
        _target?.Dispose();
        return _target = new GPUTexture
        {
            Width = size.X,
            Height = size.Y,
            Format = TextureFormat.Rgba16Float,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };
    }

    public void Present(ICommandList commands)
    {
        commands.BeginPass(new PassDescription(null, Vector4.Zero));
        commands.SetPipeline(_encode);
        commands.SetTexture(2, _target!, Sampler.LinearClamp);
        commands.Draw(3);
        commands.EndPass();
    }

    public void Dispose() => _target?.Dispose();
}
