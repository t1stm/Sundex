using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>
///     A place that ends of roads face without reaching it, and the ends that would meet there. Once they're led to it, the
///     roads lie across each other, which makes a junction like any other.
/// </summary>
/// <param name="At">Where they would meet.</param>
/// <param name="Height">How high the roads would be there.</param>
/// <param name="Ends">The ends of roads, which nothing goes on from yet.</param>
public sealed record RoadMeeting(Vector2 At, float Height, JunctionArm[] Ends)
{
    /// <summary>The furthest that an end is led on.</summary>
    public const float Farthest = 80f;

    // The furthest that ends are from a place for it to be found without having been asked for.
    private const float Usual = 50f;
    private const float UsualPair = 30f;
    private const float Steepest = 0.2f;

    // The cosine of the widest angle between the way out of an end and the way to a place that it faces.
    private const float Facing = 0.8f;

    /// <summary>The places that several ends face with nothing in between: three or more, or two of roads that run on as each other.</summary>
    /// <param name="ends">Ends of roads that nothing goes on from.</param>
    public static List<RoadMeeting> Find(IReadOnlyList<JunctionArm> ends, RoadNetwork roads)
    {
        var found = new List<(RoadMeeting Meeting, float Away)>();
        for (var i = 0; i < ends.Count; i++)
        for (var j = i + 1; j < ends.Count; j++)
        {
            var (a, b) = (ends[i], ends[j]);
            if ((a.At - b.At).LengthSquared > Usual * Usual * 4f || a.Path == b.Path || Between(a, b) is not { } at) continue;
            if (!Faces(a, at, Usual) || !Faces(b, at, Usual) || Gathered(a, b, at, ends, roads, Usual) is not { } meeting) continue;
            var away = 0f;
            foreach (var end in meeting.Ends) away += (PlaceOf(end) - meeting.At).Length;
            if (meeting.Ends.Length == 2 && (away > UsualPair || Vector2.Dot(a.Into, b.Into) > -0.9f)) continue;
            found.Add((meeting, away / meeting.Ends.Length));
        }
        // Those of the most roads first. An end only goes to one place.
        found.Sort((a, b) => a.Meeting.Ends.Length != b.Meeting.Ends.Length ? b.Meeting.Ends.Length.CompareTo(a.Meeting.Ends.Length) : a.Away.CompareTo(b.Away));
        var (meetings, taken) = (new List<RoadMeeting>(), new HashSet<JunctionArm>());
        foreach (var (meeting, _) in found)
            if (!Array.Exists(meeting.Ends, taken.Contains))
            {
                meetings.Add(meeting);
                taken.UnionWith(meeting.Ends);
            }
        return meetings;
    }

    /// <summary>Where two ends would meet, even if that's to the side of them, with the others that face the same place. Null when that's too far or behind them.</summary>
    public static RoadMeeting? Of(JunctionArm a, JunctionArm b, IReadOnlyList<JunctionArm> ends, RoadNetwork roads)
    {
        var length = (PlaceOf(a) - PlaceOf(b)).Length;
        if (length > Farthest * 1.5f || a.Path == b.Path) return null;
        // In front of both when they don't face each other.
        var at = Between(a, b) is { } there && Faces(a, there, Farthest) && Faces(b, there, Farthest) ? there
            : (PlaceOf(a) + PlaceOf(b) + (a.Into + b.Into) * MathF.Max(length * 0.5f, 8f)) * 0.5f;
        // Neither turns back.
        if (!Faces(a, at, Farthest, 0f) || !Faces(b, at, Farthest, 0f)) return null;
        var meeting = Gathered(a, b, at, ends, roads, Usual) ?? Made(at, [a, b]);
        return IsLevel(a, meeting) && IsLevel(b, meeting) ? meeting : null;
    }

    /// <summary>An end led to a road, or to a junction, that's there already. Null when it's too far away or doesn't face it.</summary>
    public static RoadMeeting? With(JunctionArm end, Vector2 at, float height)
    {
        var meeting = new RoadMeeting(at, height, [end]);
        return Faces(end, at, Farthest, 0.3f) && IsLevel(end, meeting) ? meeting : null;
    }

    /// <summary>The same for a junction. Roads that end there end in the same place.</summary>
    public static RoadMeeting? With(JunctionArm end, RoadJunction junction)
    {
        if (Array.Exists(junction.Arms, a => a.Path == end.Path)) return null;
        var (at, height, least) = (junction.Position, 0f, float.MaxValue);
        foreach (var arm in junction.Arms)
        {
            height += arm.Path.At(arm.Along).Position.Y / junction.Arms.Length;
            if (arm.Path.Closed || arm.Path.PointAtEnd(!arm.Forward) is var there && (there - junction.Position).Length is var away && away > junction.Radius || away >= least) continue;
            (at, least) = (there, away);
        }
        return With(end, at, height);
    }

    /// <summary>A road with one of its ends led on to a place. What there was of it stays as it is.</summary>
    /// <param name="arrives">The way that it comes to the place, or null for the one that bends the least.</param>
    public static LevelSpline Led(LevelSpline spline, bool atStart, Vector2 to, float height, Vector2? arrives = null)
    {
        LevelSplinePoint[] points = [.. spline.Points];
        var index = atStart ? 0 : points.Length - 1;
        var (into, outOf) = LevelSplineMath.Tangents(spline, index);
        var (back, tip) = (atStart ? outOf : into, points[index].Position);
        var place = new Vector3(to.X, height, to.Y);
        var length = (to - tip.Xz).Length;
        var on = atStart ? spline.Road?.StartOn : spline.Road?.FinishOn;
        if (length > 4f)
        {
            var way = -back.Xz.Normalized();
            // As if both tangents met half way there, which is an arc where it can be one.
            var corner = tip.Xz + way * (length * 0.5f);
            var (leaves, comes) = ((corner - tip.Xz) * (2f / 3f), (corner - to) * (2f / 3f));
            if (arrives is { } there)
            {
                var (b, c) = RoadJunction.Handles(tip.Xz, way, to, there);
                (leaves, comes) = (b - tip.Xz, c - to);
            }
            var ahead = new Vector3(leaves.X, (height - tip.Y) / 3f, leaves.Y);
            points[index] = atStart ? new LevelSplinePoint(tip, ahead, back) : new LevelSplinePoint(tip, back, ahead);
            var inward = new Vector3(comes.X, 0f, comes.Y);
            var last = atStart ? new LevelSplinePoint(place, TangentOut: inward) : new LevelSplinePoint(place, inward);
            points = atStart ? [last, .. points] : [.. points, last];
        }
        else points[index] = new LevelSplinePoint(place);
        spline = spline with { Points = points };
        return on is null ? spline : spline with { Road = atStart ? spline.Road! with { StartOn = null } : spline.Road! with { FinishOn = null } };
    }

    // The end of the spline, which the roadway may lie beside.
    private static Vector2 PlaceOf(JunctionArm end) => end.Path.PointAtEnd(!end.Forward);

    private static float HeightOf(JunctionArm end) => end.Path.At(end.Along).Position.Y;

    private static bool Faces(JunctionArm end, Vector2 at, float farthest, float facing = Facing)
    {
        var way = at - PlaceOf(end);
        var length = way.Length;
        return length <= farthest && (length < 4f || Vector2.Dot(way, end.Into) > length * facing);
    }

    private static bool IsLevel(JunctionArm end, RoadMeeting meeting) =>
        MathF.Abs(HeightOf(end) - meeting.Height) <= MathF.Max(1f, (PlaceOf(end) - meeting.At).Length * Steepest);

    // Where the ways out of two ends cross, or half way between those that face each other.
    private static Vector2? Between(JunctionArm a, JunctionArm b)
    {
        var (from, to) = (PlaceOf(a), PlaceOf(b));
        var way = to - from;
        var cross = Vector2.PerpDot(a.Into, b.Into);
        if (MathF.Abs(cross) > 0.35f) return from + a.Into * (Vector2.PerpDot(way, b.Into) / cross);
        if (Vector2.Dot(a.Into, b.Into) > 0f || Vector2.Dot(way, a.Into) < 0f) return null;
        return MathF.Abs(Vector2.PerpDot(way, a.Into)) < MathF.Max(a.Path.HalfWidth, b.Path.HalfWidth) + 2f ? (from + to) * 0.5f : null;
    }

    // All ends that face the place, and the one that suits all of them best.
    private static RoadMeeting? Gathered(JunctionArm a, JunctionArm b, Vector2 at, IReadOnlyList<JunctionArm> ends, RoadNetwork roads, float farthest)
    {
        if (!IsClear(a, at, roads) || !IsClear(b, at, roads)) return null;
        var all = new List<JunctionArm> { a, b };
        foreach (var end in ends)
            if (!all.Exists(e => e.Path == end.Path) && Faces(end, at, farthest) && MathF.Abs(HeightOf(end) - HeightOf(a)) < MathF.Max(2f, (end.At - a.At).Length * Steepest) &&
                IsClear(end, at, roads)) all.Add(end);
        var meeting = Made(at, [.. all]);
        return all.TrueForAll(end => IsLevel(end, meeting)) ? meeting : null;
    }

    private static RoadMeeting Made(Vector2 at, JunctionArm[] ends)
    {
        var height = 0f;
        foreach (var end in ends) height += HeightOf(end) / ends.Length;
        // The place that's the least beside all ways out, those of wide roads above all, and not far from the first one.
        var (xx, xy, yy, sum) = (0f, 0f, 0f, Vector2.Zero);
        foreach (var end in ends)
        {
            if (!Faces(end, at, Farthest)) return new RoadMeeting(at, height, ends);
            var (right, weight) = (new Vector2(-end.Into.Y, end.Into.X), end.Path.HalfWidth);
            Add(right, weight, PlaceOf(end));
        }
        Add(Vector2.UnitX, 0.05f, at);
        Add(Vector2.UnitY, 0.05f, at);
        var size = xx * yy - xy * xy;
        var best = new Vector2(yy * sum.X - xy * sum.Y, xx * sum.Y - xy * sum.X) / size;
        return new RoadMeeting(Array.TrueForAll(ends, end => Faces(end, best, Farthest)) ? best : at, height, ends);

        void Add(Vector2 across, float weight, Vector2 through)
        {
            xx += across.X * across.X * weight;
            xy += across.X * across.Y * weight;
            yy += across.Y * across.Y * weight;
            sum += across * (Vector2.Dot(across, through) * weight);
        }
    }

    // Whether no other road lies between an end and a place.
    private static bool IsClear(JunctionArm end, Vector2 at, RoadNetwork roads)
    {
        var from = PlaceOf(end);
        var length = (at - from).Length;
        for (var along = 1f; along < length - 4f; along += 3f)
            if (Vector2.Lerp(from, at, along / length) is var there && roads.Find(there.X, there.Y, out _, out _) is { } road && road.Path != end.Path) return false;
        return true;
    }
}
