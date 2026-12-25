using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor.Terrain;

/// <summary>What a lane's end is to the one that's picked.</summary>
public enum LaneMark
{
    /// <summary>Nothing is picked, or it can't be led there.</summary>
    Plain,
    Picked,
    Offered,
    Led
}

/// <summary>Draws the ends of lanes as numbered blocks, which point the way one drives, and the ways between them as the edges of a lane.</summary>
public static class LaneMarks
{
    private static readonly Vector4 Light = new(0.933f, 0.953f, 0.937f, 1f);
    private static readonly Vector4 Dark = new(0.063f, 0.102f, 0.09f, 1f);
    private static readonly Vector4 Pink = new(1f, 0.361f, 0.541f, 1f);
    private static readonly Vector4 PalePink = new(1f, 0.616f, 0.725f, 1f);
    private static readonly Vector4 Amber = new(1f, 0.824f, 0.478f, 1f);

    // Half of a mark's height, in halves of its width.
    private const float Tall = 1.13f;

    // Where a lane ends: a block that points on. Where one starts: one with a notch that the first would fit into.
    private static readonly Vector2[] EndShape = [new(0f, Tall), new(1f, 0.33f), new(1f, -Tall), new(-1f, -Tall), new(-1f, 0.33f)];
    private static readonly Vector2[] StartShape = [new(0f, -0.6f), new(1f, -Tall), new(1f, Tall), new(-1f, Tall), new(-1f, -Tall)];

    // Strokes from the lower left corner, one unit wide and high.
    private static readonly Vector2[][] Digits =
    [
        [new(0.5f, 0f), new(0.12f, 0.2f), new(0.05f, 0.5f), new(0.12f, 0.8f), new(0.5f, 1f), new(0.88f, 0.8f), new(0.95f, 0.5f), new(0.88f, 0.2f), new(0.5f, 0f)],
        [new(0.2f, 0.75f), new(0.55f, 1f), new(0.55f, 0f)],
        [new(0.08f, 0.78f), new(0.3f, 0.98f), new(0.65f, 1f), new(0.9f, 0.8f), new(0.85f, 0.55f), new(0.05f, 0f), new(0.95f, 0f)],
        [new(0.08f, 1f), new(0.9f, 1f), new(0.45f, 0.6f), new(0.8f, 0.52f), new(0.92f, 0.28f), new(0.75f, 0.04f), new(0.35f, 0f), new(0.05f, 0.15f)],
        [new(0.72f, 0f), new(0.72f, 1f), new(0.02f, 0.28f), new(0.98f, 0.28f)],
        [new(0.88f, 1f), new(0.2f, 1f), new(0.12f, 0.55f), new(0.55f, 0.62f), new(0.92f, 0.42f), new(0.88f, 0.12f), new(0.5f, 0f), new(0.06f, 0.1f)],
        [new(0.8f, 1f), new(0.35f, 0.7f), new(0.08f, 0.3f), new(0.25f, 0.03f), new(0.65f, 0f), new(0.92f, 0.25f), new(0.75f, 0.55f), new(0.35f, 0.58f), new(0.12f, 0.4f)],
        [new(0.05f, 1f), new(0.95f, 1f), new(0.35f, 0f)],
        [new(0.5f, 0.54f), new(0.14f, 0.75f), new(0.3f, 0.98f), new(0.7f, 0.98f), new(0.86f, 0.75f), new(0.5f, 0.54f), new(0.08f, 0.28f), new(0.28f, 0.01f), new(0.72f, 0.01f), new(0.92f, 0.28f), new(0.5f, 0.54f)],
        [new(0.88f, 0.6f), new(0.65f, 0.42f), new(0.25f, 0.45f), new(0.08f, 0.75f), new(0.35f, 1f), new(0.75f, 0.97f), new(0.92f, 0.7f), new(0.65f, 0.3f), new(0.2f, 0f)]
    ];

    private static float HalfWidthOf(in LaneEnd end) => MathF.Min(end.Width * 0.42f, 1.6f);

    /// <summary>Where its mark is drawn.</summary>
    public static Vector3 PlaceOf(in LaneEnd end) => new(end.Mark.X, end.Arm.Path.At(end.Arm.Along).Position.Y + 0.35f, end.Mark.Y);

    /// <summary>Whether a lane's end is close enough to the camera for its mark to be told from those beside it.</summary>
    public static bool IsShown(in LaneEnd end, in GizmoView view) =>
        PlaceOf(end) is var at && Vector3.Dot(at - view.Position, view.Front) > 0f && HalfWidthOf(end) > view.WorldPerPixel(at) * 2.5f;

    public static void Draw(DebugDraw3D debug, in LaneEnd end, LaneMark mark, bool isFaint, in GizmoView view)
    {
        if (!IsShown(end, view)) return;
        var (fill, line, ink) = (mark, end.LeadsIn, end.IsLed) switch
        {
            (LaneMark.Picked, _, _) => (Pink, Vector4.One, Dark),
            (LaneMark.Led, _, _) => (Pink, Dark, Dark),
            (LaneMark.Offered, true, _) => (Pink with { W = 0.4f }, Pink, Vector4.One),
            (LaneMark.Offered, false, _) => (Dark, Pink, PalePink),
            (_, true, true) => (Light, Dark, Dark),
            (_, false, true) => (Dark, Light, Light),
            (_, true, false) => (Amber, Dark, Dark),
            _ => (Dark, Amber, Amber)
        };
        if (isFaint) (fill.W, line.W, ink.W) = (fill.W * 0.4f, line.W * 0.4f, ink.W * 0.4f);

        var (at, half) = (PlaceOf(end), HalfWidthOf(end));
        var (way, right) = (new Vector3(end.Way.X, 0f, end.Way.Y) * half, new Vector3(-end.Way.Y, 0f, end.Way.X) * half);
        var shape = end.LeadsIn ? EndShape : StartShape;
        Span<Vector3> corners = stackalloc Vector3[shape.Length];
        for (var i = 0; i < corners.Length; i++) corners[i] = at + right * shape[i].X + way * shape[i].Y;
        // All of it can be seen from the first corner.
        for (var i = 2; i < corners.Length; i++) debug.Triangle(corners[0], corners[i - 1], corners[i], fill, DebugDepth.OnTop);
        var pixels = half / view.WorldPerPixel(at);
        debug.Polyline(corners, line, closed: true, DebugDepth.OnTop, Math.Clamp(pixels * 0.16f, 1f, 3f));
        if (pixels < 8f) return;

        // Upright, however the lane runs.
        var side = view.Right with { Y = 0f };
        if (side.LengthSquared < 1e-4f) return;
        side = Vector3.Normalize(side);
        var up = new Vector3(side.Z, 0f, -side.X);
        var (height, width, number) = (half * 0.95f, half * 0.55f, end.Number);
        var middle = at + way * (end.LeadsIn ? -0.2f : 0.3f);
        var isLong = number > 9;
        if (isLong) Digit(number / 10, -0.58f);
        Digit(number % 10, isLong ? 0.58f : 0f);

        void Digit(int digit, float shift)
        {
            var strokes = Digits[digit % 10];
            Span<Vector3> points = stackalloc Vector3[strokes.Length];
            for (var i = 0; i < points.Length; i++)
                points[i] = middle + side * ((strokes[i].X - 0.5f) * width + shift * width * 1.25f) + up * ((strokes[i].Y - 0.5f) * height);
            debug.Polyline(points, ink, closed: false, DebugDepth.OnTop, Math.Clamp(pixels * 0.15f, 1.5f, 4f));
        }
    }

    /// <summary>Draws the way that leads through a junction from a lane to another one, from mark to mark.</summary>
    public static void DrawWay(DebugDraw3D debug, in LaneEnd from, in LaneEnd to, in LaneConnection connection, bool isPicked, in GizmoView view)
    {
        const int steps = 20;
        Span<Vector3> middle = stackalloc Vector3[steps + 3];
        var (start, end) = (PlaceOf(from), PlaceOf(to));
        middle[0] = start;
        middle[^1] = end;
        // Where one road goes on from another there's no room for a curve between the ends, only between the marks.
        var isShort = (connection.D - connection.A).LengthSquared < 8f * 8f;
        var (b, c) = isShort ? RoadJunction.Handles(from.Mark, from.Way, to.Mark, to.Way) : default;
        for (var i = 0; i <= steps; i++)
        {
            var t = isShort ? (i + 1) / (float)(steps + 2) : i / (float)steps;
            var at = isShort ? Bezier(from.Mark, b, c, to.Mark, t) : connection.At(t);
            middle[i + 1] = new Vector3(at.X, float.Lerp(start.Y, end.Y, t), at.Y);
        }
        DrawEdges(debug, middle, HalfWidthOf(from), HalfWidthOf(to), isPicked ? Pink : Light, connection.ByChange, MathF.Min(HalfWidthOf(from), HalfWidthOf(to)) * Tall, view);
    }

    private static Vector2 Bezier(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float t)
    {
        var u = 1f - t;
        return a * (u * u * u) + b * (3f * u * u * t) + c * (3f * u * t * t) + d * (t * t * t);
    }

    /// <summary>Draws where a road between two ends would be.</summary>
    public static void DrawRoad(DebugDraw3D debug, LevelSpline road, in GizmoView view)
    {
        const int steps = 32;
        Span<Vector3> middle = stackalloc Vector3[steps + 1];
        for (var i = 0; i <= steps; i++) middle[i] = LevelSplineMath.EvaluatePosition(road, 0, i / (float)steps) + Vector3.UnitY * 0.35f;
        DrawEdges(debug, middle, road.Width * 0.5f, road.Width * 0.5f, Pink, true, 0f, view);
    }

    /// <summary>Draws the way that would lead from one end to another without a road of its own.</summary>
    public static void DrawJoin(DebugDraw3D debug, in LaneEnd from, in LaneEnd to, in GizmoView view)
    {
        const int steps = 20;
        Span<Vector3> middle = stackalloc Vector3[steps + 1];
        var (start, end) = (PlaceOf(from), PlaceOf(to));
        var (b, c) = RoadJunction.Handles(from.Mark, from.Way, to.Mark, to.Way);
        for (var i = 0; i <= steps; i++)
        {
            var at = Bezier(from.Mark, b, c, to.Mark, i / (float)steps);
            middle[i] = new Vector3(at.X, float.Lerp(start.Y, end.Y, i / (float)steps), at.Y);
        }
        DrawEdges(debug, middle, HalfWidthOf(from), HalfWidthOf(to), Pink, true, HalfWidthOf(from) * Tall, view);
    }

    // Two edges with a tint between them, in dashes for what isn't there, that keep clear of the marks at both ends.
    private static void DrawEdges(DebugDraw3D debug, ReadOnlySpan<Vector3> middle, float half, float endHalf, Vector4 color, bool isDashed, float clear, in GizmoView view)
    {
        var length = 0f;
        for (var i = 1; i < middle.Length; i++) length += (middle[i] - middle[i - 1]).Length;
        var (from, to) = (clear, length - clear);
        if (to - from < 0.2f) return;
        var dash = MathF.Min(MathF.Max(0.6f, view.WorldPerPixel(middle[middle.Length / 2]) * 9f), (to - from) * 0.25f);
        // Every other step is a gap, and both ends are a dash.
        var count = isDashed ? Math.Min(199, (int)((to - from) / dash) | 1) : Math.Clamp((int)((to - from) / 0.8f), 1, 64);
        var tint = color with { W = isDashed ? 0.14f : 0.3f };
        var (segment, before) = (1, 0f);
        (Vector3 Left, Vector3 Right)? last = null;
        for (var i = 0; i <= count; i++)
        {
            var far = float.Lerp(from, to, i / (float)count);
            while (segment < middle.Length - 1 && before + (middle[segment] - middle[segment - 1]).Length < far)
            {
                before += (middle[segment] - middle[segment - 1]).Length;
                segment++;
            }
            var way = middle[segment] - middle[segment - 1];
            var step = way.Length;
            if (step < 1e-4f) continue;
            var at = middle[segment - 1] + way * ((far - before) / step);
            // Between the two directions at a corner, so that the edges don't break there.
            var next = segment < middle.Length - 1 ? middle[segment + 1] - middle[segment] : way;
            var turn = Vector3.Lerp(way, next, Math.Clamp((far - before) / step, 0f, 1f)) with { Y = 0f };
            var side = turn.LengthSquared > 1e-6f ? Vector3.Normalize(new Vector3(-turn.Z, 0f, turn.X)) * float.Lerp(half, endHalf, far / length) : Vector3.Zero;
            var here = (Left: at - side, Right: at + side);
            if (last is { } was)
            {
                debug.Quad(was.Left, was.Right, here.Right, here.Left, tint, DebugDepth.OnTop);
                if (!isDashed || i % 2 == 1)
                {
                    debug.Line(was.Left, here.Left, color, DebugDepth.OnTop, 3f);
                    debug.Line(was.Right, here.Right, color, DebugDepth.OnTop, 3f);
                }
            }
            last = here;
        }
    }
}
