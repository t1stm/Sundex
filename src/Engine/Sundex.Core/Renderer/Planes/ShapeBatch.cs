using System.Runtime.InteropServices;
using JetBrains.Annotations;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Attributes;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Core.Renderer.Planes;

/// <summary>
///     Many rounded boxes, outlines, lines and curves in one instanced draw, in the order they were added. Fill it between
///     <see cref="Clear" /> and <see cref="Commit" />; it draws the same shapes until the next fill, and
///     <see cref="RenderTransform" /> moves and scales them all without one.
/// </summary>
[PreloadGraphicsContext]
public sealed class ShapeBatch : IRenderable, IClippable, ITransformable, IGamePreloadable, IDisposable
{
    private const float AllCorners = 15f;

    private static Pipeline _pipeline = null!;

    private readonly GpuBuffer<Shape> _buffer = new(BufferUsage.Vertex);
    private readonly List<Shape> _shapes = [];
    private int _drawn;

    public Vector4i? ClipRect { get; set; }
    public Matrix4? RenderTransform { get; set; }
    public int Count => _shapes.Count;

    [UsedImplicitly]
    public static void Preload(AssetProvider assetProvider) =>
        _pipeline = new Pipeline(new PipelineDescription(assetProvider.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/shaded-instanced"),
            [new VertexBufferLayout().Push(VertexFormat.Float, 3), VertexBufferLayout.Of<Shape>(VertexStepRate.Instance)]));

    public void Clear() => _shapes.Clear();

    /// <summary>Makes what was added since <see cref="Clear" /> the shapes to draw.</summary>
    public void Commit()
    {
        _drawn = _shapes.Count;
        if (_drawn > 0) _buffer.SetData(CollectionsMarshal.AsSpan(_shapes));
    }

    /// <summary>A box, filled or, with an <paramref name="outline" /> width, only its edge.</summary>
    public void Box(Vector2 min, Vector2 max, Vector4 color, float radius = 0f, float outline = 0f)
    {
        var size = max - min;
        if (size.X <= 0f || size.Y <= 0f || color.W <= 0f) return;
        _shapes.Add(new Shape(new Vector4(size.X, 0f, 0f, 0f), new Vector4(0f, size.Y, 0f, 0f), new Vector4(min.X, min.Y, 0f, 1f),
            color, new Vector4(radius, AllCorners, outline, 0f)));
    }

    /// <summary>A line with round ends.</summary>
    public void Line(Vector2 from, Vector2 to, Vector4 color, float width)
    {
        var along = to - from;
        var length = along.Length;
        along = length > 1e-4f ? along / length : Vector2.UnitX;
        var across = new Vector2(-along.Y, along.X);
        var (half, longer) = (width * 0.5f, length + width);
        var corner = from - (along + across) * half;
        _shapes.Add(new Shape(new Vector4(along.X * longer, along.Y * longer, 0f, 0f), new Vector4(across.X * width, across.Y * width, 0f, 0f), new Vector4(corner.X, corner.Y, 0f, 1f),
            color, new Vector4(half, AllCorners, 0f, 0f)));
    }

    /// <summary>A cubic Bézier curve. Its pieces overlap at their ends, so give it an opaque colour.</summary>
    public void Curve(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector4 color, float width)
    {
        var pieces = CurvePieces(a, b, c, d);
        var last = a;
        for (var i = 1; i <= pieces; i++)
        {
            var next = PointOnCurve(a, b, c, d, i / (float)pieces);
            Line(last, next, color, width);
            last = next;
        }
    }

    public static int CurvePieces(Vector2 a, Vector2 b, Vector2 c, Vector2 d) =>
        Math.Clamp((int)(((b - a).Length + (c - b).Length + (d - c).Length) / 12f), 6, 40);

    public static Vector2 PointOnCurve(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float t)
    {
        var s = 1f - t;
        return a * (s * s * s) + b * (3f * s * s * t) + c * (3f * s * t * t) + d * (t * t * t);
    }

    public void Render(in RenderContext context)
    {
        if (_drawn == 0) return;
        var commands = context.Commands;
        commands.SetPipeline(_pipeline);
        commands.SetVertexBuffer(0, UnitQuad.Positions);
        commands.SetVertexBuffer(1, _buffer);
        commands.SetIndexBuffer(UnitQuad.Indices);
        commands.DrawIndexed(UnitQuad.IndexCount, _drawn);
    }

    public void Dispose() => _buffer.Dispose();

    // The rows of the matrix that takes the unit quad to the shape, its colour, and what shaded-instanced.slang calls aShape.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Shape(Vector4 along, Vector4 across, Vector4 corner, Vector4 color, Vector4 form) : IVertexData
    {
        private readonly Vector4 _along = along;
        private readonly Vector4 _across = across;
        private readonly Vector4 _depth = Vector4.UnitZ;
        private readonly Vector4 _corner = corner;
        private readonly Vector4 _color = color;
        private readonly Vector4 _form = form;

        public static void DescribeLayout(VertexBufferLayout layout)
        {
            layout.Push(VertexFormat.Float, 4, columns: 4);
            layout.Push(VertexFormat.Float, 4);
            layout.Push(VertexFormat.Float, 4);
        }
    }
}
