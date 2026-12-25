using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>
///     Lays roads beside their splines so that the lanes that go on from road to road run straight on, and those that are
///     only on one of them come and go at its side.
/// </summary>
public static class RoadAlignment
{
    // The widest angle at which a road goes on as another one.
    private const float WidestTurn = 0.6f;

    /// <summary>Where the middle of a roadway is when its lanes for driving lie evenly around the spline.</summary>
    public static float Usual(IReadOnlyList<RoadLane> lanes)
    {
        var offset = 0f;
        for (var i = 0; i < lanes.Count && lanes[i].Kind == RoadLaneKind.Emergency; i++) offset -= lanes[i].Width * 0.5f;
        for (var i = lanes.Count - 1; i > 0 && lanes[i].Kind == RoadLaneKind.Emergency; i--) offset += lanes[i].Width * 0.5f;
        return offset;
    }

    /// <summary>The roads that a road goes on as, at its start and at its end.</summary>
    public static (LevelSpline? AtStart, LevelSpline? AtFinish) Neighbours(IReadOnlyList<LevelSpline> splines, LevelSpline road)
    {
        var near = new List<LevelSpline>();
        foreach (var other in splines)
            if (IsOpen(other) && (Meets(other, true) || Meets(other, false))) near.Add(other);
        var ends = new Ends(near);
        return (ends.PartnerOf(road, true)?.Road, ends.PartnerOf(road, false)?.Road);

        bool Meets(LevelSpline other, bool atStart) =>
            (EndOf(other, atStart) - EndOf(road, true)).LengthSquared < 1f || (EndOf(other, atStart) - EndOf(road, false)).LengthSquared < 1f;
    }

    /// <summary>Where the middle of a road has to be for its lanes to run on from those of the roads that it goes on as.</summary>
    public static float OffsetFor(IReadOnlyList<LevelSpline> splines, LevelSpline road)
    {
        if (!IsOpen(road)) return road.Road?.Offset ?? 0f;
        var (before, after) = Neighbours(splines, road);
        // The longer one is more likely to be the way that the road usually is.
        if (before is not null && after is not null && LengthOf(after) > LengthOf(before)) (before, after) = (after, before);
        foreach (var other in (ReadOnlySpan<LevelSpline?>)[before, after])
            if (other is not null && Beside(road, other) is { } offset) return offset;
        return Usual(road.Road!.Lanes);
    }

    /// <summary>
    ///     Gives all roads the offset that their lanes need. Those with the fewest lanes stay on their splines, and those with
    ///     more follow from there.
    /// </summary>
    public static void LineUp(List<LevelSpline> splines)
    {
        var roads = new List<int>();
        for (var i = 0; i < splines.Count; i++)
            if (IsOpen(splines[i])) roads.Add(i);
        var places = new Dictionary<Guid, int>(roads.Count);
        foreach (var i in roads) places[splines[i].Id] = i;
        var ends = new Ends(roads.ConvertAll(i => splines[i]));
        var lengths = new Dictionary<Guid, float>(roads.Count);
        foreach (var i in roads) lengths[splines[i].Id] = LengthOf(splines[i]);
        roads.Sort((a, b) => Lanes(a) != Lanes(b) ? Lanes(a).CompareTo(Lanes(b))
            : lengths[splines[a].Id] != lengths[splines[b].Id] ? lengths[splines[b].Id].CompareTo(lengths[splines[a].Id]) : a.CompareTo(b));

        var settled = new HashSet<Guid>();
        var next = new PriorityQueue<(int Road, int From), (int Lanes, float Shorter)>();
        foreach (var root in roads)
        {
            Settle(root, Usual(splines[root].Road!.Lanes));
            while (next.TryDequeue(out var step, out _))
                Settle(step.Road, Beside(splines[step.Road], splines[step.From]) ?? Usual(splines[step.Road].Road!.Lanes));
        }

        int Lanes(int i) => splines[i].Road!.Lanes.Count(l => l.IsDriven);

        void Settle(int i, float offset)
        {
            if (!settled.Add(splines[i].Id)) return;
            if (splines[i].Road!.Offset != offset) splines[i] = splines[i] with { Road = splines[i].Road! with { Offset = offset } };
            foreach (var atStart in (ReadOnlySpan<bool>)[true, false])
                if (ends.PartnerOf(splines[i], atStart) is { } partner && !settled.Contains(partner.Road.Id) && places[partner.Road.Id] is var other && Lanes(other) >= Lanes(i))
                    next.Enqueue((other, i), (Lanes(other), -lengths[partner.Road.Id]));
        }
    }

    /// <summary>
    ///     Has ramps start and end on the lanes that they take, rather than in the middle of the road that those belong to, as
    ///     maps draw them.
    /// </summary>
    public static void AttachRamps(List<LevelSpline> splines)
    {
        const float cell = 32f;
        var paths = new RoadPath?[splines.Count];
        var cells = new Dictionary<(int, int), List<int>>();
        Parallel.For(0, paths.Length, i => paths[i] = splines[i].Road is { HasRails: false } ? RoadPath.Create(splines[i]) : null);
        for (var i = 0; i < paths.Length; i++)
        {
            if (paths[i] is not { } path) continue;
            for (var row = 0; row < path.Rows.Length; row += 8) Add(path.Rows[row].Centre);
            Add(path.Rows[^1].Centre);

            void Add(Vector2 at)
            {
                var key = ((int)MathF.Floor(at.X / cell), (int)MathF.Floor(at.Y / cell));
                if (!cells.TryGetValue(key, out var there)) cells[key] = there = [];
                if (there.Count == 0 || there[^1] != i) there.Add(i);
            }
        }
        var attached = new LevelSpline?[splines.Count];
        Parallel.For(0, paths.Length, i =>
        {
            if (paths[i] is not { Closed: false } path || !RoadLanes.IsOneWay(path.Profile.Lanes, out _)) return;
            var spline = splines[i];
            foreach (var atStart in (ReadOnlySpan<bool>)[true, false])
            {
                var at = path.EndAt(atStart).At;
                var (x, z) = ((int)MathF.Floor(at.X / cell), (int)MathF.Floor(at.Y / cell));
                var near = new SortedSet<int> { i };
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                    if (cells.TryGetValue((x + dx, z + dz), out var there)) near.UnionWith(there);
                var all = new List<RoadPath>(near.Count);
                foreach (var n in near) all.Add(paths[n]!);
                if (RoadEnd.Of(all, all.IndexOf(path), atStart).On is { } on && all.Find(p => p.SplineId == on.Road) is { } other) spline = Onto(spline, atStart, other, on.Lane);
            }
            if (!ReferenceEquals(spline, splines[i])) attached[i] = spline;
        });
        for (var i = 0; i < attached.Length; i++)
            if (attached[i] is { } spline) splines[i] = spline;
    }

    // The cosine of the widest angle at which a road's end runs along the road that it's on.
    private const float LeastAlong = 0.82f;

    /// <summary>The road with more lanes that an end of a road runs along, or null.</summary>
    public static Road? Along(RoadNetwork roads, LevelSpline spline, bool atStart) =>
        Under(roads, spline, atStart) is var (other, _, _) && Driven(other.Path.Profile.Lanes) is var there && Driven(spline.Road!.Lanes) is var own &&
        there.Last - there.First > own.Last - own.First ? other : null;

    /// <summary>
    ///     Puts an end of a road onto the lanes of another one that it runs along there, or onto that one's end when it goes on
    ///     as all of it. The road stays as it is where there's none.
    /// </summary>
    public static LevelSpline Attach(RoadNetwork roads, LevelSpline spline, bool atStart)
    {
        if (Under(roads, spline, atStart) is not var (under, place, sign) || RoadPath.Create(spline) is not { } path) return Release(spline, atStart);
        var other = under.Path;
        var (own, there) = (Driven(path.Profile.Lanes), Driven(other.Profile.Lanes));
        var (count, most) = (own.Last - own.First + 1, there.Last - there.First + 1);
        // Within reach of its end, when it ends the way that this one goes.
        var isAtEnd = place.Beyond > 0f || MathF.Min(place.Along, other.Length - place.Along) < 3f;
        var otherEnd = place.Along < other.Length * 0.5f;
        var outward = other.EndAt(otherEnd).Outward;
        isAtEnd &= !other.Closed && Vector2.Dot(OutwardOf(spline, atStart), outward) < 0f;
        if (count >= most)
        {
            if (!isAtEnd) return Release(spline, atStart);
            return Meet(spline, atStart, other.PointAtEnd(otherEnd), outward, null);
        }

        var lane = there.First;
        while (lane < there.Last && place.Side > other.LaneEdges[lane + 1]) lane++;
        lane = Math.Clamp(lane - (count - 1) / 2, there.First, there.Last - count + 1);
        var middle = (other.LaneEdges[lane] + other.LaneEdges[lane + count]) * 0.5f;
        var direction = place.Direction * sign;
        var by = (path.LaneEdges[own.First] + path.LaneEdges[own.Last + 1]) * 0.5f + path.Profile.Offset;
        var at = other.PointAt(isAtEnd ? otherEnd ? 0f : other.Length : place.Along, middle) - new Vector2(-direction.Y, direction.X) * by;
        return Meet(spline, atStart, at, atStart ? direction : -direction, new LanePlace(other.SplineId, lane));
    }

    /// <summary>
    ///     A road with an end put somewhere, which leaves in a given direction so that the road doesn't kink there, and the lanes
    ///     of another road that it takes, if any.
    /// </summary>
    /// <param name="inward">The way from the end into the road.</param>
    public static LevelSpline Meet(LevelSpline spline, bool atStart, Vector2 to, Vector2 inward, LanePlace? on)
    {
        var points = spline.Points.ToArray();
        var index = atStart ? 0 : points.Length - 1;
        var length = (points[atStart ? 1 : ^2].Position.Xz - to).Length / 3f;
        var tangent = new Vector3(inward.X * length, 0f, inward.Y * length);
        points[index] = new LevelSplinePoint(new Vector3(to.X, points[index].Position.Y, to.Y), atStart ? default : tangent, atStart ? tangent : default);
        return On(spline with { Points = points }, atStart, on);
    }

    /// <summary>The road with an end that takes some lanes of another one, the first of them given, or those that the roads choose.</summary>
    public static LevelSpline Take(Road other, LevelSpline spline, bool atStart, int? lane) => lane is { } first
        ? On(Onto(spline, atStart, other.Path, first), atStart, new LanePlace(other.Path.SplineId, first))
        : On(spline, atStart, null);

    /// <summary>The first and the last of the lanes that are driven on, or all when none are.</summary>
    public static (int First, int Last) Driven(IReadOnlyList<RoadLane> lanes)
    {
        var (first, last) = (0, lanes.Count - 1);
        while (first < last && !lanes[first].IsDriven) first++;
        while (last > first && !lanes[last].IsDriven) last--;
        return (first, last);
    }

    private static LevelSpline On(LevelSpline spline, bool atStart, LanePlace? lane) =>
        (atStart ? spline.Road!.StartOn : spline.Road!.FinishOn) == lane ? spline
            : spline with { Road = atStart ? spline.Road with { StartOn = lane } : spline.Road with { FinishOn = lane } };

    /// <summary>The road with an end that's no longer on another road's lanes, nor turned to run along them.</summary>
    public static LevelSpline Release(LevelSpline spline, bool atStart)
    {
        if (spline.Road is not { } road || (atStart ? road.StartOn : road.FinishOn) is null) return spline;
        var points = spline.Points.ToArray();
        var index = atStart ? 0 : points.Length - 1;
        points[index] = new LevelSplinePoint(points[index].Position);
        return On(spline with { Points = points }, atStart, null);
    }

    // The way out of an end, going by the point before it: the end itself may be on its way elsewhere.
    private static Vector2 OutwardOf(LevelSpline spline, bool atStart)
    {
        var way = spline.Points[atStart ? 0 : ^1].Position.Xz - spline.Points[atStart ? 1 : ^2].Position.Xz;
        return way.LengthSquared > 1e-6f ? way.Normalized() : Vector2.UnitX;
    }

    // The road that an end lies on and runs along, where on it that is, and whether both run the same way (1) or not (-1).
    private static (Road Road, RoadPath.Place Place, float Sign)? Under(RoadNetwork roads, LevelSpline spline, bool atStart)
    {
        if (!IsOpen(spline)) return null;
        var (at, way) = (EndOf(spline, atStart), OutwardOf(spline, atStart) * (atStart ? -1f : 1f));
        var near = new HashSet<Road>();
        roads.Near(at, 30f, near);
        (Road, RoadPath.Place, float)? best = null;
        var least = float.MaxValue;
        foreach (var road in near)
        {
            var path = road.Path;
            if (path.SplineId == spline.Id || path.Profile.HasRails || path.NearestRow(at, path.HalfWidth + 4f, out _) is not (>= 0 and var row)) continue;
            var place = path.Locate(at, row - 2, row + 2);
            var along = Vector2.Dot(way, place.Direction);
            var beside = MathF.Max(0f, MathF.Abs(place.Side) - path.HalfWidth);
            if (MathF.Abs(along) < LeastAlong || beside > 1.5f || place.Beyond > 3f) continue;
            // Of several, such as before and after a joint, the widest.
            var cost = beside + place.Beyond * 0.1f - path.Profile.Lanes.Count;
            if (cost < least) (best, least) = ((road, place, MathF.Sign(along)), cost);
        }
        return best;
    }

    /// <summary>A road whose end lies on a lane of another one, with the way there eased in.</summary>
    /// <param name="lane">The first of the lanes that it takes, as counted on the other road.</param>
    public static LevelSpline Onto(LevelSpline spline, bool atStart, RoadPath other, int lane)
    {
        if (RoadPath.Create(spline) is not { } path || spline.Closed || lane < 0 || lane >= other.Profile.Lanes.Count) return spline;
        var (at, outward) = path.EndAt(atStart);
        if (other.NearestRow(at, other.HalfWidth + path.HalfWidth + 4f, out _) is not (>= 0 and var row)) return spline;
        var place = other.Locate(at, row - 2, row + 2);
        // The lanes that are driven on, on both.
        var lanes = path.Profile.Lanes;
        var (first, last) = Driven(lanes);
        var there = (other.LaneEdges[lane] + other.LaneEdges[Math.Min(lane + last - first + 1, other.LaneEdges.Length - 1)]) * 0.5f;
        var own = (path.LaneEdges[first] + path.LaneEdges[last + 1]) * 0.5f;
        var along = atStart ? -outward : outward;
        var right = new Vector2(-along.Y, along.X);
        var by = Vector2.Dot(other.PointAt(place.Along, there) - at, right) - own;
        if (MathF.Abs(by) < 0.05f) return spline;

        // Further along less and less, so that it doesn't bend.
        var reach = Math.Clamp(MathF.Abs(by) * 12f, 10f, 80f);
        var points = spline.Points.ToArray();
        for (var i = 0; i < points.Length; i++)
        {
            var away = atStart ? path.PointDistances[i] : path.Length - path.PointDistances[i];
            // The other end stays where it is.
            var share = 1f - RoadProfile.Smooth(away / MathF.Min(reach, path.Length));
            if (share <= 0f) continue;
            var direction = path.At(path.PointDistances[i]).Along;
            points[i] = points[i] with { Position = points[i].Position + new Vector3(-direction.Y, 0f, direction.X) * (by * share) };
        }
        return spline with { Points = points };
    }

    // Where the middle of a road has to be for its lanes to run on from those of another one, or null when none do.
    private static float? Beside(LevelSpline road, LevelSpline other)
    {
        var (own, lanes) = (road.Road!, other.Road!.Lanes);
        // Seen along the road.
        var along = Shares(road, true, other, false) || Shares(road, false, other, true);
        var there = along ? [.. lanes] : RoadLanes.Turned(lanes);
        var (ownMiddles, middles) = (Middles(own.Lanes, road.Width), Middles(there, other.Width));
        var match = LaneMatch.Of([.. own.Lanes], there);
        var (sum, count) = (0f, 0);
        for (var i = 0; i < match.Length; i++)
        {
            if (match[i] < 0 || !own.Lanes[i].IsDriven || own.Lanes[i].Direction != there[match[i]].Direction) continue;
            sum += middles[match[i]] - ownMiddles[i];
            count++;
        }
        if (count == 0) return null;
        var offset = (along ? other.Road.Offset : -other.Road.Offset) + sum / count;
        // The spline stays under its roadway, where others that end on it look for it.
        var most = MathF.Max(0f, road.Width * 0.5f - 1f);
        return MathF.Abs(offset) < 0.005f ? 0f : Math.Clamp(offset, -most, most);
    }

    private static float[] Middles(IReadOnlyList<RoadLane> lanes, float width)
    {
        var scale = width / MathF.Max(0.01f, RoadLanes.WidthOf(lanes));
        var middles = new float[lanes.Count];
        var left = -width * 0.5f;
        for (var i = 0; i < middles.Length; i++)
        {
            middles[i] = left + lanes[i].Width * scale * 0.5f;
            left += lanes[i].Width * scale;
        }
        return middles;
    }

    private static bool IsOpen(LevelSpline spline) => spline is { Closed: false, Points.Count: >= 2, Road.HasRails: false };

    private static Vector2 EndOf(LevelSpline spline, bool atStart) => spline.Points[atStart ? 0 : ^1].Position.Xz;

    private static bool Shares(LevelSpline a, bool atStart, LevelSpline b, bool otherAtStart) => (EndOf(a, atStart) - EndOf(b, otherAtStart)).LengthSquared < 1f;

    private static float LengthOf(LevelSpline spline)
    {
        var length = 0f;
        for (var i = 1; i < spline.Points.Count; i++) length += (spline.Points[i].Position.Xz - spline.Points[i - 1].Position.Xz).Length;
        return length;
    }

    // Which roads end where.
    private sealed class Ends
    {
        private readonly Dictionary<(int X, int Z), List<(LevelSpline Road, bool AtStart)>> _cells = [];

        public Ends(List<LevelSpline> roads)
        {
            foreach (var road in roads)
            foreach (var atStart in (ReadOnlySpan<bool>)[true, false])
            {
                var cell = CellOf(EndOf(road, atStart));
                if (!_cells.TryGetValue(cell, out var there)) _cells[cell] = there = [];
                there.Add((road, atStart));
            }
        }

        private static (int X, int Z) CellOf(Vector2 at) => ((int)MathF.Floor(at.X / 4f), (int)MathF.Floor(at.Y / 4f));

        /// <summary>The road that one goes on as at an end, if that one goes on as this one as well.</summary>
        public (LevelSpline Road, bool AtStart)? PartnerOf(LevelSpline road, bool atStart) =>
            Best(road, atStart) is { } other && Best(other.Road, other.AtStart) is { } back && back.Road.Id == road.Id && back.AtStart == atStart ? other : null;

        // Of two that go on almost the same way, the one with more lanes.
        private (LevelSpline Road, bool AtStart)? Best(LevelSpline road, bool atStart)
        {
            var at = EndOf(road, atStart);
            var outward = OutOf(road, atStart);
            var isOneWay = RoadLanes.IsOneWay(road.Road!.Lanes, out var forward);
            (LevelSpline, bool)? best = null;
            var least = float.MaxValue;
            var (x, z) = CellOf(at);
            for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
            {
                if (!_cells.TryGetValue((x + dx, z + dz), out var there)) continue;
                foreach (var (other, otherAtStart) in there)
                {
                    if (other.Id == road.Id || !Shares(road, atStart, other, otherAtStart)) continue;
                    if (RoadLanes.IsOneWay(other.Road!.Lanes, out var otherForward) != isOneWay || isOneWay && forward == atStart == (otherForward == otherAtStart)) continue;
                    var turn = MathF.Acos(Math.Clamp(Vector2.Dot(outward, -OutOf(other, otherAtStart)), -1f, 1f));
                    if (turn > WidestTurn) continue;
                    var cost = turn - 0.15f * other.Road.Lanes.Count(l => l.IsDriven);
                    if (cost < least) (best, least) = ((other, otherAtStart), cost);
                }
            }
            return best;
        }

        private static Vector2 OutOf(LevelSpline spline, bool atStart)
        {
            var tangent = atStart ? -LevelSplineMath.EvaluateTangent(spline, 0, 0f) : LevelSplineMath.EvaluateTangent(spline, spline.Points.Count - 2, 1f);
            return tangent.Xz.LengthSquared > 1e-8f ? tangent.Xz.Normalized() : Vector2.UnitX;
        }
    }
}
