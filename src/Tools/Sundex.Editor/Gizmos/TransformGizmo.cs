using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Editor.Gizmos;

public enum GizmoMode
{
    Translate,
    Rotate,
    Scale
}

/// <summary>
///     A part of a <see cref="TransformGizmo" /> the pointer can grab. An axis is an arrow, a ring or a scale handle by
///     <see cref="GizmoMode" />; a plane only moves; the centre moves in the view's plane, turns freely or scales evenly.
/// </summary>
public enum GizmoHandle
{
    None,
    AxisX,
    AxisY,
    AxisZ,
    PlaneYZ,
    PlaneXZ,
    PlaneXY,
    Center
}

/// <summary>Where the gizmo is seen from: it keeps one size on screen and grabs within a few pixels.</summary>
public readonly record struct GizmoView(Vector3 Position, Vector3 Front, Vector3 Right, Vector3 Up, float FieldOfViewY,
    float ViewportHeight)
{
    /// <summary>The world size of one pixel at the depth of <paramref name="point" />.</summary>
    public float WorldPerPixel(Vector3 point) =>
        2f * MathF.Max(0.05f, Vector3.Dot(point - Position, Front)) * MathF.Tan(FieldOfViewY * 0.5f) /
        MathF.Max(1f, ViewportHeight);
}

/// <summary>Step sizes a drag snaps to; zero doesn't snap.</summary>
public readonly record struct GizmoSnap(float Move = 0f, float AngleDegrees = 0f, float Scale = 0f);

/// <summary>
///     What a drag has done since it began: a move, a rotation about the drag's start <see cref="TransformGizmo.Origin" />
///     (row vectors), or a scale along the gizmo's axes.
/// </summary>
public readonly record struct GizmoDelta(Vector3 Translation, Matrix3 Rotation, float AngleDegrees, Vector3 Scale)
{
    public static GizmoDelta Identity => new(Vector3.Zero, Matrix3.Identity, 0f, Vector3.One);
}

/// <summary>Translate, rotate and scale handles at <see cref="Origin" />: hit testing, drag maths and drawing.</summary>
public sealed class TransformGizmo
{
    /// <summary>The length of an axis on screen, in pixels.</summary>
    public const float SizePixels = 110f;

    private const float GrabPixels = 9f;
    private const int RingSegments = 64;

    private static readonly Vector4 HotColor = new(1f, 0.85f, 0.2f, 1f);
    private static readonly Vector4[] AxisColors =
    [
        new(0.95f, 0.3f, 0.3f, 1f),
        new(0.45f, 0.9f, 0.35f, 1f),
        new(0.35f, 0.6f, 1f, 1f)
    ];

    private GizmoView _view;
    private Vector3 _startOrigin;
    private float _startParam;
    private Vector3 _startHit;
    private Vector3 _previous;
    private float _angle;
    private Matrix3 _rotation = Matrix3.Identity;
    private GizmoDelta _last = GizmoDelta.Identity;

    public GizmoMode Mode { get; set; }
    public Vector3 Origin { get; set; }

    /// <summary>The gizmo's X, Y and Z axes in the world, as rows: the world's, or the active object's.</summary>
    public Matrix3 Axes { get; set; } = Matrix3.Identity;

    public GizmoHandle Hover { get; private set; }
    public GizmoHandle Active { get; private set; }
    public bool Dragging => Active != GizmoHandle.None;

    /// <summary>The length of an axis in the world, seen from <paramref name="view" />.</summary>
    public float Size(in GizmoView view) => SizePixels * view.WorldPerPixel(Origin);

    public Vector3 Axis(int i) => i switch { 0 => Axes.Row0, 1 => Axes.Row1, _ => Axes.Row2 };

    public void UpdateHover(in GizmoView view, Vector3 rayOrigin, Vector3 rayDirection) =>
        Hover = Dragging ? Active : HitTest(view, rayOrigin, rayDirection);

    /// <summary>The handle the ray grabs, or <see cref="GizmoHandle.None" />.</summary>
    public GizmoHandle HitTest(in GizmoView view, Vector3 rayOrigin, Vector3 rayDirection)
    {
        var size = Size(view);
        var tolerance = GrabPixels * view.WorldPerPixel(Origin);
        var centerDistance = DistanceToRay(Origin, rayOrigin, rayDirection);
        var best = GizmoHandle.None;
        var bestDistance = tolerance;

        switch (Mode)
        {
            case GizmoMode.Translate:
            case GizmoMode.Scale:
                if (centerDistance < (Mode == GizmoMode.Scale ? 0.15f : 0.1f) * size) return GizmoHandle.Center;
                for (var i = 0; i < 3; i++)
                {
                    var d = RaySegmentDistance(rayOrigin, rayDirection, Origin, Origin + Axis(i) * size, out _);
                    if (d < bestDistance) (best, bestDistance) = ((GizmoHandle)((int)GizmoHandle.AxisX + i), d);
                }
                if (best != GizmoHandle.None || Mode == GizmoMode.Scale) return best;
                for (var i = 0; i < 3; i++)
                {
                    var (u, v) = PlaneAxes(i);
                    if (!RayPlane(rayOrigin, rayDirection, Origin, Axis(i), out var hit)) continue;
                    var a = Vector3.Dot(hit - Origin, u) / size;
                    var b = Vector3.Dot(hit - Origin, v) / size;
                    if (a is >= 0.2f and <= 0.45f && b is >= 0.2f and <= 0.45f)
                        return (GizmoHandle)((int)GizmoHandle.PlaneYZ + i);
                }
                return GizmoHandle.None;

            default:
                for (var i = 0; i < 3; i++)
                {
                    var d = RingDistance(rayOrigin, rayDirection, Axis(i), size);
                    if (d < bestDistance) (best, bestDistance) = ((GizmoHandle)((int)GizmoHandle.AxisX + i), d);
                }
                if (best != GizmoHandle.None) return best;
                return centerDistance < size ? GizmoHandle.Center : GizmoHandle.None;
        }
    }

    /// <summary>Grabs the handle under the ray. Returns false, changing nothing, when there is none.</summary>
    public bool Begin(in GizmoView view, Vector3 rayOrigin, Vector3 rayDirection)
    {
        var handle = HitTest(view, rayOrigin, rayDirection);
        if (handle == GizmoHandle.None) return false;
        BeginHandle(handle, view, rayOrigin, rayDirection);
        return true;
    }

    /// <summary>Grabs <paramref name="handle" /> as the ray points now, as a click on it does.</summary>
    public void BeginHandle(GizmoHandle handle, in GizmoView view, Vector3 rayOrigin, Vector3 rayDirection)
    {
        Active = Hover = handle;
        _view = view;
        _startOrigin = Origin;
        _angle = 0f;
        _rotation = Matrix3.Identity;
        _last = GizmoDelta.Identity;
        var size = Size(view);
        switch (handle)
        {
            case >= GizmoHandle.AxisX and <= GizmoHandle.AxisZ when Mode != GizmoMode.Rotate:
                _startParam = AxisParam(AxisIndex(handle), rayOrigin, rayDirection) ?? 0f;
                if (Mode == GizmoMode.Scale && MathF.Abs(_startParam) < 0.1f * size) _startParam = size;
                break;
            case >= GizmoHandle.AxisX and <= GizmoHandle.AxisZ:
                _previous = RingVector(AxisIndex(handle), rayOrigin, rayDirection) ?? Vector3.Zero;
                break;
            case >= GizmoHandle.PlaneYZ and <= GizmoHandle.PlaneXY:
                RayPlane(rayOrigin, rayDirection, Origin, Axis(handle - GizmoHandle.PlaneYZ), out _startHit);
                break;
            case GizmoHandle.Center when Mode == GizmoMode.Rotate:
                _previous = SphereVector(rayOrigin, rayDirection, size);
                break;
            case GizmoHandle.Center:
                RayPlane(rayOrigin, rayDirection, Origin, view.Front, out _startHit);
                break;
        }
    }

    /// <summary>What the drag has done with the ray pointing as it does now. A ray that says nothing keeps the last result.</summary>
    public GizmoDelta Drag(Vector3 rayOrigin, Vector3 rayDirection, GizmoSnap snap = default)
    {
        if (!Dragging) return GizmoDelta.Identity;
        var size = Size(_view) * 1f;
        switch (Active)
        {
            case >= GizmoHandle.AxisX and <= GizmoHandle.AxisZ when Mode == GizmoMode.Translate:
            {
                var axis = AxisIndex(Active);
                if (AxisParam(axis, rayOrigin, rayDirection) is not { } param) return _last;
                return _last = GizmoDelta.Identity with { Translation = Axis(axis) * Snap(param - _startParam, snap.Move) };
            }
            case >= GizmoHandle.AxisX and <= GizmoHandle.AxisZ when Mode == GizmoMode.Scale:
            {
                var axis = AxisIndex(Active);
                if (AxisParam(axis, rayOrigin, rayDirection) is not { } param) return _last;
                var factor = MathF.Max(0.01f, Snap(param / _startParam, snap.Scale));
                var scale = Vector3.One;
                scale[axis] = factor;
                return _last = GizmoDelta.Identity with { Scale = scale };
            }
            case >= GizmoHandle.AxisX and <= GizmoHandle.AxisZ:
            {
                var axis = AxisIndex(Active);
                if (RingVector(axis, rayOrigin, rayDirection) is not { } vector) return _last;
                var n = Axis(axis);
                _angle += MathF.Atan2(Vector3.Dot(Vector3.Cross(_previous, vector), n), Vector3.Dot(_previous, vector));
                _previous = vector;
                var angle = Snap(_angle, MathHelper.DegreesToRadians(snap.AngleDegrees));
                return _last = GizmoDelta.Identity with
                {
                    Rotation = TransformMath.AxisAngle(n, angle), AngleDegrees = MathHelper.RadiansToDegrees(angle)
                };
            }
            case >= GizmoHandle.PlaneYZ and <= GizmoHandle.PlaneXY:
            {
                var normal = Axis(Active - GizmoHandle.PlaneYZ);
                if (!RayPlane(rayOrigin, rayDirection, _startOrigin, normal, out var hit)) return _last;
                var (u, v) = PlaneAxes(Active - GizmoHandle.PlaneYZ);
                var moved = hit - _startHit;
                return _last = GizmoDelta.Identity with
                {
                    Translation = u * Snap(Vector3.Dot(moved, u), snap.Move) + v * Snap(Vector3.Dot(moved, v), snap.Move)
                };
            }
            case GizmoHandle.Center when Mode == GizmoMode.Rotate:
            {
                var vector = SphereVector(rayOrigin, rayDirection, size);
                _rotation *= TransformMath.Between(_previous, vector);
                _previous = vector;
                var cos = Math.Clamp((_rotation.M11 + _rotation.M22 + _rotation.M33 - 1f) * 0.5f, -1f, 1f);
                return _last = GizmoDelta.Identity with
                {
                    Rotation = _rotation, AngleDegrees = MathHelper.RadiansToDegrees(MathF.Acos(cos))
                };
            }
            case GizmoHandle.Center when Mode == GizmoMode.Scale:
            {
                if (!RayPlane(rayOrigin, rayDirection, _startOrigin, _view.Front, out var hit)) return _last;
                var moved = hit - _startHit;
                var factor = 1f + (Vector3.Dot(moved, _view.Right) + Vector3.Dot(moved, _view.Up)) / size;
                return _last = GizmoDelta.Identity with { Scale = new Vector3(MathF.Max(0.01f, Snap(factor, snap.Scale))) };
            }
            default:
            {
                if (!RayPlane(rayOrigin, rayDirection, _startOrigin, _view.Front, out var hit)) return _last;
                var moved = hit - _startHit;
                return _last = GizmoDelta.Identity with
                {
                    Translation = new Vector3(Snap(moved.X, snap.Move), Snap(moved.Y, snap.Move), Snap(moved.Z, snap.Move))
                };
            }
        }
    }

    public void End() => Active = GizmoHandle.None;

    public void Draw(DebugDraw3D draw, in GizmoView view)
    {
        var size = Size(view);
        const DebugDepth depth = DebugDepth.OnTop;
        switch (Mode)
        {
            case GizmoMode.Translate:
                for (var i = 0; i < 3; i++)
                {
                    var color = ColorOf((GizmoHandle)((int)GizmoHandle.AxisX + i), AxisColors[i]);
                    draw.Arrow(Origin, Origin + Axis(i) * size, color, 0.22f * size, 0.07f * size, depth, 3f);
                    var (u, v) = PlaneAxes(i);
                    var plane = ColorOf((GizmoHandle)((int)GizmoHandle.PlaneYZ + i), AxisColors[i]);
                    var a = Origin + (u * 0.2f + v * 0.2f) * size;
                    var b = Origin + (u * 0.45f + v * 0.2f) * size;
                    var c = Origin + (u * 0.45f + v * 0.45f) * size;
                    var d = Origin + (u * 0.2f + v * 0.45f) * size;
                    draw.Quad(a, b, c, d, plane with { W = 0.35f }, depth);
                    draw.Polyline([a, b, c, d], plane, true, depth, 1.5f);
                }
                draw.Circle(Origin, view.Front, 0.1f * size, ColorOf(GizmoHandle.Center, Vector4.One), depth, 2f, 24);
                break;

            case GizmoMode.Rotate:
                draw.Circle(Origin, view.Front, size * 1.12f,
                    ColorOf(GizmoHandle.Center, new Vector4(0.75f, 0.75f, 0.75f, 0.8f)), depth, 1.5f, RingSegments);
                for (var i = 0; i < 3; i++)
                {
                    var color = ColorOf((GizmoHandle)((int)GizmoHandle.AxisX + i), AxisColors[i]);
                    draw.Circle(Origin, Axis(i), size, color, depth, 3f, RingSegments);
                }
                if (Dragging && Active != GizmoHandle.Center && MathF.Abs(_last.AngleDegrees) > 0.01f)
                    DrawSweep(draw, size);
                break;

            default:
                var box = new Vector3(0.06f * size);
                for (var i = 0; i < 3; i++)
                {
                    var color = ColorOf((GizmoHandle)((int)GizmoHandle.AxisX + i), AxisColors[i]);
                    var end = Origin + Axis(i) * size;
                    draw.Line(Origin, end, color, depth, 3f);
                    draw.SolidBox(Frame(end), -box, box, color, depth);
                }
                draw.SolidBox(Frame(Origin), -box * 1.5f, box * 1.5f, ColorOf(GizmoHandle.Center, Vector4.One), depth);
                break;
        }
    }

    // A fan from where the drag started round to where it is, on the dragged ring.
    private void DrawSweep(DebugDraw3D draw, float size)
    {
        var n = Axis(AxisIndex(Active));
        var start = Vector3.TransformRow(_previous, TransformMath.AxisAngle(n, -_angle));
        if (start.LengthSquared < 1e-8f) return;
        start = Vector3.Normalize(start);
        var angle = MathHelper.DegreesToRadians(_last.AngleDegrees);
        var steps = Math.Max(1, (int)(MathF.Abs(angle) / MathHelper.TwoPi * RingSegments));
        var previous = Origin + start * size;
        var fill = HotColor with { W = 0.25f };
        for (var s = 1; s <= steps; s++)
        {
            var point = Origin + Vector3.TransformRow(start, TransformMath.AxisAngle(n, angle * s / steps)) * size;
            draw.Triangle(Origin, previous, point, fill, DebugDepth.OnTop);
            previous = point;
        }
    }

    private Vector4 ColorOf(GizmoHandle handle, Vector4 color) => Hover == handle ? HotColor : color;

    private Matrix4 Frame(Vector3 position) => new(
        new Vector4(Axes.Row0, 0f), new Vector4(Axes.Row1, 0f), new Vector4(Axes.Row2, 0f), new Vector4(position, 1f));

    private static int AxisIndex(GizmoHandle handle) => handle - GizmoHandle.AxisX;

    // The two axes spanning the plane square across axis i.
    private (Vector3 U, Vector3 V) PlaneAxes(int i) => i switch
    {
        0 => (Axes.Row1, Axes.Row2),
        1 => (Axes.Row0, Axes.Row2),
        _ => (Axes.Row0, Axes.Row1)
    };

    // How far along axis i, from the drag's start origin, the ray passes closest; null when it runs along the axis.
    private float? AxisParam(int i, Vector3 rayOrigin, Vector3 rayDirection)
    {
        var u = Axis(i);
        var b = Vector3.Dot(rayDirection, u);
        var denominator = 1f - b * b;
        if (denominator < 1e-4f) return null;
        var w = rayOrigin - (Dragging ? _startOrigin : Origin);
        return (Vector3.Dot(u, w) - b * Vector3.Dot(rayDirection, w)) / denominator;
    }

    // From the origin towards where the ray meets ring i's plane; null when the ray runs along the plane.
    private Vector3? RingVector(int i, Vector3 rayOrigin, Vector3 rayDirection)
    {
        var origin = Dragging ? _startOrigin : Origin;
        var n = Axis(i);
        if (MathF.Abs(Vector3.Dot(rayDirection, n)) < 0.02f) return null;
        if (!RayPlane(rayOrigin, rayDirection, origin, n, out var hit)) return null;
        var v = hit - origin;
        return v.LengthSquared < 1e-10f ? null : Vector3.Normalize(v);
    }

    // From the origin towards where the ray meets the trackball sphere, or towards its nearest pass outside it.
    private Vector3 SphereVector(Vector3 rayOrigin, Vector3 rayDirection, float radius)
    {
        var origin = Dragging ? _startOrigin : Origin;
        var t = MathF.Max(0f, Vector3.Dot(origin - rayOrigin, rayDirection));
        var closest = rayOrigin + rayDirection * t;
        var distance = (closest - origin).Length;
        var point = distance < radius ? closest - rayDirection * MathF.Sqrt(radius * radius - distance * distance) : closest;
        var v = point - origin;
        return v.LengthSquared < 1e-10f ? -rayDirection : Vector3.Normalize(v);
    }

    private float RingDistance(Vector3 rayOrigin, Vector3 rayDirection, Vector3 normal, float radius)
    {
        var u = TransformMath.AnyPerpendicular(normal);
        var v = Vector3.Cross(normal, u);
        var best = float.MaxValue;
        var previous = Origin + u * radius;
        for (var s = 1; s <= RingSegments; s++)
        {
            var (sin, cos) = MathF.SinCos(MathHelper.TwoPi * s / RingSegments);
            var point = Origin + (u * cos + v * sin) * radius;
            best = MathF.Min(best, RaySegmentDistance(rayOrigin, rayDirection, previous, point, out _));
            previous = point;
        }
        return best;
    }

    private static float Snap(float value, float step) => step > 0f ? MathF.Round(value / step) * step : value;

    /// <summary>How close the ray <paramref name="origin" /> + t <paramref name="direction" />, t &gt;= 0, passes to the point.</summary>
    public static float DistanceToRay(Vector3 point, Vector3 origin, Vector3 direction)
    {
        var t = MathF.Max(0f, Vector3.Dot(point - origin, direction));
        return (origin + direction * t - point).Length;
    }

    /// <summary>The shortest distance between the ray (unit direction, t &gt;= 0) and the segment a..b.</summary>
    public static float RaySegmentDistance(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, out float rayT)
    {
        var u = b - a;
        var w = origin - a;
        var uu = Vector3.Dot(u, u);
        var du = Vector3.Dot(direction, u);
        var dw = Vector3.Dot(direction, w);
        var uw = Vector3.Dot(u, w);
        var denominator = uu - du * du;
        var s = denominator > 1e-8f ? Math.Clamp((uw - du * dw) / denominator, 0f, 1f) : 0f;
        rayT = MathF.Max(0f, Vector3.Dot(a + u * s - origin, direction));
        // The nearest point on the segment to that point of the ray.
        if (uu > 1e-12f) s = Math.Clamp(Vector3.Dot(origin + direction * rayT - a, u) / uu, 0f, 1f);
        return (origin + direction * rayT - (a + u * s)).Length;
    }

    /// <summary>Where the ray meets the plane through <paramref name="point" />; false when it misses or runs along it.</summary>
    public static bool RayPlane(Vector3 origin, Vector3 direction, Vector3 point, Vector3 normal, out Vector3 hit)
    {
        hit = default;
        var denominator = Vector3.Dot(direction, normal);
        if (MathF.Abs(denominator) < 1e-6f) return false;
        var t = Vector3.Dot(point - origin, normal) / denominator;
        if (t < 0f) return false;
        hit = origin + direction * t;
        return true;
    }
}
