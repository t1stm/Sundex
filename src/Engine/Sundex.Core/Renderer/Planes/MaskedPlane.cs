using System.Runtime.InteropServices;
using JetBrains.Annotations;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Attributes;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Core.Renderer.Planes;

/// <summary>
///     Draws a premultiplied offscreen texture masked by a linear or radial alpha gradient (CSS
///     <c>mask-image</c>).
/// </summary>
[PreloadGraphicsContext]
public sealed class MaskedPlane : Renderable, IGamePreloadable, IBorderRadius
{
    private static Pipeline _pipeline = null!;
    private Uniform _uniform;

    public GPUTexture? Texture { get; set; }
    public Vector4 UvRect { get; set; } = new(0, 0, 1, 1);
    public GradientPlane.Type MaskType { get; set; } = GradientPlane.Type.Linear;
    public float AngleDegrees { get; set; } = 180f;
    public Vector2 RadialCenter { get; set; } = new(0.5f, 0.5f);
    public Vector2 RadialRadii { get; set; } = new(0.5f, 0.5f);
    public float Opacity { get; set; } = 1f;
    public List<(float Position, float Alpha)> Stops { get; } = [];

    public override Vector3 Position
    {
        get => base.Position;
        set
        {
            base.Position = value;
            UpdateModel(IsChild);
        }
    }

    public override Vector3 Scale
    {
        get => base.Scale;
        set
        {
            base.Scale = value;
            UpdateModel(IsChild);
        }
    }

    public override Shader Shader
    {
        get => _pipeline.Shader;
        set => _pipeline = CreatePipeline(value ?? throw new ArgumentNullException(nameof(value)));
    }

    public float BorderRadius { get; set; }

    [UsedImplicitly]
    public static void Preload(AssetProvider assetProvider)
    {
        _pipeline = CreatePipeline(assetProvider.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Masked/masked"));
    }

    private static Pipeline CreatePipeline(Shader shader) =>
        new(new PipelineDescription(shader,
            [new VertexBufferLayout().Push(VertexFormat.Float, 3).Push(VertexFormat.Float, 2)],
            BlendMode.Premultiplied));

    public override void Render(in RenderContext context)
    {
        if (Texture is not { } texture) return;
        var commands = context.Commands;
        commands.SetPipeline(_pipeline);
        commands.SetVertexBuffer(0, UnitQuad.PositionsWithUV);
        commands.SetIndexBuffer(UnitQuad.Indices);
        commands.SetTexture(2, texture, Sampler.LinearClamp);
        PushUniforms(commands);
        commands.DrawIndexed(UnitQuad.IndexCount);
        base.Render(context);
    }

    private void PushUniforms(ICommandList commands)
    {
        _uniform.Model = Model;
        _uniform.ScaleAndBorderPx = new Vector4(Scale.X, Scale.Y, BorderRadius, Opacity);
        _uniform.UvRect = UvRect;
        if (MaskType == GradientPlane.Type.Linear)
        {
            var rad = MathHelper.DegreesToRadians(AngleDegrees);
            _uniform.MaskParams = new Vector4(MathF.Sin(rad), -MathF.Cos(rad), 0, 0);
        }
        else
        {
            _uniform.MaskParams = new Vector4(RadialCenter.X, RadialCenter.Y, RadialRadii.X, RadialRadii.Y);
        }

        _uniform.MaskType = (int)MaskType;
        _uniform.StopCount = Math.Min(Stops.Count, 8);

        for (var i = 0; i < _uniform.StopCount; i++)
        {
            var v = new Vector4(Stops[i].Position, Stops[i].Alpha, 0, 0);
            switch (i)
            {
                case 0: _uniform.Stop0 = v; break;
                case 1: _uniform.Stop1 = v; break;
                case 2: _uniform.Stop2 = v; break;
                case 3: _uniform.Stop3 = v; break;
                case 4: _uniform.Stop4 = v; break;
                case 5: _uniform.Stop5 = v; break;
                case 6: _uniform.Stop6 = v; break;
                case 7: _uniform.Stop7 = v; break;
            }
        }

        commands.PushUniforms(1, _uniform);
    }

    [StructLayout(LayoutKind.Explicit, Size = 272)]
    private struct Uniform
    {
        [FieldOffset(0)] public Matrix4 Model;
        [FieldOffset(64)] public Vector4 ScaleAndBorderPx;
        [FieldOffset(80)] public Vector4 UvRect;
        [FieldOffset(96)] public Vector4 MaskParams;
        [FieldOffset(112)] public int MaskType;
        [FieldOffset(116)] public int StopCount;
        [FieldOffset(128)] public Vector4 Stop0;
        [FieldOffset(144)] public Vector4 Stop1;
        [FieldOffset(160)] public Vector4 Stop2;
        [FieldOffset(176)] public Vector4 Stop3;
        [FieldOffset(192)] public Vector4 Stop4;
        [FieldOffset(208)] public Vector4 Stop5;
        [FieldOffset(224)] public Vector4 Stop6;
        [FieldOffset(240)] public Vector4 Stop7;
    }
}
