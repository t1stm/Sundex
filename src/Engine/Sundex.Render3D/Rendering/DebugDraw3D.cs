using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Render3D;

/// <summary>How a <see cref="DebugDraw3D" /> shape meets the scene's depth.</summary>
public enum DebugDepth
{
    /// <summary>Hidden parts show at <see cref="DebugDraw3D.HiddenAlpha" />.</summary>
    Tested,

    /// <summary>Drawn over everything, after the tested shapes.</summary>
    OnTop
}

/// <summary>
///     Lines, wire shapes and flat triangles drawn over the finished frame, after tonemapping, such as editor gizmos
///     and game debug views. Add it to <see cref="Scene3DData.CustomGeometry" />. It draws what it holds every frame:
///     <see cref="Clear" /> it and draw again when the shapes change. Lines keep their width in pixels at any
///     distance, and colours are display RGBA. Call it from the render thread.
/// </summary>
public sealed class DebugDraw3D : ICustomGeometry3D, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector3 Position;
        public Vector3 Other;
        public uint Color;
        public float HalfWidth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public Matrix4 ViewProj;
        public Vector2 Viewport;
        public float HiddenAlpha;
        public float Pad;
    }

    private readonly List<Vertex> _tested = [];
    private readonly List<Vertex> _onTop = [];
    private readonly Shader _shader = Render3DShaders.LoadOwned("debug_draw");
    private readonly Pipeline _pipeline;
    private readonly GpuBuffer<Vertex> _buffer = new(BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };
    private int _uploadedTested, _uploadedOnTop;

    public DebugDraw3D()
    {
        var layout = new VertexBufferLayout()
            .Push(VertexFormat.Float, 3)
            .Push(VertexFormat.Float, 3)
            .Push(VertexFormat.NormalizedByte, 4)
            .Push(VertexFormat.Float, 1);
        _pipeline = new Pipeline(new PipelineDescription(_shader, [layout], BlendMode.Alpha));
    }

    /// <summary>Line width in pixels when a call doesn't give one.</summary>
    public float LineWidth { get; set; } = 2f;

    /// <summary>How opaque the hidden parts of <see cref="DebugDepth.Tested" /> shapes are, from 0 to 1.</summary>
    public float HiddenAlpha { get; set; } = 0.2f;

    /// <summary>Vertices held now, both depth modes.</summary>
    public int VertexCount => _tested.Count + _onTop.Count;

    public bool DrawsOverlay => VertexCount > 0;

    public void Clear()
    {
        _tested.Clear();
        _onTop.Clear();
    }

    public void Line(Vector3 a, Vector3 b, Vector4 color, DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        var half = (width > 0f ? width : LineWidth) * 0.5f;
        var packed = Pack(color);
        var list = Queue(depth);
        // Corners a+ and b+ lie on one side: each end measures its side from itself to the other end.
        var first = list.Count;
        CollectionsMarshal.SetCount(list, first + 6);
        var v = CollectionsMarshal.AsSpan(list).Slice(first, 6);
        v[0] = new Vertex { Position = a, Other = b, Color = packed, HalfWidth = half };
        v[1] = v[3] = new Vertex { Position = a, Other = b, Color = packed, HalfWidth = -half };
        v[2] = v[5] = new Vertex { Position = b, Other = a, Color = packed, HalfWidth = -half };
        v[4] = new Vertex { Position = b, Other = a, Color = packed, HalfWidth = half };
    }

    /// <summary>Lines through <paramref name="points" />, back to the first when <paramref name="closed" />.</summary>
    public void Polyline(ReadOnlySpan<Vector3> points, Vector4 color, bool closed = false,
        DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        for (var i = 1; i < points.Length; i++) Line(points[i - 1], points[i], color, depth, width);
        if (closed && points.Length > 2) Line(points[^1], points[0], color, depth, width);
    }

    public void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector4 color, DebugDepth depth = DebugDepth.Tested)
    {
        var packed = Pack(color);
        var list = Queue(depth);
        list.Add(new Vertex { Position = a, Color = packed });
        list.Add(new Vertex { Position = b, Color = packed });
        list.Add(new Vertex { Position = c, Color = packed });
    }

    /// <summary>A flat quad with corners in order around it.</summary>
    public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector4 color, DebugDepth depth = DebugDepth.Tested)
    {
        Triangle(a, b, c, color, depth);
        Triangle(a, c, d, color, depth);
    }

    /// <summary>The edges of the box <paramref name="min" />..<paramref name="max" /> after <paramref name="transform" />.</summary>
    public void WireBox(in Matrix4 transform, Vector3 min, Vector3 max, Vector4 color,
        DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        Span<Vector3> c = stackalloc Vector3[8];
        BoxCorners(transform, min, max, c);
        for (var i = 0; i < 4; i++)
        {
            Line(c[i], c[(i + 1) & 3], color, depth, width);
            Line(c[i + 4], c[((i + 1) & 3) + 4], color, depth, width);
            Line(c[i], c[i + 4], color, depth, width);
        }
    }

    /// <summary>A solid box, such as a scale handle.</summary>
    public void SolidBox(in Matrix4 transform, Vector3 min, Vector3 max, Vector4 color, DebugDepth depth = DebugDepth.Tested)
    {
        Span<Vector3> c = stackalloc Vector3[8];
        BoxCorners(transform, min, max, c);
        Quad(c[0], c[1], c[2], c[3], color, depth);
        Quad(c[4], c[5], c[6], c[7], color, depth);
        for (var i = 0; i < 4; i++)
            Quad(c[i], c[(i + 1) & 3], c[((i + 1) & 3) + 4], c[i + 4], color, depth);
    }

    /// <summary>Draws a projected decal's OBB unit cube <c>[-0.5, 0.5]^3</c> and local <c>-Y</c> projection arrow.</summary>
    public void DecalGizmo(in Matrix4 modelMatrix, Vector4 color, DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        WireBox(in modelMatrix, new Vector3(-0.5f), new Vector3(0.5f), color, depth, width);
        var top = Vector4.TransformRow(new Vector4(0f, 0.5f, 0f, 1f), modelMatrix).Xyz;
        var bottom = Vector4.TransformRow(new Vector4(0f, -0.5f, 0f, 1f), modelMatrix).Xyz;
        var headA = Vector4.TransformRow(new Vector4(0.15f, -0.25f, 0f, 1f), modelMatrix).Xyz;
        var headB = Vector4.TransformRow(new Vector4(-0.15f, -0.25f, 0f, 1f), modelMatrix).Xyz;
        var headC = Vector4.TransformRow(new Vector4(0f, -0.25f, 0.15f, 1f), modelMatrix).Xyz;
        var headD = Vector4.TransformRow(new Vector4(0f, -0.25f, -0.15f, 1f), modelMatrix).Xyz;
        Line(top, bottom, color, depth, width);
        Line(bottom, headA, color, depth, width);
        Line(bottom, headB, color, depth, width);
        Line(bottom, headC, color, depth, width);
        Line(bottom, headD, color, depth, width);
    }

    /// <summary>Draws a lighting probe's influence box or sphere and capture origin crosshair.</summary>
    public void ProbeGizmo(Vector3 center, Vector3 halfExtents, Quaternion rotation, bool isSphere, Vector4 color,
        DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        if (isSphere)
        {
            var r = MathF.Max(halfExtents.X, MathF.Max(halfExtents.Y, halfExtents.Z));
            WireSphere(center, r, color, depth, width);
        }
        else
        {
            var m = Matrix4.CreateScale(halfExtents * 2f) * Matrix4.CreateFromQuaternion(rotation) * Matrix4.CreateTranslation(center);
            WireBox(in m, new Vector3(-0.5f), new Vector3(0.5f), color, depth, width);
        }
        WireSphere(center, 0.28f, color, depth, width);
    }

    public void Circle(Vector3 center, Vector3 normal, float radius, Vector4 color, DebugDepth depth = DebugDepth.Tested,
        float width = 0f, int segments = 48) =>
        Arc(center, normal, AnyPerpendicular(normal), MathHelper.TwoPi, radius, color, depth, width, segments);

    /// <summary>
    ///     An arc around <paramref name="normal" /> through <paramref name="angle" /> radians, counter-clockwise looking
    ///     down the normal, starting towards <paramref name="from" />.
    /// </summary>
    public void Arc(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius, Vector4 color,
        DebugDepth depth = DebugDepth.Tested, float width = 0f, int segments = 48)
    {
        var n = Vector3.Normalize(normal);
        var u = Vector3.Normalize(from - n * Vector3.Dot(from, n));
        var v = Vector3.Cross(n, u);
        var steps = Math.Max(1, (int)MathF.Ceiling(segments * MathF.Abs(angle) / MathHelper.TwoPi));
        var previous = center + u * radius;
        for (var i = 1; i <= steps; i++)
        {
            var (sin, cos) = MathF.SinCos(angle * i / steps);
            var point = center + (u * cos + v * sin) * radius;
            Line(previous, point, color, depth, width);
            previous = point;
        }
    }

    public void WireSphere(Vector3 center, float radius, Vector4 color, DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        var previous = UnitCircle[^1] * radius;
        foreach (var unit in UnitCircle)
        {
            var point = unit * radius;
            Line(center + new Vector3(0f, previous.X, previous.Y), center + new Vector3(0f, point.X, point.Y), color, depth, width);
            Line(center + new Vector3(previous.X, 0f, previous.Y), center + new Vector3(point.X, 0f, point.Y), color, depth, width);
            Line(center + new Vector3(previous.X, previous.Y, 0f), center + new Vector3(point.X, point.Y, 0f), color, depth, width);
            previous = point;
        }
    }

    /// <summary>A capsule whose sphere centres are <paramref name="a" /> and <paramref name="b" />.</summary>
    public void WireCapsule(Vector3 a, Vector3 b, float radius, Vector4 color, DebugDepth depth = DebugDepth.Tested,
        float width = 0f)
    {
        var axis = b - a;
        var n = axis.LengthSquared > 1e-12f ? Vector3.Normalize(axis) : Vector3.UnitY;
        var u = AnyPerpendicular(n);
        var v = Vector3.Cross(n, u);
        Circle(a, n, radius, color, depth, width, 24);
        Circle(b, n, radius, color, depth, width, 24);
        foreach (var side in (ReadOnlySpan<Vector3>)[u, -u, v, -v])
            Line(a + side * radius, b + side * radius, color, depth, width);
        Arc(b, v, u, MathHelper.Pi, radius, color, depth, width, 24);
        Arc(b, -u, v, MathHelper.Pi, radius, color, depth, width, 24);
        Arc(a, -v, u, MathHelper.Pi, radius, color, depth, width, 24);
        Arc(a, u, v, MathHelper.Pi, radius, color, depth, width, 24);
    }

    /// <summary>A cone from a circle at <paramref name="baseCenter" /> to <paramref name="apex" />, solid or wire.</summary>
    public void Cone(Vector3 baseCenter, Vector3 apex, float radius, Vector4 color, bool solid = true,
        DebugDepth depth = DebugDepth.Tested, int segments = 16)
    {
        var axis = apex - baseCenter;
        if (axis.LengthSquared <= 1e-12f) return;
        var n = Vector3.Normalize(axis);
        var u = AnyPerpendicular(n);
        var v = Vector3.Cross(n, u);
        var previous = baseCenter + u * radius;
        for (var i = 1; i <= segments; i++)
        {
            var (sin, cos) = MathF.SinCos(MathHelper.TwoPi * i / segments);
            var point = baseCenter + (u * cos + v * sin) * radius;
            if (solid)
            {
                Triangle(previous, point, apex, color, depth);
                Triangle(point, previous, baseCenter, color, depth);
            }
            else
            {
                Line(previous, point, color, depth);
                Line(point, apex, color, depth);
            }
            previous = point;
        }
    }

    /// <summary>A line from <paramref name="from" /> to <paramref name="to" /> with a solid cone head.</summary>
    public void Arrow(Vector3 from, Vector3 to, Vector4 color, float headLength, float headRadius,
        DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        var axis = to - from;
        var length = axis.Length;
        if (length <= 1e-6f) return;
        var headBase = to - axis * (MathF.Min(headLength, length) / length);
        Line(from, headBase, color, depth, width);
        Cone(headBase, to, headRadius, color, true, depth);
    }

    /// <summary>The edges of the view volume of <paramref name="viewProjection" />, out to <paramref name="farDepth" /> (reversed Z).</summary>
    public void Frustum(in Matrix4 viewProjection, Vector4 color, float farDepth = 0.001f,
        DebugDepth depth = DebugDepth.Tested, float width = 0f)
    {
        var inverse = viewProjection.Inverted();
        Span<Vector3> c = stackalloc Vector3[8];
        for (var i = 0; i < 8; i++)
        {
            var x = (i & 1) == 0 ? -1f : 1f;
            var y = (i & 2) == 0 ? -1f : 1f;
            // Corners 0..3 run around the near plane, 4..7 around the far one, as BoxCorners has them.
            if ((i & 2) != 0) x = -x;
            var clip = new Vector4(x, y, i < 4 ? 1f : farDepth, 1f) * inverse;
            c[i] = clip.Xyz / clip.W;
        }
        for (var i = 0; i < 4; i++)
        {
            Line(c[i], c[(i + 1) & 3], color, depth, width);
            Line(c[i + 4], c[((i + 1) & 3) + 4], color, depth, width);
            Line(c[i], c[i + 4], color, depth, width);
        }
    }

    public void Prepare(ICommandList commands, in Render3DContext context)
    {
        _uploadedTested = _tested.Count;
        _uploadedOnTop = _onTop.Count;
        if (VertexCount == 0) return;
        // Joined for the upload only: the tested shapes, then the ones on top.
        _tested.AddRange(_onTop);
        _buffer.SetData(CollectionsMarshal.AsSpan(_tested));
        CollectionsMarshal.SetCount(_tested, _uploadedTested);
    }

    public void DrawOverlay(ICommandList commands, in Render3DContext context)
    {
        if (context.SceneDepth is not { } sceneDepth) return;
        var size = commands.TargetSize;
        var push = new DrawPush
        {
            ViewProj = context.ViewProjectionNoJitter,
            Viewport = new Vector2(size.X, size.Y),
            HiddenAlpha = Math.Clamp(HiddenAlpha, 0f, 1f)
        };
        commands.SetPipeline(_pipeline);
        commands.SetVertexBuffer(0, _buffer);
        commands.SetTexture(2, sceneDepth, Sampler.NearestClamp);
        if (_uploadedTested > 0)
        {
            commands.PushConstants(push);
            commands.Draw(_uploadedTested);
        }
        if (_uploadedOnTop > 0)
        {
            push.HiddenAlpha = -1f;
            commands.PushConstants(push);
            commands.Draw(_uploadedOnTop, firstVertex: _uploadedTested);
        }
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _shader.Dispose();
    }

    private static readonly Vector2[] UnitCircle = CreateUnitCircle(48);

    private static Vector2[] CreateUnitCircle(int segments)
    {
        var points = new Vector2[segments];
        for (var i = 0; i < segments; i++)
        {
            var (sin, cos) = MathF.SinCos(MathHelper.TwoPi * i / segments);
            points[i] = new Vector2(cos, sin);
        }
        return points;
    }

    private List<Vertex> Queue(DebugDepth depth) => depth == DebugDepth.OnTop ? _onTop : _tested;

    private static uint Pack(Vector4 color)
    {
        static uint Byte(float v) => (uint)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
        return Byte(color.X) | Byte(color.Y) << 8 | Byte(color.Z) << 16 | Byte(color.W) << 24;
    }

    // Corners 0..3 go around the min-Y face, 4..7 around the max-Y face above them.
    private static void BoxCorners(in Matrix4 transform, Vector3 min, Vector3 max, Span<Vector3> corners)
    {
        corners[0] = new Vector3(min.X, min.Y, min.Z);
        corners[1] = new Vector3(max.X, min.Y, min.Z);
        corners[2] = new Vector3(max.X, min.Y, max.Z);
        corners[3] = new Vector3(min.X, min.Y, max.Z);
        for (var i = 0; i < 4; i++) corners[i + 4] = corners[i] with { Y = max.Y };
        for (var i = 0; i < 8; i++) corners[i] = Vector3.TransformPosition(corners[i], transform);
    }

    private static Vector3 AnyPerpendicular(Vector3 n) =>
        Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
}
