using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor.Terrain;

/// <summary>Changes the lanes of paved roads and the ways through their junctions, and draws both.</summary>
public static class LaneTool
{
    private static readonly Vector4 LaneColor = new(1f, 0.36f, 0.54f, 1f);
    private static readonly Vector4 LeftColor = new(0.40f, 0.68f, 1f, 1f);
    private static readonly Vector4 ThroughColor = new(0.40f, 0.92f, 0.65f, 1f);
    private static readonly Vector4 RightColor = new(1f, 0.72f, 0.30f, 1f);
    private static readonly Vector4 BackColor = new(0.86f, 0.55f, 1f, 1f);

    /// <summary>Lanes that roads often have, by name.</summary>
    public static IReadOnlyList<(string Name, RoadLane[] Lanes)> Layouts { get; } =
    [
        ("1 lane, both ways", RoadLanes.Even(1)),
        ("1 + 1", RoadLanes.Even(2)),
        ("2 + 2", RoadLanes.Even(4)),
        ("3 + 3", RoadLanes.Even(6)),
        ("One-way, 1 lane", RoadLanes.Even(1, oneWay: true)),
        ("One-way, 2 lanes", RoadLanes.Even(2, oneWay: true)),
        ("One-way, 3 lanes", RoadLanes.Even(3, oneWay: true)),
        ("Motorway, 2 lanes", [.. RoadLanes.Even(2, oneWay: true, 3.75f), Ahead(RoadLaneKind.Emergency)]),
        ("Motorway, 3 lanes", [.. RoadLanes.Even(3, oneWay: true, 3.75f), Ahead(RoadLaneKind.Emergency)]),
        ("1 + 1 and a turn lane", [Back(RoadLaneKind.Car), new RoadLane(RoadLaneKind.Car, RoadLaneDirection.Both), Ahead(RoadLaneKind.Car)]),
        ("1 + 1 with parking", [Back(RoadLaneKind.Parking), .. RoadLanes.Even(2), Ahead(RoadLaneKind.Parking)]),
        ("1 + 1 with bike lanes", [Back(RoadLaneKind.Bike), .. RoadLanes.Even(2), Ahead(RoadLaneKind.Bike)]),
        ("2 + 2 with a median", [Back(RoadLaneKind.Car), Back(RoadLaneKind.Car), Ahead(RoadLaneKind.Median),
            Ahead(RoadLaneKind.Car), Ahead(RoadLaneKind.Car)]),
        ("2 + 2 with bus lanes", [Back(RoadLaneKind.Bus), .. RoadLanes.Even(4), Ahead(RoadLaneKind.Bus)])
    ];

    private static RoadLane Back(RoadLaneKind kind) => new(kind, RoadLaneDirection.Backward, RoadLane.WidthOf(kind));
    private static RoadLane Ahead(RoadLaneKind kind) => new(kind, RoadLaneDirection.Forward, RoadLane.WidthOf(kind));

    /// <summary>A road's lanes with the widths they have on it, which is as wide as its spline.</summary>
    public static RoadLane[] Fitted(LevelSpline spline)
    {
        if (spline.Road is not { } road) return [];
        var lanes = new RoadLane[road.Lanes.Count];
        var scale = MathF.Max(1f, spline.Width) / MathF.Max(0.01f, RoadLanes.WidthOf(road.Lanes));
        // Widths that already add up aren't touched by rounding.
        if (MathF.Abs(scale - 1f) < 1e-4f) scale = 1f;
        for (var i = 0; i < lanes.Length; i++) lanes[i] = road.Lanes[i] with { Width = road.Lanes[i].Width * scale };
        return lanes;
    }

    /// <summary>The road with other lanes, as wide as they are together.</summary>
    /// <param name="changed">
    ///     The lane that came, went or changed its width. Those between it and the far side of the road stay in place. The
    ///     middle of the road does without it.
    /// </param>
    public static LevelSpline WithLanes(LevelSpline spline, RoadLane[] lanes, int? changed = null)
    {
        if (spline.Road is not { } road || lanes.Length is 0 or > RoadLanes.Most) return spline;
        for (var i = 0; i < lanes.Length; i++)
            lanes[i] = lanes[i] with { Width = Math.Clamp(lanes[i].Width, RoadLane.MinWidth, RoadLane.MaxWidth) };
        if (lanes.AsSpan().SequenceEqual(Fitted(spline))) return spline;
        var after = spline with { Width = RoadLanes.WidthOf(lanes), Road = road with { Lanes = lanes } };
        var last = Math.Max(lanes.Length, road.Lanes.Count) - 1;
        if (changed is not { } lane || lane * 2 == last && lanes.Length == road.Lanes.Count) return after;
        // Its spline stays under the road, where others that end on it look for it.
        var by = (after.Width - spline.Width) * (lane * 2 < last ? -0.5f : 0.5f);
        return Beside(after, Math.Clamp(road.Offset + by, after.Width * -0.5f, after.Width * 0.5f));
    }

    /// <summary>The road further right of its spline, or less far, with what's on it in the same place.</summary>
    public static LevelSpline Beside(LevelSpline spline, float offset)
    {
        if (spline.Road is not { } road || road.Offset == offset) return spline;
        var by = offset - road.Offset;
        return RoadTool.KeepInPlace(spline, spline with
        {
            Road = road with { Offset = offset, Details = road.Details.Count == 0 ? road.Details : road.Details.Select(d => d with { Side = d.Side - by }).ToArray() }
        });
    }

    public static bool HasEmergencyLane(LevelSpline spline) => spline.Road?.Lanes.Any(l => l.Kind == RoadLaneKind.Emergency) == true;

    /// <summary>The road with an emergency lane right of those that run each way, or without any.</summary>
    /// <param name="moved">Gives where a lane went, or -1 for one that's gone.</param>
    public static LevelSpline WithEmergencyLanes(LevelSpline spline, bool wanted, out Func<int, int> moved)
    {
        moved = i => i;
        if (spline.Road is not { HasRails: false } road || HasEmergencyLane(spline) == wanted) return spline;
        var from = Enumerable.Range(0, road.Lanes.Count).ToList();
        if (wanted)
        {
            if (road.Lanes.Any(l => l.Runs(true)) && from.Count < RoadLanes.Most) Add(from.Count, RoadLaneDirection.Forward);
            if (road.Lanes.Any(l => l.Runs(false)) && from.Count < RoadLanes.Most) Add(0, RoadLaneDirection.Backward);
        }
        else
        {
            for (var i = from.Count - 1; i >= 0 && from.Count > 1; i--)
            {
                if (spline.Road!.Lanes[i].Kind != RoadLaneKind.Emergency) continue;
                spline = WithLanes(spline, Without(Fitted(spline), i), i);
                from.RemoveAt(i);
            }
        }
        moved = from.IndexOf;
        return spline;

        void Add(int at, RoadLaneDirection direction)
        {
            var lanes = new List<RoadLane>(Fitted(spline));
            lanes.Insert(at, new RoadLane(RoadLaneKind.Emergency, direction, RoadLane.WidthOf(RoadLaneKind.Emergency)));
            spline = WithLanes(spline, [.. lanes], at);
            from.Insert(at, -1);
        }
    }

    /// <summary>All the pieces that a road goes on as under the same name, itself among them.</summary>
    public static List<LevelSpline> WholeRoad(IReadOnlyList<LevelSpline> splines, LevelSpline road)
    {
        var pieces = new List<LevelSpline> { road };
        for (var i = 0; i < pieces.Count; i++)
        {
            // ponytail: looks through all roads for every piece. Keep the ends of roads by place once that's felt.
            var (before, after) = RoadAlignment.Neighbours(splines, pieces[i]);
            foreach (var next in (ReadOnlySpan<LevelSpline?>)[before, after])
                if (next is not null && next.Name == road.Name && !pieces.Exists(p => p.Id == next.Id)) pieces.Add(next);
        }
        return pieces;
    }

    /// <summary>A road whose ends take lanes of another one, after the lanes of that one changed places.</summary>
    /// <param name="moved">Gives where a lane of the other road is now, or -1 when it's gone.</param>
    public static LevelSpline FollowLanes(LevelSpline spline, Guid other, Func<int, int> moved)
    {
        if (spline.Road is not { } road || road.StartOn?.Road != other && road.FinishOn?.Road != other) return spline;
        var (first, last) = RoadAlignment.Driven(road.Lanes);
        var (start, finish) = (Moved(road.StartOn), Moved(road.FinishOn));
        return start == road.StartOn && finish == road.FinishOn ? spline : spline with { Road = road with { StartOn = start, FinishOn = finish } };

        LanePlace? Moved(LanePlace? on)
        {
            if (on is not { } place || place.Road != other) return on;
            // The first of those that are left, which the last one may have become.
            var now = int.MaxValue;
            for (var i = 0; i <= last - first; i++)
                if (moved(place.Lane + i) is >= 0 and var lane) now = Math.Min(now, lane);
            return now == int.MaxValue ? null : place with { Lane = now };
        }
    }

    /// <summary>The lanes with another one like lane <paramref name="index" /> to its right.</summary>
    public static RoadLane[] Doubled(IReadOnlyList<RoadLane> lanes, int index)
    {
        var added = new List<RoadLane>(lanes);
        added.Insert(index + 1, lanes[index] with { Turns = RoadTurns.None });
        added[index] = lanes[index] with { Line = RoadLine.Auto };
        return [.. added];
    }

    public static RoadLane[] Without(IReadOnlyList<RoadLane> lanes, int index)
    {
        var rest = new List<RoadLane>(lanes);
        rest.RemoveAt(index);
        return [.. rest];
    }

    /// <summary>The lanes with two of them in each other's place. The lines between them stay.</summary>
    public static RoadLane[] Swapped(IReadOnlyList<RoadLane> lanes, int a, int b)
    {
        RoadLane[] swapped = [.. lanes];
        (swapped[a], swapped[b]) = (lanes[b] with { Line = lanes[a].Line }, lanes[a] with { Line = lanes[b].Line });
        return swapped;
    }

    /// <summary>A lane turned into another kind, as wide as those usually are.</summary>
    public static RoadLane As(RoadLane lane, RoadLaneKind kind) => lane with
    {
        Kind = kind, Width = RoadLane.WidthOf(kind) == RoadLane.WidthOf(lane.Kind) ? lane.Width : RoadLane.WidthOf(kind),
        Turns = kind <= RoadLaneKind.Bike ? lane.Turns : RoadTurns.None
    };

    /// <summary>
    ///     What was chosen for a junction after the lanes of one of its roads changed: ways from or to a lane follow it, or go
    ///     with it.
    /// </summary>
    /// <param name="lanes">The road's lanes now, or none when the road is gone.</param>
    /// <param name="moved">Gives where a lane is now, or -1 when it's gone.</param>
    public static LevelJunction Follow(LevelJunction junction, Guid road, IReadOnlyList<RoadLane> lanes, Func<int, int> moved)
    {
        var routes = new List<LaneRoute>(junction.Routes.Count);
        var changes = false;
        foreach (var route in junction.Routes)
        {
            if (Moved(route.From) is not { } from)
            {
                changes = true;
                continue;
            }
            var to = new List<LaneRef>(route.To.Count);
            foreach (var lane in route.To)
                if (Moved(lane) is { } there) to.Add(there);
            // One that leads nowhere because its lanes went isn't one that was closed.
            var isLost = to.Count == 0 && route.To.Count > 0;
            changes |= isLost || from != route.From || !to.SequenceEqual(route.To);
            if (!isLost) routes.Add(new LaneRoute(from, to));
        }
        var bans = junction.Bans;
        if (lanes.Count == 0 && bans.Any(b => b.From == road || b.To == road))
            (bans, changes) = (bans.Where(b => b.From != road && b.To != road).ToArray(), true);
        return changes ? junction with { Routes = routes, Bans = bans } : junction;

        LaneRef? Moved(LaneRef lane)
        {
            if (lane.Road != road) return lane;
            var at = moved(lane.Lane);
            return at >= 0 && at < lanes.Count && lanes[at].Runs(lane.Forward) ? lane with { Lane = at } : null;
        }
    }

    /// <summary>The same with one road called another, for the junctions along the part of a road that was split off.</summary>
    public static LevelJunction Renamed(LevelJunction junction, Guid road, Guid to)
    {
        LaneRef Name(LaneRef lane) => lane.Road == road ? lane with { Road = to } : lane;
        if (!junction.Routes.Any(r => r.From.Road == road || r.To.Any(t => t.Road == road)) && !junction.Bans.Any(b => b.From == road || b.To == road)) return junction;
        return junction with
        {
            Routes = junction.Routes.Select(r => new LaneRoute(Name(r.From), r.To.Select(Name).ToArray())).ToArray(),
            Bans = junction.Bans.Select(b => b with { From = b.From == road ? to : b.From, To = b.To == road ? to : b.To }).ToArray()
        };
    }

    /// <summary>
    ///     A road cut in two at one of its points, or null where it can't be. The first part keeps the ID; both keep the shape
    ///     and what's on them.
    /// </summary>
    public static (LevelSpline First, LevelSpline Second)? Split(LevelSpline spline, int point)
    {
        if (spline.Closed || spline.Road is not { } road || point <= 0 || point >= spline.Points.Count - 1 ||
            RoadPath.Create(spline) is not { } path) return null;
        var cut = path.PointDistances[point];
        // Without a neighbour on one side, the point would point elsewhere.
        var (into, outOf) = LevelSplineMath.Tangents(spline, point);
        var at = spline.Points[point] with { TangentIn = into, TangentOut = outOf };
        LevelSplinePoint[] before = [.. spline.Points.Take(point), at], after = [at, .. spline.Points.Skip(point + 1)];
        return (spline with { Points = before, Road = Part(0f, cut) with { FinishOn = null } },
            spline with { Id = Guid.NewGuid(), Points = after, Joins = [], Road = Part(cut, path.Length) with { StartOn = null } });

        RoadProfile Part(float from, float to) => road with
        {
            Details = road.Details.Where(d => d.Along >= from && (d.Along < to || to >= path.Length)).Select(d => d with { Along = d.Along - from }).ToArray(),
            Stretches = road.Stretches.Where(s => s.To > from && s.From < to).Select(s => s with { From = s.From - from, To = s.To - from }).ToArray(),
            Bridges = road.Bridges.Where(b => b.To > from && b.From < to).Select(b => b with { From = b.From - from, To = b.To - from }).ToArray()
        };
    }

    // How long the piece of a road is that has a lane for turning, and the shortest rest that it's cut off from.
    private const float TurnLaneLength = 40f;
    private const float ShortestRest = 15f;

    /// <summary>Which lane of a road only leads to one side at an arm of a junction, or -1.</summary>
    public static int TurnLaneOf(RoadJunction junction, JunctionArm arm, RoadTurns turn)
    {
        if (arm.In.Length < 2) return -1;
        var port = arm.In[turn == RoadTurns.Left ? 0 : ^1];
        var turns = RoadTurns.None;
        foreach (var connection in junction.Connections)
            if (connection.From.Ref == port.Ref && !connection.ByChange) turns |= connection.Turn;
        return turns == turn ? port.Ref.Lane : -1;
    }

    /// <summary>How far along a road a lane for turning begins before a junction, or null when it has one all the way.</summary>
    /// <param name="junctionAt">Where the junction starts.</param>
    public static float? TurnLaneStart(float length, float junctionAt, bool forward)
    {
        var at = junctionAt + (forward ? -TurnLaneLength : TurnLaneLength);
        return at < ShortestRest || at > length - ShortestRest ? null : at;
    }

    /// <summary>A road with one more lane on the outside of those that lead to a junction, which only turns to that side.</summary>
    /// <param name="forward">Whether one drives to the junction the way the road was drawn.</param>
    /// <param name="moved">Gives where the road's lanes went.</param>
    public static LevelSpline WithTurnLane(LevelSpline spline, bool forward, RoadTurns turn, out Func<int, int> moved)
    {
        moved = i => i;
        var lanes = new List<RoadLane>(Fitted(spline));
        // Left as drawn is right for those who come the other way.
        var isFirst = forward == (turn == RoadTurns.Left);
        var beside = isFirst ? lanes.FindIndex(IsMine) : lanes.FindLastIndex(IsMine);
        if (beside < 0 || lanes.Count >= RoadLanes.Most) return spline;
        var at = isFirst ? beside : beside + 1;
        lanes.Insert(at, lanes[beside] with { Turns = turn, Line = isFirst ? RoadLine.Auto : lanes[beside].Line });
        if (!isFirst) lanes[beside] = lanes[beside] with { Line = RoadLine.Auto };
        moved = i => i < at ? i : i + 1;
        return WithLanes(spline, [.. lanes], MovesNone(spline, turn) ? at : null);

        bool IsMine(RoadLane lane) => lane.Kind is RoadLaneKind.Car or RoadLaneKind.Bus && lane.Runs(forward) && !lane.Runs(!forward);
    }

    /// <summary>
    ///     Whether the lanes of a road stay in place when it gets a lane for turning, or loses it. Between two ways both give way
    ///     by half, so that those who go straight on still do beyond a junction with such lanes on both sides.
    /// </summary>
    public static bool MovesNone(LevelSpline spline, RoadTurns turn) => turn == RoadTurns.Right || RoadLanes.IsOneWay(spline.Road!.Lanes, out _);

    /// <summary>A road with a point at a distance along it, which keeps its shape.</summary>
    public static LevelSpline WithPointAt(LevelSpline spline, float along, out int index)
    {
        index = 0;
        if (RoadPath.Create(spline) is not { } path) return spline;
        for (var i = 1; i < spline.Points.Count - 1; i++)
            if (MathF.Abs(path.PointDistances[i] - along) < 1f)
            {
                index = i;
                return spline;
            }
        while (index < spline.Points.Count - 2 && path.PointDistances[index + 1] < along) index++;
        // The share of the curve isn't that of the way along it.
        var (low, high) = (0f, 1f);
        var place = path.At(along);
        for (var i = 0; i < 24; i++)
        {
            var middle = (low + high) * 0.5f;
            var at = LevelSplineMath.EvaluatePosition(spline, index, middle).Xz;
            if (Vector2.Dot(place.Position.Xz + new Vector2(place.Along.Y, -place.Along.X) * path.Profile.Offset - at, place.Along) > 0f) low = middle;
            else high = middle;
        }
        LevelSplinePoint[] points = [.. spline.Points];
        LevelSplineMath.GetSegmentControls(spline, index, out var a, out var b, out var c, out var d);
        // Those that go by their neighbours would turn towards the new one.
        points[index] = points[index] with { TangentIn = index > 0 ? Before(index - 1) : default };
        points[index + 1] = points[index + 1] with { TangentOut = index + 2 < points.Length ? After(index + 1) : default };
        var (ab, bc, cd) = (Vector3.Lerp(a, b, low), Vector3.Lerp(b, c, low), Vector3.Lerp(c, d, low));
        var (abc, bcd) = (Vector3.Lerp(ab, bc, low), Vector3.Lerp(bc, cd, low));
        var cut = Vector3.Lerp(abc, bcd, low);
        points[index] = points[index] with { TangentOut = ab - a };
        points[index + 1] = points[index + 1] with { TangentIn = cd - d };
        index++;
        return spline with { Points = [.. points[..index], new LevelSplinePoint(cut, abc - cut, bcd - cut), .. points[index..]] };

        Vector3 Before(int segment)
        {
            LevelSplineMath.GetSegmentControls(spline, segment, out _, out _, out var control, out var end);
            return control - end;
        }

        Vector3 After(int segment)
        {
            LevelSplineMath.GetSegmentControls(spline, segment, out var start, out var control, out _, out _);
            return control - start;
        }
    }

    /// <summary>What was chosen for a junction in the middle of a road after that one was cut in two there.</summary>
    /// <param name="second">The part after the junction, which was a part of <paramref name="road" />.</param>
    public static LevelJunction Parted(LevelJunction junction, Guid road, Guid second)
    {
        return junction with
        {
            Routes = junction.Routes.Select(r => new LaneRoute(From(r.From), r.To.Select(To).ToArray())).ToArray(),
            Bans = junction.Bans.Select(b => b with { From = b.From == road && !b.FromForward ? second : b.From, To = b.To == road && b.ToForward ? second : b.To }).ToArray()
        };

        LaneRef From(LaneRef lane) => lane.Road == road && !lane.Forward ? lane with { Road = second } : lane;
        LaneRef To(LaneRef lane) => lane.Road == road && lane.Forward ? lane with { Road = second } : lane;
    }

    /// <summary>What was chosen for a junction, or what a new choice for it starts from.</summary>
    public static LevelJunction SettingsOf(RoadJunction junction) => junction.Settings ?? new LevelJunction { Position = junction.Position };

    /// <summary>Leads a lane to another one, or no longer when it does already. Where else it leads stays.</summary>
    public static LevelJunction Toggle(RoadJunction junction, LaneRef from, LaneRef to)
    {
        var ways = new List<LaneRef>();
        foreach (var connection in junction.Connections)
            if (connection.From.Ref == from && !connection.ByChange) ways.Add(connection.To.Ref);
        if (!ways.Remove(to)) ways.Add(to);
        return Led(junction, from, ways);
    }

    /// <summary>Leads a lane to some others and nowhere else.</summary>
    public static LevelJunction Led(RoadJunction junction, LaneRef from, IReadOnlyList<LaneRef> to)
    {
        var settings = SettingsOf(junction);
        return settings with { Routes = [.. settings.Routes.Where(r => r.From != from), new LaneRoute(from, to)] };
    }

    /// <summary>The turns there are from an arm of a junction, and which of them one may take.</summary>
    public static (RoadTurns There, RoadTurns Allowed) TurnsOf(RoadJunction junction, JunctionArm arm)
    {
        var (there, allowed) = (RoadTurns.None, RoadTurns.None);
        foreach (var (to, turn) in junction.TurnsOf(arm))
        {
            if (turn == RoadTurns.UTurn || arm.In.Length == 0) continue;
            there |= turn;
            if (junction.Settings?.Bans.Contains(BanOf(arm, to)) != true) allowed |= turn;
        }
        return (there, allowed);
    }

    /// <summary>Forbids a turn from an arm of a junction, or allows it again.</summary>
    public static LevelJunction ToggleTurn(RoadJunction junction, JunctionArm arm, RoadTurns turn)
    {
        var settings = SettingsOf(junction);
        var allows = (TurnsOf(junction, arm).Allowed & turn) == 0;
        var bans = new List<TurnBan>(settings.Bans);
        foreach (var (to, way) in junction.TurnsOf(arm))
        {
            if (way != turn) continue;
            var ban = BanOf(arm, to);
            bans.Remove(ban);
            if (!allows) bans.Add(ban);
        }
        return settings with { Bans = bans };
    }

    private static TurnBan BanOf(JunctionArm from, JunctionArm to) => new(from.SplineId, from.Forward, to.SplineId, !to.Forward);

    /// <summary>The crosswalk over an arm of a junction, or null.</summary>
    /// <param name="road">The arm's road as it is now. The junction may have been found before its details changed.</param>
    public static RoadDetail? CrosswalkOf(JunctionArm arm, RoadProfile road)
    {
        foreach (var detail in road.Details)
            if (detail.Kind == RoadDetailKind.Crosswalk && (arm.Along - detail.Along) * (arm.Forward ? 1f : -1f) is > -6f and < 14f) return detail;
        return null;
    }

    /// <summary>A crosswalk for an arm of a junction, or null when the road is too short for one.</summary>
    public static RoadDetail? NewCrosswalk(JunctionArm arm)
    {
        var crosswalk = RoadDetail.Create(RoadDetailKind.Crosswalk, 0f, 0f);
        var along = arm.Along - (crosswalk.Size + 0.7f) * (arm.Forward ? 1f : -1f);
        if (arm.Path.Closed) along = (along + arm.Path.Length) % arm.Path.Length;
        return along >= crosswalk.Size && along <= arm.Path.Length - crosswalk.Size ? crosswalk with { Along = along } : null;
    }

    /// <summary>The way an arm leads away from its junction, such as "NE". North is towards -Z.</summary>
    public static string DirectionOf(JunctionArm arm)
    {
        ReadOnlySpan<string> names = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
        return names[(int)MathF.Round(BearingOf(arm) * 8f) % 8];
    }

    /// <summary>The same as a share of the full circle, clockwise from just before north.</summary>
    public static float BearingOf(JunctionArm arm)
    {
        var turn = MathF.Atan2(-arm.Into.X, arm.Into.Y) / MathF.Tau;
        return turn < -1f / 16f ? turn + 1f : turn;
    }

    /// <summary>The junction whose roads a place is among, or null. The one it's furthest inside of.</summary>
    public static RoadJunction? Pick(IReadOnlyList<RoadJunction> junctions, Vector2 at)
    {
        RoadJunction? found = null;
        var best = 1f;
        foreach (var junction in junctions)
            if ((junction.Position - at).Length / MathF.Max(4f, junction.Radius) is var away && away < best) (found, best) = (junction, away);
        return found;
    }

    /// <summary>Outlines one lane of a road near a place, such as the camera.</summary>
    public static void DrawLane(DebugDraw3D debug, RoadPath path, IReadOnlyList<RoadLane> lanes, int lane, Vector3 near, float reach = 400f)
    {
        if (lane < 0 || lane >= lanes.Count) return;
        const float step = 2f;
        var (left, right) = (-path.HalfWidth, 0f);
        for (var i = 0; i < lane; i++) left += lanes[i].Width;
        right = left + lanes[lane].Width;
        (Vector3 Left, Vector3 Right)? last = null;
        for (var along = 0f; along < path.Length + step; along += step)
        {
            var at = MathF.Min(along, path.Length);
            // ponytail: walks the whole road every frame. Look only near the camera once roads of many kilometres are edited.
            var middle = path.At(at).Position;
            if ((middle - near).LengthSquared > reach * reach)
            {
                last = null;
                continue;
            }
            var here = (Over(path, at, left + 0.1f), Over(path, at, right - 0.1f));
            if (last is { } before)
            {
                debug.Line(before.Left, here.Item1, LaneColor, width: 3f);
                debug.Line(before.Right, here.Item2, LaneColor, width: 3f);
            }
            last = here;
        }
    }

    private static Vector3 Over(RoadPath path, float along, float side) => path.Point(along, side) + Vector3.UnitY * 0.12f;

    /// <summary>Rings a junction.</summary>
    public static void DrawMarker(DebugDraw3D debug, RoadJunction junction, Vector4 color, float width)
    {
        debug.Circle(new Vector3(junction.Position.X, HeightOf(junction), junction.Position.Y), Vector3.UnitY, MathF.Max(2f, junction.Radius), color, DebugDepth.OnTop, width);
    }

    /// <summary>Draws where ends of roads would be led to meet.</summary>
    public static void DrawMeeting(DebugDraw3D debug, RoadMeeting meeting, Vector4 color, float width)
    {
        var at = new Vector3(meeting.At.X, meeting.Height + 0.35f, meeting.At.Y);
        const int dashes = 20;
        var radius = RadiusOf(meeting);
        for (var i = 0; i < dashes; i++)
            debug.Line(at + Around(i), at + Around(i + 0.55f), color, DebugDepth.OnTop, width);
        foreach (var end in meeting.Ends)
        {
            var (from, to) = (end.Path.At(end.Along).Position + Vector3.UnitY * 0.35f, at);
            var way = to - from;
            var length = way.Length - radius;
            for (var along = 0f; along < length; along += 2.4f)
                debug.Line(from + way * (along / way.Length), from + way * (MathF.Min(along + 1.3f, length) / way.Length), color, DebugDepth.OnTop, width);
        }

        Vector3 Around(float dash) => new Vector3(MathF.Cos(dash / dashes * MathF.Tau), 0f, MathF.Sin(dash / dashes * MathF.Tau)) * radius;
    }

    /// <summary>How far from the middle a click still means that roads should meet there.</summary>
    public static float RadiusOf(RoadMeeting meeting)
    {
        var radius = 4f;
        foreach (var end in meeting.Ends) radius = MathF.Max(radius, end.Path.HalfWidth);
        return radius;
    }

    /// <summary>Draws all the ways through a junction, by where they turn.</summary>
    public static void DrawWays(DebugDraw3D debug, RoadJunction junction)
    {
        var height = HeightOf(junction);
        foreach (var connection in junction.Connections)
        {
            var color = ColorOf(connection.Turn) with { W = connection.ByChange ? 0.3f : 0.85f };
            const int steps = 12;
            for (var i = 0; i < steps; i++)
            {
                var (from, to) = (connection.At(i / (float)steps), connection.At((i + 1) / (float)steps));
                debug.Line(new Vector3(from.X, height, from.Y), new Vector3(to.X, height, to.Y), color, DebugDepth.OnTop, connection.IsChosen ? 3.5f : 2f);
            }
        }
    }

    private static Vector4 ColorOf(RoadTurns turn) => turn switch
    {
        RoadTurns.Left => LeftColor,
        RoadTurns.Right => RightColor,
        RoadTurns.UTurn => BackColor,
        _ => ThroughColor
    };

    private static float HeightOf(RoadJunction junction)
    {
        var height = 0f;
        foreach (var arm in junction.Arms) height += arm.Path.At(arm.Along).Position.Y;
        return height / Math.Max(1, junction.Arms.Length) + 0.35f;
    }
}
