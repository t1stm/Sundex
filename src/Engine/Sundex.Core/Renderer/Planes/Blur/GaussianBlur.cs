using JetBrains.Annotations;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Attributes;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Core.Renderer.Planes.Blur;

/// <summary>
///     Full-resolution separable 2-pass Gaussian blur for element <c>blur</c> (CSS <c>filter: blur(sigma)</c>),
///     accurate down to sub-pixel sigmas like <c>0.5px</c> on text.
/// </summary>
[PreloadGraphicsContext]
public sealed class GaussianBlur : IGamePreloadable
{
    private const int MaxTapRadius = 24;
    private static readonly RenderTargetPool Scratch = new(16);
    private static Pipeline _pipeline = null!;

    [UsedImplicitly]
    public static void Preload(AssetProvider assetProvider)
    {
        var shader = assetProvider.ShaderPool.GetOrLoad("Assets/Shaders/Blur/gaussian");
        _pipeline = new Pipeline(new PipelineDescription(shader, [new VertexBufferLayout().Push(VertexFormat.Float, 3)], BlendMode.Opaque));
        Scratch.Clear();
    }

    /// <summary>Physical pixel margin around an element needed to capture its Gaussian blur tail.</summary>
    public static int Margin(float sigmaPhysicalPx) =>
        sigmaPhysicalPx <= 0 ? 0 : Math.Clamp((int)MathF.Ceiling(sigmaPhysicalPx * 3f), 1, MaxTapRadius);

    /// <summary>
    ///     Blurs <paramref name="source" /> into <paramref name="target" /> (same size, distinct targets)
    ///     with a separable Gaussian kernel of <paramref name="sigmaPhysicalPx" />.
    /// </summary>
    public static void Blur(ICommandList commands, GPUTexture source, GPUTexture target, float sigmaPhysicalPx)
    {
        if (sigmaPhysicalPx <= 1e-3f) return;
        var radius = Margin(sigmaPhysicalPx);
        var intermediate = Scratch.Acquire(new Vector2i(source.Width, source.Height));
        try
        {
            Pass(commands, source, intermediate, 1f, 0f, sigmaPhysicalPx, radius);
            Pass(commands, intermediate, target, 0f, 1f, sigmaPhysicalPx, radius);
        }
        finally
        {
            Scratch.Release(intermediate);
        }
    }

    private static void Pass(ICommandList commands, GPUTexture source, GPUTexture target,
        float dirX, float dirY, float sigma, int radius)
    {
        commands.BeginPass(new PassDescription(target));
        commands.SetPipeline(_pipeline);
        commands.SetVertexBuffer(0, UnitQuad.Positions);
        commands.SetIndexBuffer(UnitQuad.Indices);
        commands.SetTexture(2, source, Sampler.LinearClamp);
        commands.PushUniforms(1, new Vector4(dirX, dirY, sigma, radius));
        commands.DrawIndexed(UnitQuad.IndexCount);
        commands.EndPass();
    }
}
