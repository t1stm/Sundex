using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor.Terrain;

/// <summary>An end of a lane, which can be led to the starts of others, or the start of one, which others can be led to.</summary>
/// <param name="LeadsIn">Whether one drives to the end, rather than away from it.</param>
/// <param name="Junction">Where it is, or null on a road that nothing goes on from, or along one.</param>
/// <param name="Mark">Where it's marked: on its lane, as near to the end as that one is about as wide as usual.</param>
/// <param name="Width">How wide the lane is there.</param>
public readonly record struct LaneEnd(JunctionArm Arm, LanePort Port, bool LeadsIn, RoadJunction? Junction, Vector2 Mark, float Width)
{
    /// <summary>Whether nothing goes on from the road there.</summary>
    public bool IsLoose { get; init; }

    /// <summary>Whether it leads to another lane, or another one leads here.</summary>
    public bool IsLed { get; init; }

    /// <summary>The way one drives there.</summary>
    public Vector2 Way => LeadsIn ? Arm.Into : -Arm.Into;

    /// <summary>Which one it is among the road's lanes that go the same way, from 1 on the left.</summary>
    public int Number
    {
        get
        {
            var (at, end) = (0, Port.Ref);
            foreach (var port in LeadsIn ? Arm.In : Arm.Out)
            {
                at++;
                if (port.Ref == end) return at;
            }
            return at;
        }
    }

    /// <summary>Whether it's the same end, though its road may have changed.</summary>
    public bool IsSame(in LaneEnd other) => LeadsIn == other.LeadsIn && Port.Ref == other.Port.Ref && (Port.At - other.Port.At).LengthSquared < 40f * 40f;
}

/// <summary>An end that a picked one can be led to, or that can be led to it.</summary>
/// <param name="IsLed">Whether it is already.</param>
/// <param name="Link">The road that was built between them, or that would be widened for them. Null at the same junction.</param>
public readonly record struct LaneTarget(LaneEnd End, bool IsLed, LaneLink? Link);

/// <summary>A road that was built to lead lanes of one road to lanes of another.</summary>
/// <param name="Along">Whether one drives from the one to the other the way it was drawn.</param>
/// <param name="Place">Which of its lanes the two ends have, from the first that's driven on. One too low or too high when there's none yet.</param>
public readonly record struct LaneLink(LevelSpline Road, bool Along, int Place, int Count)
{
    public bool HasLane => Place >= 0 && Place < Count;

    /// <summary>The one of its lanes that leads from the one end to the other.</summary>
    public LaneRef Lane => new(Road.Id, RoadAlignment.Driven(Road.Road!.Lanes).First + Place, Along);
}

/// <summary>Leads the lanes of roads to each other, with a piece of road between them where they don't meet.</summary>
public static class LaneConnector
{
    // Roads that end this close to each other are joined rather than linked by another one.
    private const float Near = 12f;
    private const float Farthest = 200f;
    private const float Steepest = 0.2f;

    /// <summary>All ends of lanes at some junctions and at some ends of roads.</summary>
    public static void EndsOf(IReadOnlyList<RoadJunction> junctions, IReadOnlyList<JunctionArm> looseEnds, List<LaneEnd> ends)
    {
        foreach (var junction in junctions)
        foreach (var arm in junction.Arms)
            Add(arm, junction);
        foreach (var arm in looseEnds) Add(arm, null);

        void Add(JunctionArm arm, RoadJunction? junction)
        {
            var seen = Seen(arm);
            for (var i = 0; i < arm.In.Length; i++) AddEnd(arm.In[i], seen.In[i], true);
            for (var i = 0; i < arm.Out.Length; i++) AddEnd(arm.Out[i], seen.Out[i], false);

            void AddEnd(in LanePort port, in LanePort mark, bool leadsIn)
            {
                var isLed = false;
                foreach (var connection in junction?.Connections ?? [])
                    isLed |= (leadsIn ? connection.From : connection.To).Ref == port.Ref;
                ends.Add(new LaneEnd(arm, port, leadsIn, junction, mark.At, mark.Width) { IsLoose = junction is null, IsLed = isLed });
            }
        }
    }

    // As near to the end as all lanes are wide enough to stand on, in front of the piece where some come or go.
    private static JunctionArm Seen(JunctionArm arm)
    {
        var most = MathF.Min(24f, arm.Path.Length * 0.4f);
        for (var back = MathF.Min(2.1f, most); ; back = MathF.Min(back + 3f, most))
        {
            var seen = arm.Behind(back);
            if (back >= most || Array.TrueForAll(seen.In, IsWide) && Array.TrueForAll(seen.Out, IsWide)) return seen;
        }

        static bool IsWide(LanePort port) => port.Width > port.Lane.Width * 0.85f;
    }

    /// <summary>The place along a road that a picked end can be led to, or from, or null when no lane there goes its way.</summary>
    public static LaneEnd? PlaceOn(Road road, float along, float side, in LaneEnd picked)
    {
        var (path, lanes) = (road.Path, road.Path.Profile.Lanes);
        if (path.Profile.HasRails || !path.Closed && (along < Near || along > path.Length - Near)) return null;
        var lane = 0;
        while (lane < lanes.Count - 1 && side > EdgeOf(path, lane + 1)) lane++;
        foreach (var forward in (ReadOnlySpan<bool>)[true, false])
        {
            if (!lanes[lane].Runs(forward) || road.ArmAt(along, forward == !picked.LeadsIn) is not { } arm) continue;
            foreach (var port in picked.LeadsIn ? arm.Out : arm.In)
            {
                var place = new LaneEnd(arm, port, !picked.LeadsIn, null, port.At, port.Width);
                if (port.Ref.Lane == lane && Vector2.Dot(place.Way, picked.Way) > 0f && CanBuild(picked, place)) return place;
            }
        }
        return null;
    }

    /// <summary>The ends that a picked one can be led to, or from.</summary>
    /// <param name="ends">Those there are.</param>
    /// <param name="canMeet">Whether the roads of two ends can be led to one place, where they make a junction.</param>
    public static List<LaneTarget> TargetsOf(in LaneEnd picked, IReadOnlyList<LaneEnd> ends, IReadOnlyList<LevelSpline> splines, Func<LaneEnd, LaneEnd, bool>? canMeet = null)
    {
        var links = LinksAt(picked.Port.At, splines);
        var targets = new List<LaneTarget>();
        foreach (var end in ends)
        {
            if (end.LeadsIn == picked.LeadsIn) continue;
            var (from, to) = InOrder(picked, end);
            if (ShareJunction(from, to))
            {
                targets.Add(new LaneTarget(end, Leads(from.Junction!, from.Port.Ref, to.Port.Ref), null));
                continue;
            }
            var link = LinkOf(links, from, to);
            if (link is { HasLane: true } road) targets.Add(new LaneTarget(end, LeadsOver(from, to, road.Lane), link));
            // One that already leads somewhere is only offered what's free, or all of a city would be.
            else if (canMeet?.Invoke(picked, end) == true) targets.Add(new LaneTarget(end, false, null));
            else if ((end.IsLoose || !picked.IsLed || link is not null) && CanBuild(from, to)) targets.Add(new LaneTarget(end, false, link));
        }
        // The road between two ends stands for them, not for itself.
        foreach (var led in targets.FindAll(t => t is { IsLed: true, Link: not null })) targets.RemoveAll(t => t.Link is null && t.End.Port.Ref == led.Link!.Value.Lane);
        return targets;
    }

    private static bool LeadsOver(in LaneEnd from, in LaneEnd to, LaneRef lane) =>
        from.Junction is { } first && to.Junction is { } last && Leads(first, from.Port.Ref, lane) && Leads(last, lane, to.Port.Ref);

    private static List<LevelSpline> LinksAt(Vector2 at, IReadOnlyList<LevelSpline> splines)
    {
        var links = new List<LevelSpline>();
        foreach (var spline in splines)
            if (spline is { Road: { StartOn: not null, FinishOn: not null }, Points.Count: >= 2 } &&
                (IsNear(spline.Points[0].Position.Xz, at) || IsNear(spline.Points[^1].Position.Xz, at))) links.Add(spline);
        return links;
    }

    private static bool IsNear(Vector2 a, Vector2 b) => (a - b).LengthSquared < 25f * 25f;

    /// <summary>The road that was built between two ends, or null.</summary>
    public static LaneLink? LinkOf(IReadOnlyList<LevelSpline> splines, in LaneEnd from, in LaneEnd to) => LinkOf(LinksAt(from.Port.At, splines), from, to);

    /// <summary>The one that leads to the other first.</summary>
    public static (LaneEnd From, LaneEnd To) InOrder(in LaneEnd a, in LaneEnd b) => a.LeadsIn ? (a, b) : (b, a);

    public static bool ShareJunction(in LaneEnd a, in LaneEnd b) => a.Junction is { } one && b.Junction is { } other && one.Position == other.Position;

    /// <summary>Whether a lane leads straight to another one through a junction, rather than by a change of lanes.</summary>
    public static bool Leads(RoadJunction junction, LaneRef from, LaneRef to)
    {
        foreach (var connection in junction.Connections)
            if (connection.From.Ref == from && connection.To.Ref == to && !connection.ByChange) return true;
        return false;
    }

    /// <summary>Whether one gets from an end to another without turning around.</summary>
    // ponytail: loops of more than a right angle at either end have to be drawn by hand. Give them points in between once that's missed.
    public static bool CanBuild(in LaneEnd a, in LaneEnd b)
    {
        var (from, to) = InOrder(a, b);
        var way = PlaceOf(to) - PlaceOf(from);
        var length = way.Length;
        if (length > Farthest || (from.Port.Lane.Kind == RoadLaneKind.Bike) != (to.Port.Lane.Kind == RoadLaneKind.Bike)) return false;
        if (MathF.Abs(HeightOf(to) - HeightOf(from)) > MathF.Max(1f, length * Steepest)) return false;
        if (from.Port.Ref.Road == to.Port.Ref.Road && length < 30f) return false;
        if (length < Near && !from.IsLoose && !to.IsLoose) return false;
        return length < 2f ? Vector2.Dot(from.Way, to.Way) > 0.5f : Vector2.Dot(from.Way, way) > length * 0.1f && Vector2.Dot(to.Way, way) > length * 0.1f;
    }

    /// <summary>
    ///     Where the roads of two ends have to be led for the one end to lead to the other through a junction, or null when they
    ///     aren't free to go there or a piece of road between them does.
    /// </summary>
    /// <param name="meetings">The places that several ends of roads around face.</param>
    public static RoadMeeting? MeetingOf(in LaneEnd a, in LaneEnd b, IReadOnlyList<RoadMeeting> meetings, IReadOnlyList<JunctionArm> looseEnds, RoadNetwork roads)
    {
        if (a.Port.Ref.Road == b.Port.Ref.Road || (a.Port.Lane.Kind == RoadLaneKind.Bike) != (b.Port.Lane.Kind == RoadLaneKind.Bike)) return null;
        if (a.IsLoose && b.IsLoose)
        {
            foreach (var meeting in meetings)
                if (meeting.Ends.Length > 2 && Array.Exists(meeting.Ends, IsAt(a)) && Array.Exists(meeting.Ends, IsAt(b))) return meeting;
            return CanBuild(a, b) ? null : RoadMeeting.Of(a.Arm, b.Arm, looseEnds, roads);
        }
        if (!a.IsLoose && !b.IsLoose || CanBuild(a, b)) return null;
        var (loose, other) = a.IsLoose ? (a, b) : (b, a);
        return other.Junction is { } junction ? RoadMeeting.With(loose.Arm, junction) : null;

        static Predicate<JunctionArm> IsAt(LaneEnd end) => arm => arm.Path == end.Arm.Path && arm.Forward == end.Arm.Forward;
    }

    /// <summary>Whether two ends are so close that one road is moved to the other one rather than linked with it.</summary>
    public static bool Touch(in LaneEnd from, in LaneEnd to) => (from.IsLoose || to.IsLoose) && (PlaceOf(to) - PlaceOf(from)).Length < Near;

    private static LaneLink? LinkOf(List<LevelSpline> links, in LaneEnd from, in LaneEnd to)
    {
        LaneLink? next = null;
        foreach (var spline in links)
        {
            var (start, finish) = (spline.Road!.StartOn!.Value, spline.Road.FinishOn!.Value);
            foreach (var along in (ReadOnlySpan<bool>)[true, false])
            {
                var (first, last) = along ? (start, finish) : (finish, start);
                var (head, tail) = along ? (spline.Points[0], spline.Points[^1]) : (spline.Points[^1], spline.Points[0]);
                if (first.Road != from.Port.Ref.Road || last.Road != to.Port.Ref.Road ||
                    !IsNear(head.Position.Xz, from.Port.At) || !IsNear(tail.Position.Xz, to.Port.At)) continue;
                var driven = RoadAlignment.Driven(spline.Road.Lanes);
                var count = driven.Last - driven.First + 1;
                var place = Place(first, from.Port.Ref);
                if (place != Place(last, to.Port.Ref) || place < -1 || place > count) continue;
                var link = new LaneLink(spline, along, place, count);
                if (link.HasLane && spline.Road.Lanes[driven.First + place].Runs(along)) return link;
                if (!link.HasLane && spline.Road.Lanes.Count < RoadLanes.Most) next = link;

                int Place(LanePlace on, LaneRef lane) => along == lane.Forward ? lane.Lane - on.Lane : on.Lane + count - 1 - lane.Lane;
            }
        }
        return next;
    }

    /// <summary>The road between two ends with one more lane for them, beside those it has.</summary>
    /// <param name="moved">Gives where its lanes went.</param>
    public static LevelSpline Widened(in LaneLink link, in LaneEnd from, in LaneEnd to, out Func<int, int> moved)
    {
        var (first, last) = RoadAlignment.Driven(link.Road.Road!.Lanes);
        var at = link.Place < 0 ? first : last + 1;
        moved = i => i < at ? i : i + 1;
        var lanes = new List<RoadLane>(LaneTool.Fitted(link.Road));
        var lane = from.Port.Lane;
        lanes.Insert(at, new RoadLane(lane.Kind, link.Along ? RoadLaneDirection.Forward : RoadLaneDirection.Backward, lane.Width));
        return On(LaneTool.WithLanes(link.Road, [.. lanes], at), link.Along, from, to, (on, taken) => Math.Min(on, taken));
    }

    /// <summary>The road between two ends without the lane that they have on it, or null when that's its only one.</summary>
    /// <param name="moved">Gives where its lanes went, or -1.</param>
    public static LevelSpline? Narrowed(in LaneLink link, in LaneEnd from, in LaneEnd to, out Func<int, int> moved)
    {
        var at = RoadAlignment.Driven(link.Road.Road!.Lanes).First + link.Place;
        moved = i => i == at ? -1 : i > at ? i - 1 : i;
        if (link.Count == 1) return null;
        var after = LaneTool.WithLanes(link.Road, LaneTool.Without(LaneTool.Fitted(link.Road), at), at);
        return On(after, link.Along, from, to, (on, taken) => taken == on ? on + 1 : on);
    }

    private static LevelSpline On(LevelSpline spline, bool along, in LaneEnd from, in LaneEnd to, Func<int, int, int> first)
    {
        var (start, finish) = along ? (from, to) : (to, from);
        var road = spline.Road!;
        return spline with
        {
            Road = road with
            {
                StartOn = road.StartOn!.Value with { Lane = first(road.StartOn.Value.Lane, start.Port.Ref.Lane) },
                FinishOn = road.FinishOn!.Value with { Lane = first(road.FinishOn.Value.Lane, finish.Port.Ref.Lane) }
            }
        };
    }

    /// <summary>A road from one end to another, which leaves the one and comes to the other straight along their lanes.</summary>
    /// <param name="all">Whether it also has the lanes beside them, as far as both roads have some that go the same way.</param>
    public static LevelSpline Between(LevelSpline a, in LaneEnd from, LevelSpline b, in LaneEnd to, bool all)
    {
        var (own, there) = (LaneTool.Fitted(a), LaneTool.Fitted(b));
        var (lane, other) = (from.Port.Ref, to.Port.Ref);
        var (left, right) = (0, 0);
        while (all && right - left < RoadLanes.Most - 1 && GoOn(right + 1)) right++;
        while (all && right - left < RoadLanes.Most - 1 && GoOn(left - 1)) left--;

        var lanes = new RoadLane[right - left + 1];
        for (var i = 0; i < lanes.Length; i++)
        {
            var taken = own[Beside(lane, left + i)];
            var direction = taken.Direction == RoadLaneDirection.Both ? taken.Direction : taken.Runs(lane.Forward) ? RoadLaneDirection.Forward : RoadLaneDirection.Backward;
            lanes[i] = new RoadLane(taken.Kind, direction, taken.Width);
        }
        // One that comes off a wider road is more like the road it leads to.
        var isLikeFirst = own.Count(l => l.IsDriven) <= there.Count(l => l.IsDriven);
        var like = isLikeFirst ? a : b;
        var profile = like.Road!;
        var isTurned = !(isLikeFirst ? lane : other).Forward;
        var (start, finish) = (Middle(from), Middle(to));
        var (leaves, comes) = RoadJunction.Handles(start, from.Way, finish, to.Way);
        var road = like with
        {
            Id = Guid.NewGuid(), Closed = false, Width = RoadLanes.WidthOf(lanes), Joins = [], Stamp = null, Even = true, ScatterMesh = "",
            Points =
            [
                new LevelSplinePoint(At(start, HeightOf(from)), TangentOut: At(leaves - start, 0f)),
                new LevelSplinePoint(At(finish, HeightOf(to)), At(comes - finish, 0f))
            ],
            Road = profile with
            {
                Lanes = lanes, Offset = 0f, Details = [], Stretches = [], Bridges = [],
                LeftSidewalk = isTurned ? profile.RightSidewalk : profile.LeftSidewalk, RightSidewalk = isTurned ? profile.LeftSidewalk : profile.RightSidewalk,
                StartOn = new LanePlace(lane.Road, First(lane)), FinishOn = new LanePlace(other.Road, First(other))
            }
        };
        // From one bridge to another.
        if (from.Arm.Path.IsBridge(from.Arm.Along) && to.Arm.Path.IsBridge(to.Arm.Along) && RoadPath.Create(road) is { } path)
            road = road with { Road = road.Road! with { Bridges = [new RoadBridge(0f, path.Length)] } };
        return road;

        static Vector3 At(Vector2 at, float height) => new(at.X, height, at.Y);
        static int Beside(LaneRef lane, int by) => lane.Forward ? lane.Lane + by : lane.Lane - by;
        int First(LaneRef on) => Math.Min(Beside(on, left), Beside(on, right));
        Vector2 Middle(in LaneEnd end) => PlaceOf(end, First(end.Port.Ref), right - left + 1);

        bool GoOn(int by)
        {
            var (i, j) = (Beside(lane, by), Beside(other, by));
            return i >= 0 && i < own.Length && j >= 0 && j < there.Length && own[i].IsDriven && there[j].IsDriven &&
                   (own[i].Kind == RoadLaneKind.Bike) == (there[j].Kind == RoadLaneKind.Bike) &&
                   own[i].Runs(lane.Forward) == there[j].Runs(other.Forward) && own[i].Runs(!lane.Forward) == there[j].Runs(!other.Forward);
        }
    }

    /// <summary>
    ///     Which of two roads goes on to the other one with all of its lanes, so that it only has to be made longer, or null when a
    ///     road between the two has to be built for some of them.
    /// </summary>
    /// <param name="to">Where it goes: the end of the other road, even if a junction there starts before it.</param>
    public static bool? GoesOn(LevelSpline first, in LaneEnd from, LevelSpline last, in LaneEnd to, bool prefersFirst, out LaneEnd end)
    {
        end = to;
        if (first.Id == last.Id) return null;
        var lanes = Between(first, from, last, to, all: true).Road!.Lanes.Count;
        foreach (var movesFirst in (ReadOnlySpan<bool>)[prefersFirst, !prefersFirst])
        {
            var (road, own, other) = movesFirst ? (first, from, to) : (last, to, from);
            if (!own.IsLoose || RoadAlignment.Driven(road.Road!.Lanes) is var (a, b) && b - a + 1 != lanes) continue;
            end = other;
            if (other.Junction is not { } junction) return movesFirst;
            var arm = other.Arm;
            if (arm.Path.Closed || Array.Exists(junction.Arms, x => x != arm && x.Path == arm.Path)) return movesFirst;
            var tip = other with { Arm = arm.Behind(-arm.Path.Length) };
            // Not across the junction, nor back from it.
            var (left, right) = movesFirst ? (own, tip) : (tip, own);
            if ((PlaceOf(tip) - PlaceOf(own)).Length < (PlaceOf(other) - PlaceOf(own)).Length && CanBuild(left, right)) end = tip;
            return movesFirst;
        }
        return null;
    }

    /// <summary>
    ///     Moves an end of a road that nothing goes on from to another one, so that the lanes of the two run on side by side with
    ///     the given ones as close to each other as there's room.
    /// </summary>
    /// <returns>What becomes of both roads.</returns>
    public static (LevelSpline Moved, LevelSpline Other) Joined(LevelSpline moved, in LaneEnd end, LevelSpline other, in LaneEnd to)
    {
        var (lane, there) = (end.Port.Ref, to.Port.Ref);
        var (own, others) = (RoadAlignment.Driven(moved.Road!.Lanes), RoadAlignment.Driven(other.Road!.Lanes));
        var (count, most) = (own.Last - own.First + 1, others.Last - others.First + 1);
        // How many are left of each, as one drives there.
        var (left, otherLeft) = (lane.Forward ? lane.Lane - own.First : own.Last - lane.Lane, there.Forward ? there.Lane - others.First : others.Last - there.Lane);
        var shared = Math.Min(count, most);
        var (skip, otherSkip) = (Math.Clamp(left - otherLeft, 0, count - shared), Math.Clamp(otherLeft - left, 0, most - shared));
        var first = lane.Forward ? own.First + skip : own.Last - skip - shared + 1;
        var otherFirst = there.Forward ? others.First + otherSkip : others.Last - otherSkip - shared + 1;

        var atStart = end.Arm.Along <= 0f;
        var drawn = lane.Forward ? to.Way : -to.Way;
        var path = end.Arm.Path;
        var side = (EdgeOf(path, first) + EdgeOf(path, first + shared)) * 0.5f + moved.Road.Offset;
        var at = PlaceOf(to, otherFirst, shared) - new Vector2(-drawn.Y, drawn.X) * side;
        LanePlace? takes = count < most || to is { Junction: null, IsLoose: false } ? new LanePlace(other.Id, otherFirst) : null;
        // One that's further away goes on from where it ended.
        if ((moved.Points[atStart ? 0 : ^1].Position.Xz - at).Length >= Near)
        {
            moved = RoadMeeting.Led(moved, atStart, at, HeightOf(to), atStart ? -drawn : drawn);
            moved = moved with { Road = atStart ? moved.Road! with { StartOn = takes } : moved.Road! with { FinishOn = takes } };
        }
        else moved = RoadAlignment.Meet(moved, atStart, at, atStart ? drawn : -drawn, takes);
        LevelSplinePoint[] points = [.. moved.Points];
        ref var tip = ref points[atStart ? 0 : ^1];
        tip = tip with { Position = tip.Position with { Y = HeightOf(to) } };
        moved = moved with { Points = points };
        if (count > most && to.IsLoose)
        {
            var on = new LanePlace(moved.Id, first);
            other = other with { Road = to.Arm.Along <= 0f ? other.Road with { StartOn = on } : other.Road with { FinishOn = on } };
        }
        return (moved, other);
    }

    /// <summary>Where a lane's end would be if none of its road's lanes gave way there.</summary>
    public static Vector2 PlaceOf(in LaneEnd end) => PlaceOf(end, end.Port.Ref.Lane, 1);

    private static Vector2 PlaceOf(in LaneEnd end, int first, int count) =>
        end.Arm.Path.Point(end.Arm.Along, (EdgeOf(end.Arm.Path, first) + EdgeOf(end.Arm.Path, first + count)) * 0.5f).Xz;

    private static float HeightOf(in LaneEnd end) => end.Arm.Path.At(end.Arm.Along).Position.Y;

    private static float EdgeOf(RoadPath path, int edge)
    {
        var lanes = path.Profile.Lanes;
        var before = 0f;
        for (var i = 0; i < edge; i++) before += lanes[i].Width;
        return path.HalfWidth * (2f * before / MathF.Max(0.01f, RoadLanes.WidthOf(lanes)) - 1f);
    }
}
