using System.Runtime.CompilerServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>The other roads that overlap a paved road, and what becomes of its ends.</summary>
internal sealed class RoadLinks
{
    private const float LongestMerge = 40f;

    /// <summary>A stretch where another road meets this one.</summary>
    internal readonly record struct Link(
        RoadPath Other, float From, float To, float OtherFrom, float OtherTo, int OtherFirstRow, int OtherLastRow, float Radius, bool StopsLines, bool Touches, bool OtherFirst)
    {
        public float Margin => Radius + 1f;
    }

    private readonly Link[] _links;

    private RoadLinks(RoadPath path, Link[] links, RoadEnd start, RoadEnd finish, (float From, float To)[] under) =>
        (Path, _links, _start, _finish, Under) = (path, links, start, finish, under);

    private readonly RoadEnd _start, _finish;

    public RoadPath Path { get; }
    public RoadEnd Start => _start;
    public RoadEnd Finish => _finish;
    public ReadOnlySpan<Link> All => _links;

    /// <summary>Where other roads run under this one's bridges, with room for a pier beside them.</summary>
    public (float From, float To)[] Under { get; }

    /// <summary>Where the edges of the roadway are there, right of the road's middle.</summary>
    public (float Left, float Right) EdgesAt(float along) => (EdgeAt(0, along), EdgeAt(Path.LaneEdges.Length - 1, along));

    /// <summary>Where the left edge of a lane is there, or the right one of the last lane.</summary>
    public float EdgeAt(int edge, float along)
    {
        ref readonly var end = ref along < Path.Length * 0.5f ? ref _start : ref _finish;
        var own = Path.LaneEdges[edge];
        return end.Edges is { } to ? float.Lerp(own, to[edge], RoadProfile.Smooth(1f - MathF.Max(0f, MathF.Min(along, Path.Length - along)) / end.Taper)) : own;
    }

    /// <summary>Where a place across the roadway goes when the roadway isn't as wide as along the rest of the road.</summary>
    public float Across(float along, float side)
    {
        if (!IsLed(along, along)) return side;
        var half = Path.HalfWidth;
        var (left, right) = EdgesAt(along);
        return side <= -half ? left + side + half : side >= half ? right + side - half : float.Lerp(left, right, (side + half) / (2f * half));
    }

    /// <summary>Whether the lanes are led over to those of another road anywhere between two places.</summary>
    public bool IsLed(float from, float to) => _start.Edges is not null && from < _start.Taper || _finish.Edges is not null && to > Path.Length - _finish.Taper;

    /// <summary>How much further from the road's middle an edge is at an end than along the rest of the road.</summary>
    public float Widest => MathF.Max(WidestAt(_start), WidestAt(_finish));

    private float WidestAt(in RoadEnd end) => end.Edges is { } to ? MathF.Max(0f, MathF.Max(-to[0], to[^1]) - Path.HalfWidth) : 0f;

    public static RoadLinks None(RoadPath path) => new(path, [], default, default, []);

    /// <summary>The links of <paramref name="path" /> to others that may come near it.</summary>
    /// <param name="first">Those that keep their height where they meet it, the first one first.</param>
    /// <param name="later">Those that take its height.</param>
    public static RoadLinks Create(RoadPath path, List<RoadPath> first, List<RoadPath> later)
    {
        var all = new List<RoadPath>(first.Count + later.Count + 1);
        all.AddRange(first);
        all.Add(path);
        all.AddRange(later);
        var links = new List<Link>();
        var runs = new List<Run>();
        var (start, end) = path.Closed ? (default, default) : (RoadEnd.Of(all, first.Count, atStart: true), RoadEnd.Of(all, first.Count, atStart: false));
        for (var i = 0; i < all.Count; i++)
        {
            var other = all[i];
            if (other == path) continue;
            var otherFirst = i < first.Count;
            runs.Clear();
            // Always from the first one, so that both find the same.
            if (otherFirst) FindRuns(other, path, runs);
            else FindRuns(path, other, runs);
            foreach (var run in runs)
            {
                var (from, to, otherFrom, otherTo) = otherFirst ? (run.OtherFrom, run.OtherTo, run.From, run.To) : (run.From, run.To, run.OtherFrom, run.OtherTo);
                var radius = RadiusOf(path, other);
                var around = radius + 1f + RoadLayout.Fade + 4f;
                var (firstRow, lastRow) = ((int)MathF.Floor(otherFrom - around), (int)MathF.Ceiling(otherTo + around));
                var otherStart = !other.Closed && firstRow <= 0 ? RoadEnd.Of(all, i, atStart: true) : default;
                var otherEnd = !other.Closed && lastRow >= other.Rows.Length - 1 ? RoadEnd.Of(all, i, atStart: false) : default;
                // Neither a road beside this one, the one that it goes on as nor one that only ends on it interrupts its lines.
                var stops = run.Touches && path.Profile.HasRails == other.Profile.HasRails && (!Passes(path, from, to, start, end) || Passes(other, otherFrom, otherTo, otherStart, otherEnd) &&
                    (other.Profile.Lanes.Count > 1 || path.Profile.Lanes.Count < 2) && !GoOn(path, other));
                links.Add(new Link(other, from, to, otherFrom, otherTo, firstRow, lastRow, radius, stops, run.Touches, otherFirst));
            }
        }
        var under = new List<(float From, float To)>();
        foreach (var other in all)
            if (other != path) FindUnder(path, other, under);
        return new RoadLinks(path, [.. links], start, end, [.. under]);
    }

    // Roads that a bridge takes over one another don't meet.
    internal const float ApartBy = 1.5f;

    /// <summary>Whether two roads are above one another at a place where one lies over the other.</summary>
    internal static bool AreApart(RoadPath a, float along, float height, RoadPath b, float otherAlong, float otherHeight) =>
        MathF.Abs(height - otherHeight) > ApartBy && (a.IsNearBridge(along) || b.IsNearBridge(otherAlong));

    internal static bool AreApart(RoadPath a, int row, RoadPath b, int otherRow)
    {
        if (a.Profile.Bridges.Count + b.Profile.Bridges.Count == 0) return false;
        ref readonly var here = ref a.Rows[row];
        ref readonly var there = ref b.Rows[otherRow];
        return AreApart(a, here.Distance, here.Height, b, there.Distance, there.Height);
    }

    // The row of a road that comes nearest to one of another's and isn't above or below it, or -1.
    private static int NearestRow(RoadPath of, RoadPath from, int row, float limit, out float distance)
    {
        var nearest = of.NearestRow(from.Rows[row].Centre, limit, out distance);
        return nearest < 0 || AreApart(from, row, of, nearest) ? -1 : nearest;
    }

    private static void FindUnder(RoadPath path, RoadPath other, List<(float From, float To)> under)
    {
        if (path.Profile.Bridges.Count == 0) return;
        const float pier = 1.5f;
        var reach = other.HalfWidth + other.Profile.WidestSide + path.HalfWidth * 0.8f + pier;
        var from = -1f;
        var rows = path.Rows;
        for (var row = 0; row < rows.Length; row++)
        {
            var isUnder = path.IsBridge(rows[row].Distance) && other.NearestRow(rows[row].Centre, reach, out _) is >= 0 and var there &&
                          rows[row].Height - other.Rows[there].Height > ApartBy;
            if (isUnder && from < 0f) from = rows[row].Distance;
            if (from < 0f || isUnder && row < rows.Length - 1) continue;
            under.Add((from, rows[row].Distance));
            from = -1f;
        }
    }

    // Whether a road goes on past a meeting, if only as another one.
    private static bool Passes(RoadPath path, float from, float to, in RoadEnd start, in RoadEnd end) =>
        path.Closed || (from > 0.5f || !start.Joined || start.Goes) && (to < path.Length - 0.5f || !end.Joined || end.Goes);

    // Whether the two only touch with their ends and run the same way there.
    private static bool GoOn(RoadPath path, RoadPath other)
    {
        if (path.Closed || other.Closed) return false;
        foreach (var atStart in (ReadOnlySpan<bool>)[true, false])
        foreach (var otherAtStart in (ReadOnlySpan<bool>)[true, false])
        {
            var ((at1, out1), (at2, out2)) = (path.EndAt(atStart), other.EndAt(otherAtStart));
            if (Vector2.Dot(out1, out2) >= -0.6f) continue;
            if ((path.PointAtEnd(atStart) - other.PointAtEnd(otherAtStart)).LengthSquared < 1f) return true;
            // One of the two carriageways that a road parts into lies on one side of its end.
            var (away, wide) = (at2 - at1, path.HalfWidth > other.HalfWidth ? out1 : out2);
            if (MathF.Abs(Vector2.Dot(away, wide)) < RoadEnd.Abreast && MathF.Abs(Vector2.PerpDot(away, wide)) < MathF.Max(path.HalfWidth, other.HalfWidth)) return true;
        }
        return false;
    }

    // A track has no corners with the streets that it runs through.
    internal static float RadiusOf(RoadPath a, RoadPath b) =>
        a.Profile.HasRails != b.Profile.HasRails ? 0f : Math.Clamp(1f + 1.6f * MathF.Min(a.HalfWidth, b.HalfWidth), 3f, 9f);

    private readonly record struct Run(float From, float To, bool Touches, float OtherFrom = 0f, float OtherTo = 0f);

    // Where two roadways overlap, or one lies on the other's sidewalk, with what's next to it for as long as their sidewalks do.
    private static void FindRuns(RoadPath a, RoadPath b, List<Run> runs)
    {
        var touching = a.HalfWidth + b.HalfWidth;
        var onSidewalk = touching + MathF.Max(a.Profile.WidestSide, b.Profile.WidestSide);
        var close = touching + a.Profile.WidestSide + b.Profile.WidestSide + 0.3f;
        var rows = a.Rows;
        var (from, firstHit, lastHit, before) = (-1f, -1f, -1f, float.MaxValue);
        var touches = false;
        var firstRun = runs.Count;
        for (var row = 0; row < rows.Length; row++)
        {
            if (from < 0f && row % RoadPath.RowsPerBlock == 0 && !b.MayBeNear(a.BlockAt(row), close))
            {
                before = float.MaxValue;
                row += RoadPath.RowsPerBlock - 1;
                continue;
            }
            var along = rows[row].Distance;
            if (NearestRow(b, a, row, close, out var distance) < 0) distance = float.MaxValue;
            if (distance < close)
            {
                if (from < 0f) from = row == 0 ? 0f : Crossing(rows[row - 1].Distance, before, along, distance);
                touches |= distance < touching - 0.1f;
                if (distance < onSidewalk - 0.1f)
                {
                    if (firstHit < 0f) firstHit = along;
                    lastHit = along;
                }
            }
            else if (from >= 0f) Finish(Crossing(rows[row - 1].Distance, before, along, distance));
            before = distance;
        }
        if (from >= 0f) Finish(a.Length);

        // One over the start of a closed road.
        if (a.Closed && runs.Count - firstRun > 1 && runs[firstRun].From <= 0f && runs[^1].To >= a.Length)
        {
            runs[firstRun] = runs[firstRun] with { From = runs[^1].From - a.Length, Touches = runs[firstRun].Touches || runs[^1].Touches };
            runs.RemoveAt(runs.Count - 1);
        }
        for (var i = firstRun; i < runs.Count; i++) runs[i] = WithOther(runs[i]);

        float Crossing(float near, float distance, float far, float next) =>
            distance > 1e6f || next > 1e6f ? distance > next ? far : near : float.Lerp(near, far, Math.Clamp((close - distance) / (next - distance), 0f, 1f));

        void Finish(float to)
        {
            if (firstHit >= 0f) runs.Add(new Run(MathF.Max(from, firstHit - LongestMerge), MathF.Min(to, lastHit + LongestMerge), touches));
            (from, firstHit, lastHit, touches) = (-1f, -1f, -1f, false);
        }

        // The rows of the other road beside the run, and on from there for as long as it's close.
        Run WithOther(Run run)
        {
            var pieces = b.Rows.Length - 1;
            var (least, most, last) = (int.MaxValue, int.MinValue, int.MinValue);
            for (var along = run.From; along <= run.To + 0.5f; along += 1f)
            {
                if (NearestRow(b, a, a.RowAt(a.Wrap(along)), close + 1f, out _) is not (>= 0 and var row)) continue;
                if (b.Closed && last != int.MinValue)
                    while (Math.Abs(row - last) > pieces / 2) row += row < last ? pieces : -pieces;
                last = row;
                (least, most) = (Math.Min(least, row), Math.Max(most, row));
            }
            if (last == int.MinValue) return run;
            return run with { OtherFrom = Outwards(least, -1), OtherTo = Outwards(most, 1) };

            float Outwards(int row, int step)
            {
                var there = 0f;
                for (var n = 0; n <= LongestMerge; n++, row += step)
                {
                    if (!b.Closed && (row < 0 || row > pieces)) return row < 0 ? 0f : b.Length;
                    if (NearestRow(a, b, (row % pieces + pieces) % pieces + (row == pieces && !b.Closed ? pieces : 0), close, out var distance) < 0)
                        distance = float.MaxValue;
                    if (distance >= close)
                        return (n == 0 ? row : row - step * (1f - (distance > 1e6f ? 0f : (close - there) / (distance - there)))) * b.Length / pieces;
                    there = distance;
                }
                return (row - step) * b.Length / pieces;
            }
        }
    }
}

/// <summary>
///     A paved road among all others around it. Where roads meet they share one surface: any of them gives the same height,
///     rounded corners, curb and sidewalk for a place. Each road builds the part of it that's nearest to its own roadway.
/// </summary>
// ponytail: a road that meets itself, such as a loop that ends on its own start, still only overlaps itself.
internal sealed class RoadLayout
{
    // How far from its edge a road still pulls the height of others towards its own.
    private const float Blend = 10f;
    // How far from its edge a road has a say in the sidewalk.
    private const float SidewalkReach = 8f;
    // Past the corners of a meeting, the other road is gone after this many metres.
    public const float Fade = 8f;
    private const float FarAway = 50f;
    // ponytail: a way that leads further than this from all roads keeps grass in its middle. Give it a mesh of its own then.
    private const float Furthest = 14f;
    // ponytail: where more roads than this meet at one place, those found last are left out there.
    private const int MostAtOnce = 16;

    /// <summary>The value of <see cref="Spot.Lines" /> where nothing interrupts the road's lines.</summary>
    public const float LinesGoOn = 3f;

    /// <summary>The surface at one place.</summary>
    /// <param name="Outside">How far the edge of the shared roadway is, below 0 on it.</param>
    /// <param name="Own">Above 0 where the place is this road's to build.</param>
    /// <param name="Height">Of the roadway there, or of its edge, without potholes.</param>
    /// <param name="Slope">How much it rises per metre towards +X and +Z.</param>
    /// <param name="Beside">What's beyond the edge of the roadway.</param>
    /// <param name="Lines">How far the road is that interrupts this one's lines, up to <see cref="LinesGoOn" />.</param>
    /// <param name="Yields">Whether that road goes first.</param>
    internal readonly record struct Spot(float Outside, float Own, float Height, Vector2 Slope, RoadSide Beside, float Lines, bool Yields)
    {
        public float Cover => Beside.Cover;
        public float Surface => Height + Beside.Rise(Outside);
    }

    private readonly RoadLinks[] _roads; // those that go first come first
    private readonly int[][] _others; // which road each link of each road goes to, or -1
    private readonly int _self;
    private readonly RoadFill[] _fills;
    private readonly Vector2[] _joints; // where three roads or more meet with their ends or beside one

    private RoadLayout(RoadLinks[] roads, int self, RoadFill[] fills)
    {
        (_roads, _self, _fills) = (roads, self, fills);
        var places = new Dictionary<Guid, int>(roads.Length);
        for (var i = 0; i < roads.Length; i++) places[roads[i].Path.SplineId] = i;
        _others = Array.ConvertAll(roads, r =>
        {
            var others = new int[r.All.Length];
            for (var i = 0; i < others.Length; i++) others[i] = places.GetValueOrDefault(r.All[i].Other.SplineId, -1);
            return others;
        });
        var ends = new List<Vector2>();
        foreach (var road in roads)
        {
            if (road.Start.Joined) ends.Add(road.Path.PointAtEnd(true));
            if (road.Finish.Joined) ends.Add(road.Path.PointAtEnd(false));
        }
        _joints = [.. ends.Where(e => ends.Count(o => (o - e).LengthSquared < 25f) > 1)];
        Reach = Path.Profile.WidestSide;
        foreach (var road in roads)
        {
            if (road == Own) continue;
            var radius = RoadLinks.RadiusOf(Path, road.Path);
            var cover = MathF.Max(Path.Profile.WidestSide, road.Path.Profile.WidestSide) + 0.1f;
            // How far the tip of a rounded corner is from both roads.
            Reach = MathF.Max(Reach, MathF.Max(cover, radius - (radius - cover) / MathF.Sqrt(2f)) + 0.1f);
        }
        foreach (var fill in fills) Reach = MathF.Max(Reach, MathF.Min(Furthest, fill.Depth + Path.Profile.WidestSide + 0.1f));
    }

    private RoadLinks Own => _roads[_self];
    public RoadPath Path => Own.Path;
    public RoadEnd Start => Own.Start;
    public RoadEnd Finish => Own.Finish;

    /// <inheritdoc cref="RoadLinks.Under" />
    public (float From, float To)[] Under => Own.Under;

    /// <summary>How far from the roadway's edge this road may have to build.</summary>
    public float Reach { get; }

    /// <summary>Whether a place is where the ends of roads lie beside each other.</summary>
    public bool IsNearEnds(Vector2 at)
    {
        foreach (var joint in _joints)
            if ((joint - at).LengthSquared < 36f) return true;
        return false;
    }

    /// <summary>How far past an end this road may have to build.</summary>
    public float ReachPast(bool atStart)
    {
        var reach = (atStart ? Start : Finish).Reach(Reach);
        var (end, outward) = Path.EndAt(atStart);
        foreach (var fill in _fills)
        {
            if (fill.DistanceTo(end, FarAway) >= Path.HalfWidth + Reach) continue;
            var side = 0f;
            foreach (var road in _roads) side = MathF.Max(side, road.Path.Profile.WidestSide);
            // As far as what's paved goes, with a sidewalk around it.
            var furthest = Vector2.Dot(new Vector2(outward.X > 0f ? fill.Max.X : fill.Min.X, outward.Y > 0f ? fill.Max.Y : fill.Min.Y) - end, outward);
            reach = MathF.Max(reach, MathF.Min(Furthest, MathF.Max(Reach, furthest + side)));
        }
        return reach;
    }

    /// <summary>Where others meet this road.</summary>
    public ReadOnlySpan<RoadLinks.Link> Meets => Own.All;

    public static RoadLayout Alone(RoadPath path) => new([RoadLinks.None(path)], 0, []);

    /// <summary>Some roads that meet each other, as each of them sees that, without any others.</summary>
    /// <param name="roads">The one that goes first comes first.</param>
    public static RoadLayout[] Among(List<RoadLinks> roads)
    {
        RoadLinks[] all = [.. roads];
        var layouts = new RoadLayout[all.Length];
        for (var i = 0; i < layouts.Length; i++) layouts[i] = new RoadLayout(all, i, []);
        return layouts;
    }

    /// <param name="linksOf">Gives the links of the other roads.</param>
    /// <param name="inOrder">Compares two roads by which one goes first.</param>
    /// <param name="junctions">Those along the road.</param>
    public static RoadLayout Create(RoadLinks own, Func<RoadPath, RoadLinks?> linksOf, Comparison<RoadPath> inOrder, List<RoadJunction> junctions)
    {
        // A road that only meets one that this one meets still bends the surface where those two do.
        const float around = 30f;
        var roads = new List<RoadLinks> { own };
        var known = new HashSet<Guid> { own.Path.SplineId };
        for (var i = 0; i < roads.Count; i++)
            foreach (ref readonly var link in roads[i].All)
            {
                if (known.Contains(link.Other.SplineId) || i > 0 && !IsNear(own.Path, roads[i].Path, link) || linksOf(link.Other) is not { } links) continue;
                known.Add(link.Other.SplineId);
                roads.Add(links);
            }
        roads.Sort((a, b) => inOrder(a.Path, b.Path));
        var fills = new List<RoadFill>();
        foreach (var junction in junctions)
            if (RoadFill.Of(junction) is { } fill) fills.Add(fill);
        return new RoadLayout([.. roads], roads.IndexOf(own), [.. fills]);

        static bool IsNear(RoadPath own, RoadPath path, in RoadLinks.Link link)
        {
            for (var along = link.From; along <= link.To + 10f; along += 10f)
                if (own.NearestRow(path.At(path.Wrap(MathF.Min(along, link.To))).Position.Xz, around, out _) >= 0) return true;
            return false;
        }
    }

    /// <summary>Whether another road has a say anywhere between two places along this one.</summary>
    public bool IsMeeting(float from, float to)
    {
        if (Own.IsLed(from, to)) return true;
        foreach (ref readonly var meet in Meets)
        {
            var reach = meet.Margin + Fade;
            if (from < meet.To + reach && to > meet.From - reach) return true;
            if (Path.Closed && (from - Path.Length < meet.To + reach && to - Path.Length > meet.From - reach ||
                                from + Path.Length < meet.To + reach && to + Path.Length > meet.From - reach)) return true;
        }
        return false;
    }

    private static float Strength(RoadPath path, float along, float from, float to, float margin)
    {
        var outside = MathF.Max(from - along, along - to);
        if (path.Closed)
            outside = MathF.Min(outside, MathF.Min(MathF.Max(from - along + path.Length, along - path.Length - to), MathF.Max(from - along - path.Length, along + path.Length - to)));
        return 1f - RoadProfile.Smooth((outside - margin) / Fade);
    }

    private struct Near
    {
        public RoadPath Path;
        public float Outside, Height;
        public float Lateral; // as Outside, for a road without ends
        public Vector2 Slope, Along;
        public Vector2 Away; // from the road's middle to the place
        public Vector2 Body; // from its end to the rest of it, or 0 when it doesn't end on another
        public RoadSide Side;
        public bool IsBeyond, Goes;
        public Vector2 End;

        // Whether a place is on that side of the other road where this one is.
        public readonly bool Faces(in Near other) => Body == Vector2.Zero || Vector2.Dot(other.Away, Body) > 0f;
    }

    /// <summary>Where the edges of the roadway are there, right of the road's middle.</summary>
    public (float Left, float Right) EdgesAt(float along) => Own.EdgesAt(along);

    /// <inheritdoc cref="RoadLinks.Widest" />
    public float Widest => Own.Widest;

    /// <summary>Where a place across the roadway is when it's as wide as along the rest of the road.</summary>
    public float Across(float along, float side) => Own.Across(along, side);

    private static Near Measure(RoadLinks road, in RoadPath.Place at, float further)
    {
        var path = road.Path;
        var end = at.Along < path.Length * 0.5f ? road.Start : road.Finish;
        var (left, rightEdge) = road.EdgesAt(at.Along);
        // From the crown, which stays in the middle of the roadway.
        var across = at.Side - (left + rightEdge) * 0.5f;
        var half = (rightEdge - left) * 0.5f;
        var lateral = MathF.Abs(across) - half;
        var past = at.Beyond - end.Extension;
        var right = new Vector2(-at.Direction.Y, at.Direction.X);
        return new Near
        {
            Path = path,
            Outside = further + (at.Beyond <= 0f ? lateral : lateral > 0f && past > 0f ? new Vector2(lateral, past).Length : MathF.Max(lateral, past)),
            Lateral = further + lateral,
            IsBeyond = at.Beyond > 0f,
            Goes = end.Goes,
            End = path.PointAtEnd(at.Along < path.Length * 0.5f),
            Away = across > 0f ? right : -right,
            Body = !end.Joined ? Vector2.Zero : at.Along < path.Length * 0.5f ? at.Direction : -at.Direction,
            Height = at.Height + RoadProfile.Lift + RoadPath.Camber * MathF.Max(0f, -lateral),
            Slope = at.Direction * at.Grade - right * (RoadPath.Camber * Math.Clamp(across / MathF.Max(half, 0.1f), -1f, 1f)),
            Along = at.Direction,
            Side = RoadSide.Of(path.Profile, across > 0f, at.Along)
        };
    }

    /// <summary>The surface at a point that's at <paramref name="own" /> on this road.</summary>
    public Spot At(Vector2 point, in RoadPath.Place own)
    {
        // The roads that have a say at the point, this one first.
        var near = new NearList();
        Span<int> ids = stackalloc int[MostAtOnce];
        Span<float> strengths = stackalloc float[MostAtOnce];
        Span<float> alongs = stackalloc float[MostAtOnce];
        (ids[0], strengths[0], alongs[0]) = (_self, 1f, own.Along);
        near[0] = Measure(Own, own, 0f);
        var count = 1;
        var (stops, yields) = (LinesGoOn, false);
        if (Meets.Length > 0)
        {
            // From road to road, for as long as they meet near the point.
            Span<byte> queue = stackalloc byte[MostAtOnce * 4];
            queue[0] = 0;
            for (var (next, end) = (0, 1); next < end; next++)
            {
                var from = queue[next];
                var road = _roads[ids[from]];
                var links = road.All;
                for (var i = 0; i < links.Length; i++)
                {
                    var id = _others[ids[from]][i];
                    if (id < 0) continue;
                    ref readonly var link = ref links[i];
                    var strength = strengths[from] * Strength(road.Path, alongs[from], link.From, link.To, link.Margin);
                    if (strength <= 1e-4f) continue;
                    var to = ids[..count].IndexOf(id);
                    if (to >= 0 && strength <= strengths[to] || to < 0 && count == MostAtOnce) continue;
                    var other = _roads[id];
                    var at = other.Path.Locate(point, link.OtherFirstRow, link.OtherLastRow);
                    strength *= Strength(other.Path, at.Along, link.OtherFrom, link.OtherTo, link.Margin);
                    if (strength <= (to < 0 ? 0f : strengths[to]) + 1e-4f) continue;
                    if (to < 0) to = count++;
                    (ids[to], strengths[to], alongs[to]) = (id, strength, at.Along);
                    near[to] = Measure(other, at, (1f - strength) * 14f);
                    if (from == 0 && link.StopsLines && near[to].Outside < stops) (stops, yields) = (near[to].Outside, id < _self);
                    if (end < queue.Length) queue[end++] = (byte)to;
                }
            }
        }
        // Those that go first come first.
        Span<byte> order = stackalloc byte[MostAtOnce];
        for (var i = 0; i < count; i++)
        {
            var place = i;
            for (; place > 0 && ids[order[place - 1]] > ids[i]; place--) order[place] = order[place - 1];
            order[place] = (byte)i;
        }

        var mine = near[0].Outside;
        var (outside, belongs) = (mine, FarAway);
        var (height, slope, left) = (0f, Vector2.Zero, 1f);
        var (side, weights) = (default(RoadSide), 0f);
        for (var n = 0; n < count; n++)
        {
            var i = order[n];
            ref var road = ref near[i];
            outside = MathF.Min(outside, road.Outside);
            if (ids[i] < _self) belongs = MathF.Min(belongs, road.Outside - MathF.Max(mine, 0f));
            else if (ids[i] > _self) belongs = MathF.Min(belongs, MathF.Max(road.Outside, MathF.Min(0f, -mine)) - mine);

            // The first road keeps its height, and those after it take what's left.
            var beside = MathF.Max(road.Outside, 0f);
            var share = left * RoadProfile.Smooth(1f - beside / Blend);
            height += road.Height * share;
            slope += road.Slope * share;
            left -= share;
            var weight = MathF.Max(0f, SidewalkReach - beside);
            // A track along a street leaves the street its sidewalk.
            if (road.Path.Profile.HasRails) weight *= 0.01f;
            // One that ends here has nothing on the far side.
            for (var j = 0; j < count && road is { IsBeyond: true, Goes: false }; j++)
                if (j != i && !road.Faces(near[j])) weight = 0f;
            side += road.Side * (weight * weight);
            weights += weight * weight;

            for (var m = n + 1; m < count; m++)
            {
                var j = order[m];
                // Past the end of one of them, only the corner between the two is round.
                if ((road.IsBeyond || near[j].IsBeyond) && !(road.Faces(near[j]) && near[j].Faces(road))) continue;
                if (road.IsBeyond && near[j].IsBeyond && (road.End - near[j].End).LengthSquared > 4f) continue;
                var across = MathF.Abs(road.Along.X * near[j].Along.Y - road.Along.Y * near[j].Along.X);
                var radius = RoadLinks.RadiusOf(road.Path, near[j].Path) * MathF.Min(1f, across * 1.15f);
                var (u, v) = (radius - road.Lateral, radius - near[j].Lateral);
                if (u <= 0f || v <= 0f) continue;
                // Two that only meet a third one have no corner in common.
                var together = Together(ids[i], alongs[i], ids[j], alongs[j]);
                if (together <= 0f) continue;
                if (together < 1f)
                {
                    radius *= together;
                    (u, v) = (radius - road.Lateral, radius - near[j].Lateral);
                    if (u <= 0f || v <= 0f) continue;
                }
                // Deeper than the roads by no more than a round corner makes it, since those that lie on each other share an edge.
                outside = MathF.Min(outside, MathF.Max(radius - MathF.Sqrt(u * u + v * v), MathF.Min(road.Outside, near[j].Outside) - radius * 0.4143f));
            }
        }
        foreach (var fill in _fills) outside = MathF.Min(outside, fill.DistanceTo(point, FarAway));
        if (left > 0.999f) (height, slope, left) = (near[0].Height, near[0].Slope, 0f);
        return new Spot(outside, belongs, height / (1f - left), slope / (1f - left), weights > 1e-4f ? side * (1f / weights) : near[0].Side, stops, yields);
    }

    // How much two roads meet each other there, from 0 to 1.
    private float Together(int a, float along, int b, float otherAlong)
    {
        var most = 0f;
        var links = _roads[a].All;
        for (var i = 0; i < links.Length; i++)
        {
            if (_others[a][i] != b) continue;
            ref readonly var link = ref links[i];
            most = MathF.Max(most, Strength(_roads[a].Path, along, link.From, link.To, link.Margin) *
                                   Strength(_roads[b].Path, otherAlong, link.OtherFrom, link.OtherTo, link.Margin));
        }
        return most;
    }

    [InlineArray(MostAtOnce)]
    private struct NearList
    {
        private Near _first;
    }

    /// <summary>The height of the surface at a point, if this road or a corner that it shares is there.</summary>
    /// <param name="isBridge">Whether it's off the ground there.</param>
    public bool TrySurface(Vector2 point, out float height, out bool isBridge)
    {
        (height, isBridge) = (0f, false);
        if (Meets.Length > 0 && Path.NearestRow(point, Path.HalfWidth + Own.Widest + Reach + 2f, out _) is >= 0 and var row &&
            Path.Locate(point, row - 2, row + 3) is var place && IsMeeting(place.Along, place.Along))
        {
            var spot = At(point, place);
            if (spot.Outside > spot.Cover) return false;
            isBridge = Path.IsBridge(place.Along);
            height = spot.Surface - (spot.Own > 0f && place.Beyond == 0f ? Path.PotholeDepth(place.Along, place.Side) : 0f);
            return true;
        }
        if (!Path.TryLocate(point, out var along, out var side)) return false;
        isBridge = Path.IsBridge(along);
        height = Path.Point(along, side).Y;
        return true;
    }

    /// <summary>Whether the road meets the same others in the same way as in <paramref name="other" />.</summary>
    public bool IsSame(RoadLayout other)
    {
        if (_roads.Length != other._roads.Length || _self != other._self || !Under.AsSpan().SequenceEqual(other.Under) || _fills.Length != other._fills.Length) return false;
        for (var i = 0; i < _fills.Length; i++)
            if (!_fills[i].IsSame(other._fills[i])) return false;
        for (var i = 0; i < _roads.Length; i++)
        {
            var (a, b) = (_roads[i], other._roads[i]);
            if (ReferenceEquals(a, b)) continue;
            if (a.Path.SplineId != b.Path.SplineId || !RoadEnd.AreSame(a.Start, b.Start) || !RoadEnd.AreSame(a.Finish, b.Finish)) return false;
            // Only the links to roads around here count, in whatever place they are.
            for (var n = 0; n < a.All.Length; n++)
                if (_others[i][n] >= 0 && !b.All.ToArray().Any(l => AreSame(a.Path, a.All[n], b.Path, l))) return false;
            for (var n = 0; n < b.All.Length; n++)
                if (other._others[i][n] >= 0 && !a.All.ToArray().Any(l => AreSame(b.Path, b.All[n], a.Path, l))) return false;
        }
        return true;
    }

    /// <summary>Adds boxes around the places where others meet the road to <paramref name="found" />.</summary>
    public void AddAreas(List<(Vector2 Min, Vector2 Max)> found)
    {
        if (Start.Edges is not null) Add(0f, Start.Taper);
        if (Finish.Edges is not null) Add(Path.Length - Finish.Taper, Path.Length);
        foreach (ref readonly var meet in Meets)
        {
            var reach = meet.Margin + Fade;
            Add(meet.From - reach, meet.To + reach);
        }
        foreach (var fill in _fills) found.Add((fill.Min, fill.Max));

        void Add(float from, float to)
        {
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            for (var along = from; along <= to + 1f; along += 1f)
            {
                var at = Path.At(Path.Wrap(along)).Position.Xz;
                (min, max) = (Vector2.ComponentMin(min, at), Vector2.ComponentMax(max, at));
            }
            var wider = new Vector2(Own.Widest);
            found.Add((min - wider, max + wider));
        }
    }

    private static bool AreSame(RoadPath path, RoadLinks.Link a, RoadPath otherPath, RoadLinks.Link b)
    {
        if (a.Other.SplineId != b.Other.SplineId || a.StopsLines != b.StopsLines || a.Radius != b.Radius) return false;
        return AreAlike(path, a.From, a.To, otherPath, b.From, b.To) && AreAlike(a.Other, a.OtherFrom, a.OtherTo, b.Other, b.OtherFrom, b.OtherTo);

        static bool AreAlike(RoadPath a, float from, float to, RoadPath b, float otherFrom, float otherTo)
        {
            if (!ReferenceEquals(a, b) && (a.HalfWidth != b.HalfWidth || !RoadProfile.ShareGround(a.Profile with { Stretches = [], Details = [], Bridges = [] }, b.Profile with { Stretches = [], Details = [], Bridges = [] }) ||
                                           a.Profile.Lanes != b.Profile.Lanes)) return false;
            const int steps = 8;
            const float around = Fade + 10f;
            for (var i = 0; i <= steps; i++)
            {
                var along = a.Wrap(float.Lerp(from - around, to + around, (float)i / steps));
                var otherAlong = b.Wrap(float.Lerp(otherFrom - around, otherTo + around, (float)i / steps));
                if ((a.At(along).Position - b.At(otherAlong).Position).LengthSquared > 0.02f * 0.02f) return false;
                foreach (var right in (ReadOnlySpan<bool>)[false, true])
                    if (MathF.Abs(a.Profile.SidewalkAt(right, along) - b.Profile.SidewalkAt(right, otherAlong)) > 0.01f ||
                        MathF.Abs(a.Profile.CurbAt(right, along) - b.Profile.CurbAt(right, otherAlong)) > 0.01f) return false;
            }
            return true;
        }
    }
}

/// <summary>What lies beyond the edge of a roadway: a curb with a sidewalk, or a shoulder.</summary>
/// <param name="Full">How high the curb is where it isn't lowered for a crosswalk.</param>
internal readonly record struct RoadSide(float Sidewalk, float Curb, float Full, float Shoulder)
{
    private const float SidewalkSlope = 0.01f;
    private const float RampWidth = 1.2f;

    public static RoadSide Of(RoadProfile profile, bool right, float along)
    {
        var sidewalk = profile.SidewalkAt(right, along);
        return new RoadSide(sidewalk, profile.CurbAt(right, along), MathF.Max(0f, profile.CurbHeight) * Math.Clamp(sidewalk / 0.5f, 0f, 1f), MathF.Max(0f, profile.Shoulder));
    }

    public static RoadSide operator *(in RoadSide a, float by) => new(a.Sidewalk * by, a.Curb * by, a.Full * by, a.Shoulder * by);
    public static RoadSide operator +(in RoadSide a, in RoadSide b) => new(a.Sidewalk + b.Sidewalk, a.Curb + b.Curb, a.Full + b.Full, a.Shoulder + b.Shoulder);

    public bool IsPaved => Sidewalk > 0.01f;

    /// <summary>How far it reaches from the roadway's edge.</summary>
    public float Cover => IsPaved ? MathF.Max(RoadProfile.CurbWidth + Sidewalk, Shoulder * Math.Clamp(1f - Sidewalk, 0f, 1f)) : Shoulder;

    /// <summary>How far from the curb a sidewalk that's lowered at a crosswalk is level with the rest again.</summary>
    public float Ramp => MathF.Max(0.01f, MathF.Min(RampWidth, Sidewalk * 0.6f));

    /// <summary>How far it lies above the roadway's edge, <paramref name="outside" /> metres from it.</summary>
    public float Rise(float outside)
    {
        if (outside <= 0f) return 0f;
        if (!IsPaved) return -(RoadProfile.Lift + 0.07f) * Math.Clamp(outside / MathF.Max(0.05f, Shoulder), 0f, 1f);
        var beyond = outside - RoadProfile.CurbWidth;
        if (beyond <= 0f) return Curb;
        return float.Lerp(Curb, Full, Math.Clamp(beyond / Ramp, 0f, 1f)) + SidewalkSlope * beyond;
    }

    /// <summary>
    ///     How high the ground lies against the road's grade: dug out under the road, and level with its edge from the last
    ///     bit under it on.
    /// </summary>
    public float Ground(float outside)
    {
        // Samples lie up to 1.42 m apart, so the ground has to be up that far inside to be up at the edge. A curb leaves less
        // room, as the ground has to be down again before the roadway.
        var edge = IsPaved ? Math.Clamp(Cover - 0.42f, 0.3f, SampleReach) : SampleReach;
        if (outside < Cover - edge) return -RoadProfile.BedDepth;
        if (!IsPaved) return 0f;
        return MathF.Max(0f, RoadProfile.Lift + MathF.Min(Rise(Cover), Rise(MathF.Min(outside, Cover))) - 0.03f);
    }

    public const float SampleReach = 1.42f;
}
