using System.Runtime.InteropServices;
using JetBrains.Annotations;
using OpenTK.Mathematics;
using Sundex.Core.Renderer.Planes.Blur;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Attributes;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Core.Renderer.Planes;

/// <summary>
///     The plane behind every panel: what ColoredPlane is, plus a per-side border, a
///     radial glow and a frosted backdrop. Follows ColoredPlane's own recipe, since a renderable
///     with a shader of its own has to bring its own quad, uniform block and preload.
/// </summary>
[PreloadGraphicsContext]
public sealed class BoxPlane : Renderable, IGamePreloadable, IBorderRadius
{
    private const int BackdropStep = 64;

    private static Pipeline _pipeline = null!;
    // The frame under a box, and its blur.
    private static readonly RenderTargetPool Copies = new(8);
    private static readonly RenderTargetPool Blurred = new(8);

    public Vector4 BorderColor;
    public Vector4 BorderWidths;
    public Vector4 GlowColor;
    public Vector4 Glow = new(0.5f, 0.5f, 1, 1);

    /// <summary>Box shadow colour (alpha 0 disables the shadow).</summary>
    public Vector4 ShadowColor;

    /// <summary>Box shadow parameters: (offsetX, offsetY, blur, spread) in logical pixels.</summary>
    public Vector4 ShadowParams;

    /// <summary>True for an inset box-shadow drawn inside the box; false for an outer drop shadow.</summary>
    public bool ShadowInset;

    /// <summary>Focus ring / outline colour (alpha 0 disables the outline).</summary>
    public Vector4 OutlineColor;

    /// <summary>Focus ring / outline width in logical pixels.</summary>
    public float OutlineWidth;

    /// <summary>Focus ring / outline offset from the box border (positive = outside, negative = inside).</summary>
    public float OutlineOffset;

    /// <summary>Optional triangle shape mode: 0 = rounded box (default), -1 = up triangle, +1 = down triangle.</summary>
    public int TriangleDirection;

    /// <summary>The blur of what's behind the fill; a strength of 0 draws no backdrop.</summary>
    public BackgroundBlur BackgroundBlur;

    /// <summary>Physical pixels per UI unit, needed to find this box in the framebuffer.</summary>
    public Vector2 PixelScale = Vector2.One;

    public override Shader Shader
    {
        get => _pipeline.Shader;
        set => _pipeline = CreatePipeline(value ?? throw new ArgumentNullException(nameof(value)));
    }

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

    public float BorderRadius { get; set; }

    [UsedImplicitly]
    public static void Preload(AssetProvider assetProvider)
    {
        _pipeline = CreatePipeline(assetProvider.ShaderPool.GetOrLoad("Assets/Shaders/Box/box"));
        Copies.Clear();
        Blurred.Clear();
    }

    private static Pipeline CreatePipeline(Shader shader) =>
        new(new PipelineDescription(shader, [new VertexBufferLayout().Push(VertexFormat.Float, 3)]));

    public override void Render(in RenderContext context)
    {
        var commands = context.Commands;
        // The blur draws passes of its own, so it runs before this draw's state is set.
        var backdrop = BackgroundBlur.Strength > 0 ? BlurBackdrop(commands) : null;
        commands.SetPipeline(_pipeline);
        commands.SetVertexBuffer(0, UnitQuad.Positions);
        commands.SetIndexBuffer(UnitQuad.Indices);
        if (backdrop is { } blurred) commands.SetTexture(2, blurred.Texture, Sampler.LinearClamp);

        var shadowPad = !ShadowInset && ShadowColor.W > 0
            ? MathF.Max(MathF.Abs(ShadowParams.X), MathF.Abs(ShadowParams.Y)) + MathF.Max(0f, ShadowParams.W) + ShadowParams.Z * 2.5f + 2f
            : 0f;
        var outlinePad = OutlineColor.W > 0 && OutlineWidth > 0
            ? MathF.Max(0f, OutlineOffset + OutlineWidth) + 2f
            : 0f;
        var pad = MathF.Max(shadowPad, outlinePad);
        var drawModel = pad > 0
            ? Matrix4.CreateScale(Scale.X + pad * 2f, Scale.Y + pad * 2f, 1f) *
              Matrix4.CreateTranslation(Position.X - pad, Position.Y - pad, Position.Z)
            : Model;

        var uniforms = new Uniform
        {
            Model = drawModel,
            Color = Color,
            BorderColor = BorderColor,
            Border = BorderWidths,
            ScaleRadiusBackdrop = new Vector4(Scale.X, Scale.Y, BorderRadius,
                TriangleDirection < 0 ? -2f : TriangleDirection > 0 ? -3f : (backdrop is null ? -1f : 1f)),
            GlowColor = GlowColor,
            Glow = Glow,
            UvRect = backdrop?.UvRect ?? new Vector4(0, 0, 1, 1),
            ShadowColor = ShadowColor,
            ShadowParams = ShadowParams,
            OutlineColor = OutlineColor,
            Extra = new Vector4(pad, ShadowInset ? 1f : 0f, OutlineWidth, OutlineOffset)
        };
        commands.PushUniforms(1, uniforms);
        commands.DrawIndexed(UnitQuad.IndexCount);
    }

    /// <summary>
    ///     Copies the frame under this box with the margin of real pixels its blur method reads, then blurs the
    ///     copy. The copy is rounded up to <see cref="BackdropStep" /> pixels, so a few pooled textures serve
    ///     every size. Returns the blurred copy and the part of it the box covers.
    /// </summary>
    private (GPUTexture Texture, Vector4 UvRect)? BlurBackdrop(ICommandList commands)
    {
        var method = IBlurMethod.For(BackgroundBlur.Method);
        var margin = method.Margin(BackgroundBlur);
        var target = commands.TargetSize;
        var left = (int)(Position.X * PixelScale.X);
        var top = (int)(Position.Y * PixelScale.Y);
        var width = Math.Max(1, (int)(Scale.X * PixelScale.X));
        var height = Math.Max(1, (int)(Scale.Y * PixelScale.Y));
        var size = new Vector2i(Math.Min(RoundUp(width + 2 * margin), target.X),
            Math.Min(RoundUp(height + 2 * margin), target.Y));
        if (size.X <= 0 || size.Y <= 0) return null;

        // Centre the copy on the box, moved back inside the target.
        var x = Math.Clamp(left - (size.X - width) / 2, 0, target.X - size.X);
        var y = Math.Clamp(top - (size.Y - height) / 2, 0, target.Y - size.Y);
        var copy = Copies.Rent(size);
        var blurred = Blurred.Rent(size);
        commands.CopyFromTarget(new Box2i(x, y, x + size.X, y + size.Y), copy);
        method.Blur(commands, copy, blurred, BackgroundBlur);

        // Texel row 0 holds the top row of the copy.
        return (blurred, new Vector4((left - x) / (float)size.X, (top - y) / (float)size.Y,
            width / (float)size.X, height / (float)size.Y));

        static int RoundUp(int pixels) => (pixels + BackdropStep - 1) / BackdropStep * BackdropStep;
    }

    [StructLayout(LayoutKind.Explicit, Size = 240)]
    public struct Uniform
    {
        [FieldOffset(0)] public Matrix4 Model;
        [FieldOffset(64)] public Vector4 Color;
        [FieldOffset(80)] public Vector4 BorderColor;
        [FieldOffset(96)] public Vector4 Border;
        [FieldOffset(112)] public Vector4 ScaleRadiusBackdrop;
        [FieldOffset(128)] public Vector4 GlowColor;
        [FieldOffset(144)] public Vector4 Glow;
        [FieldOffset(160)] public Vector4 UvRect;
        [FieldOffset(176)] public Vector4 ShadowColor;
        [FieldOffset(192)] public Vector4 ShadowParams;
        [FieldOffset(208)] public Vector4 OutlineColor;
        [FieldOffset(224)] public Vector4 Extra;
    }
}
