using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>What becomes of a road's end.</summary>
/// <param name="Joined">Whether it lies on another road.</param>
/// <param name="Goes">Whether another road goes on from it.</param>
/// <param name="Extension">How much longer the roadway is there, to fill the corner between the two.</param>
/// <param name="Edges">
///     Where the edges of its lanes are at the end, when they're led over to those of the road that it lies on, or null.
/// </param>
/// <param name="Taper">How long that takes, in metres.</param>
/// <param name="On">The first of the other road's lanes that it takes, when it only takes some of them.</param>
internal readonly record struct RoadEnd(bool Joined, bool Goes, float Extension, float[]? Edges = null, float Taper = 0f, LanePlace? On = null)
{
    /// <summary>How far past the end there may be something to build, with a sidewalk around the corner.</summary>
    public float Reach(float beside) => Goes ? Extension + beside : Extension;

    public static bool AreSame(in RoadEnd a, in RoadEnd b) =>
        a.Joined == b.Joined && a.Goes == b.Goes && MathF.Abs(a.Extension - b.Extension) < 0.01f && MathF.Abs(a.Taper - b.Taper) < 0.01f &&
        (ReferenceEquals(a.Edges, b.Edges) || a.Edges is { } x && b.Edges is { } y && x.AsSpan().SequenceEqual(y));

    /// <summary>What the end of a road lies on, with its lanes led to those that were chosen for them, if any.</summary>
    public static RoadEnd Of(List<RoadPath> all, int index, bool atStart)
    {
        var path = all[index];
        var found = Find(all, index, atStart);
        if (ChosenAt(path, atStart) is not { } on || all.Find(r => r.SplineId == on.Road) is not { } other || other == path) return found;
        var (at, outward) = path.EndAt(atStart);
        if (other.NearestRow(at, other.HalfWidth + path.HalfWidth + 1f, out _) is not (>= 0 and var row)) return found;
        var place = other.Locate(at, row - 2, row + 2);
        var along = Vector2.Dot(outward, place.Direction);
        if (MathF.Abs(along) < LeastAlong) return found;
        var section = LanesOf(other, along < 0f);
        var own = RoadAlignment.Driven(path.Profile.Lanes);
        var count = Math.Min(own.Last - own.First + 1, section.Lanes.Length);
        var first = Math.Clamp(along < 0f ? section.Lanes.Length - on.Lane - count : on.Lane, 0, section.Lanes.Length - count);
        (first, count) = WithEmergency(section.Lanes, first, count);
        return Led(path, (found.Joined ? found : new RoadEnd(true, false, 0f)) with { Edges = null, Taper = 0f, On = on }, atStart, section, first, count, Middle(place, at, along), 1f, isOut: true);
    }

    // Some lanes together with the one for emergencies beside them.
    private static (int First, int Count) WithEmergency(RoadLane[] lanes, int first, int count)
    {
        while (first > 0 && lanes[first - 1].Kind == RoadLaneKind.Emergency) (first, count) = (first - 1, count + 1);
        while (first + count < lanes.Length && lanes[first + count].Kind == RoadLaneKind.Emergency) count++;
        return (first, count);
    }

    // The first lane that's driven on among some of a road's, which are seen the other way if they're turned.
    private static LanePlace? FirstOf(RoadPath road, in Section section, int first, int count, bool isTurned)
    {
        var (from, to) = (Array.FindIndex(section.Lanes, first, count, l => l.IsDriven), Array.FindLastIndex(section.Lanes, first + count - 1, count, l => l.IsDriven));
        return from < 0 ? null : new LanePlace(road.SplineId, isTurned ? section.Lanes.Length - 1 - to : from);
    }

    // The cosine of the widest angle at which lanes go over into those of the road that they run into.
    private const float LeastAlong = 0.82f;

    private static LanePlace? ChosenAt(RoadPath path, bool atStart) => atStart ? path.Profile.StartOn : path.Profile.FinishOn;

    // The middle of another road beside a place, and the way back along it as seen on the way out of an end there.
    private static (Vector2 At, Vector2 Back) Middle(in RoadPath.Place place, Vector2 at, float along) =>
        (at + new Vector2(-place.Direction.Y, place.Direction.X) * -place.Side, along < 0f ? place.Direction : -place.Direction);

    // The end that runs on straightest from it is taken for its continuation.
    private static RoadEnd Find(List<RoadPath> all, int index, bool atStart)
    {
        var path = all[index];
        var rails = path.Profile.HasRails;
        if (!rails)
        {
            if (Fork(all, index, atStart) is { } own) return new RoadEnd(true, true, path.HalfWidth * Corner(MathF.Max(own.Left.Turn, own.Right.Turn)));
            for (var i = 0; i < all.Count; i++)
            {
                if (i == index || all[i].Closed || all[i].Profile.HasRails) continue;
                foreach (var start in (ReadOnlySpan<bool>)[true, false])
                    if (IsNear(all[i], start, path, atStart) && Fork(all, i, start) is { } fork)
                        foreach (var branch in (ReadOnlySpan<Branch>)[fork.Left, fork.Right])
                            if (branch.Index == index && branch.AtStart == atStart && LanesOf(all[i], start) is var section)
                                return Led(path, new RoadEnd(true, true, path.HalfWidth * Corner(branch.Turn), On: FirstOf(all[i], section, branch.First, branch.Count, start)),
                                    atStart, section, branch.First, branch.Count, all[i].EndAt(start), 1f);
            }
        }

        var (at, outward) = path.EndAt(atStart);
        if (Partner(index, atStart) is { } partner && Partner(partner.Index, partner.AtStart) is { } back && back.Index == index && back.AtStart == atStart)
        {
            var other = all[partner.Index];
            var end = new RoadEnd(true, true, (path.HalfWidth + other.HalfWidth) * 0.5f * Corner(partner.Turn));
            // The other one comes to the lanes that were chosen on this one.
            if (ChosenAt(other, partner.AtStart)?.Road == path.SplineId) return end;
            var lanes = LanesOf(other, partner.AtStart);
            var share = ShareOf([.. path.Profile.Lanes], atStart ? lanes.Lanes : RoadLanes.Turned(lanes.Lanes));
            return Led(path, end, atStart, lanes, 0, lanes.Lanes.Length, other.EndAt(partner.AtStart), share);
        }
        for (var i = 0; i < all.Count; i++)
        {
            if (i == index || all[i].Profile.HasRails != rails || all[i].NearestRow(at, all[i].HalfWidth + 0.75f, out _) is not (>= 0 and var row) ||
                RoadLinks.AreApart(path, atStart ? 0 : path.Rows.Length - 1, all[i], row)) continue;
            var place = all[i].Locate(at, row - 2, row + 2);
            if (IsApart(outward, all[i], place)) continue;
            var end = new RoadEnd(true, false, MathF.Max(0f, MathF.Abs(place.Side) - all[i].HalfWidth + 0.3f));
            return rails ? end : Merged(path, end, atStart, all[i], place);
        }
        return default;

        (int Index, bool AtStart, float Turn)? Partner(int of, bool ofStart)
        {
            var (from, direction) = (all[of].PointAtEnd(ofStart), all[of].EndAt(ofStart).Outward);
            (int, bool, float)? best = null;
            var least = MathHelper.DegreesToRadians(100f);
            for (var i = 0; i < all.Count; i++)
            {
                if (i == of || all[i].Closed || all[i].Profile.HasRails != rails) continue;
                foreach (var start in (ReadOnlySpan<bool>)[true, false])
                {
                    var (there, back) = (all[i].PointAtEnd(start), all[i].EndAt(start).Outward);
                    if ((there - from).LengthSquared > 1f) continue;
                    var turn = TurnBetween(direction, -back);
                    if (turn < least - 1e-3f) (best, least) = ((i, start, turn), turn);
                }
            }
            return best;
        }
    }

    /// <summary>Whether an end only faces the end of another road, with a gap between the two.</summary>
    /// <param name="outward">The way out of the end.</param>
    /// <param name="at">Where the end is, as seen from the other road.</param>
    public static bool IsApart(Vector2 outward, RoadPath other, in RoadPath.Place at) =>
        at.Beyond > 1.5f && Vector2.Dot(outward, other.EndAt(at.Along < other.Length * 0.5f).Outward) < -0.8f;

    // How far a road's lanes give way to those of the one that it goes on as. Where one only has lanes added, they grow out of
    // its side, and the other stays as it is. Otherwise both give way by half, so that they're the same where they touch.
    private static float ShareOf(RoadLane[] own, RoadLane[] other)
    {
        var shared = 0;
        foreach (var to in LaneMatch.Of(own, other))
            if (to >= 0) shared++;
        return shared == own.Length && shared < other.Length ? 0f : shared == other.Length && shared < own.Length ? 1f : 0.5f;
    }

    private static float TurnBetween(Vector2 a, Vector2 b) => MathF.Acos(Math.Clamp(Vector2.Dot(a, b), -1f, 1f));

    private static float Corner(float turn) => MathF.Min(1.2f, MathF.Tan(turn * 0.5f));

    // One of the two roads that another one parts into, with the lanes of that one that it goes on from.
    private readonly record struct Branch(int Index, bool AtStart, float Turn, int First, int Count);

    // The lanes of a road as seen on the way out of one of its ends, and where their edges are.
    private readonly record struct Section(RoadLane[] Lanes, float[] Edges);

    private static Section LanesOf(RoadPath path, bool atStart)
    {
        var lanes = path.Profile.Lanes;
        if (!atStart) return new Section([.. lanes], path.LaneEdges);
        var edges = new float[path.LaneEdges.Length];
        for (var i = 0; i < edges.Length; i++) edges[i] = -path.LaneEdges[^(i + 1)];
        return new Section(RoadLanes.Turned(lanes), edges);
    }

    /// <summary>How far ends that lie side by side may be from one line across them: roads led there by hand don't end on it exactly.</summary>
    public const float Abreast = 2.5f;

    private static bool IsNear(RoadPath path, bool atStart, RoadPath other, bool otherAtStart)
    {
        var (at, outward) = path.EndAt(atStart);
        var away = other.EndAt(otherAtStart).At - at;
        return MathF.Abs(Vector2.Dot(away, outward)) < Abreast && MathF.Abs(Vector2.PerpDot(away, outward)) < path.HalfWidth + 1f;
    }

    // A two-way road that parts into its two directions, or a one-way road whose lanes part. Left and right are as seen on the
    // way out of its end.
    private static (Branch Left, Branch Right)? Fork(List<RoadPath> all, int index, bool atStart)
    {
        var path = all[index];
        if (path.Closed || path.Profile.HasRails) return null;
        var (at, outward) = path.EndAt(atStart);
        var section = LanesOf(path, atStart);
        var isOneWay = RoadLanes.IsOneWay(section.Lanes, out var leaves);
        if (!isOneWay && !Array.Exists(section.Lanes, l => l.IsDriven && l.Direction != RoadLaneDirection.Both)) return null;
        Branch? leaving = null, arriving = null;
        for (var i = 0; i < all.Count; i++)
        {
            var other = all[i];
            if (i == index || other.Closed || other.Profile.HasRails || !RoadLanes.IsOneWay(other.Profile.Lanes, out var forward)) continue;
            foreach (var start in (ReadOnlySpan<bool>)[true, false])
            {
                if (!IsNear(path, atStart, other, start) || TurnBetween(outward, -other.EndAt(start).Outward) is not (< 1.05f and var turn)) continue;
                var branch = new Branch(i, start, turn, 0, 0);
                if (isOneWay)
                {
                    // Both have to run on with it, or into it.
                    if (forward == start != leaves) continue;
                    if (leaving is null || turn < leaving.Value.Turn) (leaving, arriving) = (branch, leaving);
                    else if (arriving is null || turn < arriving.Value.Turn) arriving = branch;
                }
                else if (forward == start)
                {
                    if (leaving is null || turn < leaving.Value.Turn) leaving = branch;
                }
                else if (arriving is null || turn < arriving.Value.Turn) arriving = branch;
            }
        }
        if (leaving is not { } a || arriving is not { } b) return null;

        if (isOneWay)
        {
            // What isn't driven on goes with the lanes beside it.
            var driven = section.Lanes.Count(l => l.IsDriven);
            var (first, second) = (all[a.Index].Profile.Lanes.Count(l => l.IsDriven), all[b.Index].Profile.Lanes.Count(l => l.IsDriven));
            if (first + second > driven) return null;
            // They may start out side by side.
            var firstIsLeft = Vector2.PerpDot(outward, Onwards(all[b.Index], b.AtStart) - Onwards(all[a.Index], a.AtStart)) > 0f;
            var (left, right) = firstIsLeft ? (a, b) : (b, a);
            var (cut, ofRight) = (section.Lanes.Length, firstIsLeft ? second : first);
            while (ofRight > 0)
                if (section.Lanes[--cut].IsDriven) ofRight--;
            return (left with { First = 0, Count = cut }, right with { First = cut, Count = section.Lanes.Length - cut });
        }

        var (out0, in0) = (Array.FindIndex(section.Lanes, l => l.IsDriven && l.Direction == RoadLaneDirection.Forward),
            Array.FindIndex(section.Lanes, l => l.IsDriven && l.Direction == RoadLaneDirection.Backward));
        if (out0 < 0 || in0 < 0) return null;
        var split = Math.Max(out0, in0);
        var (l0, r0) = out0 < in0 ? (a, b) : (b, a);
        return (l0 with { First = 0, Count = split }, r0 with { First = split, Count = section.Lanes.Length - split });
    }

    // Where a road is some way from its end.
    private static Vector2 Onwards(RoadPath path, bool fromStart) =>
        path.At(fromStart ? MathF.Min(40f, path.Length) : MathF.Max(0f, path.Length - 40f)).Position.Xz;

    // The end of a one-way road that runs off another road, or into it, at a small angle takes the lanes on that side of it.
    private static RoadEnd Merged(RoadPath path, RoadEnd end, bool atStart, RoadPath other, in RoadPath.Place at)
    {
        if (!RoadLanes.IsOneWay(path.Profile.Lanes, out var forward)) return end;
        var (_, outward) = path.EndAt(atStart);
        var along = Vector2.Dot(outward, at.Direction);
        if (MathF.Abs(along) < LeastAlong) return end;
        // As seen when driving away from the end, or up to it.
        var leaves = forward == atStart;
        var flow = leaves ? -outward : outward;
        var withOther = Vector2.Dot(flow, at.Direction) > 0f;
        var lanes = other.Profile.Lanes;
        var isRight = Vector2.PerpDot(at.Direction, Onwards(path, atStart) - path.EndAt(atStart).At) > 0f;
        // From the outer lane on that side inwards.
        var (first, last) = (-1, -1);
        var wanted = path.Profile.Lanes.Count;
        for (var n = 0; n < lanes.Count && wanted > 0; n++)
        {
            var i = isRight ? lanes.Count - 1 - n : n;
            if (lanes[i].Kind is RoadLaneKind.Car or RoadLaneKind.Bus && lanes[i].Runs(withOther))
            {
                (first, last) = first < 0 ? (i, i) : (Math.Min(first, i), Math.Max(last, i));
                wanted--;
            }
            else if (first >= 0) break;
        }
        if (first < 0) return end;
        // On the way out of the end, the other road may run either way.
        var section = LanesOf(other, along < 0f);
        if (along < 0f) (first, last) = (lanes.Count - 1 - last, lanes.Count - 1 - first);
        end = end with { On = FirstOf(other, section, first, last - first + 1, along < 0f) };
        (first, var count) = WithEmergency(section.Lanes, first, last - first + 1);
        return Led(path, end, atStart, section, first, count, Middle(at, path.EndAt(atStart).At, along), 1f, isOut: true);
    }

    // The end with its lanes led to some of another road's, which is seen on the way out of its own end or, if isOut, out of path's.
    private static RoadEnd Led(RoadPath path, RoadEnd end, bool atStart, in Section to, int first, int count, (Vector2 At, Vector2 Outward) other, float share, bool isOut = false)
    {
        if (path.Profile.HasRails) return end;
        // Everything as seen along the path.
        var lanes = to.Lanes.AsSpan(first, count).ToArray();
        var edges = to.Edges.AsSpan(first, count + 1).ToArray();
        // Out of the other's end is into path at its start, and out of path's own end is along it at its finish.
        if (isOut == atStart)
        {
            lanes = RoadLanes.Turned(lanes);
            Array.Reverse(edges);
            for (var i = 0; i < edges.Length; i++) edges[i] = -edges[i];
        }
        var (at, outward) = path.EndAt(atStart);
        var along = atStart ? -outward : outward;
        var offset = Vector2.Dot(other.At - at, new Vector2(-along.Y, along.X));
        var led = LaneMatch.EdgesFor([.. path.Profile.Lanes], lanes, edges);
        var most = 0f;
        for (var i = 0; i < led.Length; i++)
        {
            led[i] = float.Lerp(path.LaneEdges[i], led[i] + offset, share);
            most = MathF.Max(most, MathF.Abs(led[i] - path.LaneEdges[i]));
        }
        // Wide lanes are for driving fast.
        var length = most * (path.Profile.Lanes.Any(l => l is { Kind: RoadLaneKind.Car, Width: > 3.6f }) ? 12f : 6f);
        return most < 0.02f ? end : end with { Edges = led, Taper = MathF.Max(0.5f, MathF.Min(path.Length * 0.5f, Math.Clamp(length, 6f, 45f))) };
    }
}

/// <summary>Finds out which lanes of one road go on as which of another's.</summary>
internal static class LaneMatch
{
    /// <summary>The lane of <paramref name="other" /> that each one of <paramref name="own" /> goes on as, or -1. Both are seen the same way.</summary>
    public static int[] Of(RoadLane[] own, RoadLane[] other)
    {
        var (n, m) = (own.Length, other.Length);
        var cost = new float[n + 1, m + 1];
        for (var i = n; i >= 0; i--)
        for (var j = m; j >= 0; j--)
        {
            if (i == n && j == m) continue;
            var best = float.MaxValue;
            if (i < n) best = MathF.Min(best, cost[i + 1, j] + Alone(own, i));
            if (j < m) best = MathF.Min(best, cost[i, j + 1] + Alone(other, j));
            if (i < n && j < m) best = MathF.Min(best, cost[i + 1, j + 1] + Between(own[i], other[j]));
            cost[i, j] = best;
        }
        var match = new int[n];
        Array.Fill(match, -1);
        for (var (i, j) = (0, 0); i < n && j < m;)
            if (cost[i, j] >= cost[i + 1, j + 1] + Between(own[i], other[j]) - 1e-4f)
            {
                match[i] = j;
                (i, j) = (i + 1, j + 1);
            }
            else if (cost[i, j] >= cost[i + 1, j] + Alone(own, i) - 1e-4f) i++;
            else j++;
        return match;
    }

    private static float Between(in RoadLane a, in RoadLane b)
    {
        if (!a.IsDriven || !b.IsDriven) return a.Kind == b.Kind ? 0f : 1000f;
        if (a.Direction != b.Direction) return a.Direction == RoadLaneDirection.Both || b.Direction == RoadLaneDirection.Both ? 0.5f : 1000f;
        return a.Kind == b.Kind ? 0f : 0.7f;
    }

    // What it costs to have a lane begin or end. A lane for turning does first, and then the outermost.
    private static float Alone(RoadLane[] lanes, int index)
    {
        ref readonly var lane = ref lanes[index];
        if (lane.Kind is RoadLaneKind.Median or RoadLaneKind.Parking or RoadLaneKind.Bike or RoadLaneKind.Emergency) return 0.4f;
        if (lane.Turns is RoadTurns.Left or RoadTurns.Right) return 0.8f;
        var outwards = lane.Direction == RoadLaneDirection.Backward ? lanes.Length - 1 - index : index;
        return 1f - 0.01f * outwards;
    }

    /// <summary>Where the edges of the lanes have to be to go on as others with those <paramref name="edges" />.</summary>
    public static float[] EdgesFor(RoadLane[] own, RoadLane[] other, float[] edges)
    {
        var match = Of(own, other);
        var to = new float[own.Length + 1];
        (to[0], to[^1]) = (edges[0], edges[^1]);
        for (var i = 1; i < own.Length; i++)
        {
            if (match[i - 1] >= 0)
            {
                var next = match[i - 1] + 1;
                // Lanes that begin between the two directions belong to the one that they run in.
                if (own[i - 1].Direction != own[i].Direction)
                    while (next < other.Length && next != match[i] && other[next].IsDriven && other[next].Direction == own[i - 1].Direction) next++;
                to[i] = edges[next];
            }
            else to[i] = match[i] >= 0 ? edges[match[i]] : to[i - 1];
        }
        return to;
    }
}
