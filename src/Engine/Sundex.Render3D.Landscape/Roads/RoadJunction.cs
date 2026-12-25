using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>The end of a lane at a junction.</summary>
/// <param name="At">Its middle.</param>
/// <param name="Width">How wide it is there.</param>
public readonly record struct LanePort(LaneRef Ref, RoadLane Lane, Vector2 At, float Width);

/// <summary>A road that leads to a junction, and away from it.</summary>
public sealed class JunctionArm
{
    internal JunctionArm(RoadLinks road, float along, bool forward, bool yields)
    {
        (Road, Along, Forward, Yields) = (road, along, forward, yields);
        var place = road.Path.PlaceAt(along, 0f);
        (At, Into) = (road.Path.PointAt(along, 0f), forward ? place.Direction : -place.Direction);
        In = PortsOf(forward);
        Out = PortsOf(!forward);
    }

    internal RoadLinks Road { get; }
    public RoadPath Path => Road.Path;
    public Guid SplineId => Path.SplineId;

    /// <summary>How far along the road the junction starts.</summary>
    public float Along { get; }

    /// <summary>Whether one drives into the junction the way the road was drawn.</summary>
    public bool Forward { get; }

    /// <summary>Whether another road goes first.</summary>
    public bool Yields { get; }

    public Vector2 At { get; }

    /// <summary>The way into the junction.</summary>
    public Vector2 Into { get; }

    /// <summary>The lanes that lead to the junction, from left to right as one drives there.</summary>
    public LanePort[] In { get; }

    /// <summary>The lanes that lead away from it, from left to right as one drives away.</summary>
    public LanePort[] Out { get; }

    /// <summary>The same road some metres before the junction, or beyond it.</summary>
    public JunctionArm Behind(float metres) => new(Road, Path.Closed ? Path.Wrap(Along + (Forward ? -metres : metres)) : Math.Clamp(Along + (Forward ? -metres : metres), 0f, Path.Length), Forward, Yields);

    private LanePort[] PortsOf(bool forward)
    {
        var lanes = Path.Profile.Lanes;
        var ports = new List<LanePort>(lanes.Count);
        for (var n = 0; n < lanes.Count; n++)
        {
            var i = forward ? n : lanes.Count - 1 - n;
            if (!lanes[i].Runs(forward)) continue;
            var (left, right) = (Road.EdgeAt(i, Along), Road.EdgeAt(i + 1, Along));
            ports.Add(new LanePort(new LaneRef(SplineId, i, forward), lanes[i], Path.PointAt(Along, (left + right) * 0.5f), right - left));
        }
        return [.. ports];
    }
}

/// <summary>A way through a junction from one lane to another: a cubic curve from <see cref="A" /> to <see cref="D" />.</summary>
/// <param name="ByChange">Whether one only gets to that lane by changing lanes on the way.</param>
public readonly record struct LaneConnection(LanePort From, LanePort To, RoadTurns Turn, Vector2 A, Vector2 B, Vector2 C, Vector2 D, bool IsChosen, bool ByChange)
{
    public Vector2 At(float t)
    {
        var u = 1f - t;
        return A * (u * u * u) + B * (3f * u * u * t) + C * (3f * u * t * t) + D * (t * t * t);
    }
}

/// <summary>A place where paved roads meet, with the ways that lead through it from lane to lane.</summary>
public sealed class RoadJunction
{
    // Meetings along a road that are closer than this are one junction.
    private const float Gap = 2f;

    // An end of a road that's shorter than this leads nowhere.
    private const float ShortestArm = 2f;

    // How far from the edge of the road that crosses it a road's own lanes end.
    private const float Mouth = 1.3f;

    // The sine of the smallest angle at which two roads cross.
    private const float Beside = 0.3f;

    // How long a road has to be between two parts of a junction for cars to stay there.
    private const float ShortestStay = 8f;

    private const int MostRoads = 64;

    /// <summary>The part of a road that belongs to a junction.</summary>
    internal readonly record struct Part(RoadLinks Road, float From, float To);

    private RoadJunction(List<Part> parts, Comparison<RoadPath> inOrder)
    {
        parts.Sort((a, b) => inOrder(a.Road.Path, b.Road.Path) is not 0 and var order ? order : a.From.CompareTo(b.From));
        Parts = [.. parts];
        var middle = Vector2.Zero;
        var arms = new List<JunctionArm>();
        foreach (var part in parts)
        {
            var path = part.Road.Path;
            middle += path.PointAt(path.Wrap((part.From + part.To) * 0.5f), 0f);
            var yields = false;
            foreach (ref readonly var link in part.Road.All)
                yields |= link.StopsLines && link.OtherFirst && link.From < part.To && link.To > part.From && Has(parts, link.Other);
            if (path.Closed || part.From > ShortestArm) arms.Add(new JunctionArm(part.Road, path.Wrap(part.From), true, yields));
            if (path.Closed || part.To < path.Length - ShortestArm) arms.Add(new JunctionArm(part.Road, path.Wrap(part.To), false, yields));
        }
        Position = middle / parts.Count;
        Arms = [.. arms];
        foreach (var arm in arms) Radius = MathF.Max(Radius, (arm.At - Position).Length + arm.Path.HalfWidth);

        static bool Has(List<Part> parts, RoadPath path)
        {
            foreach (var part in parts)
                if (part.Road.Path == path) return true;
            return false;
        }
    }

    internal Part[] Parts { get; }
    public Vector2 Position { get; }
    public float Radius { get; }
    public JunctionArm[] Arms { get; }

    /// <summary>What was chosen for it, or null.</summary>
    public LevelJunction? Settings { get; private init; }

    public LaneConnection[] Connections { get; private init; } = [];

    /// <summary>Whether a road only goes on here as another one.</summary>
    public bool IsJoint
    {
        get
        {
            foreach (var arm in Arms)
                if (arm.In.Length > 0 && ExitsOf(arm) > 1) return false;
            foreach (var arm in Arms)
                if (arm.Out.Length > 0 && Arms.Count(a => a != arm && a.In.Length > 0 && !IsBack(a, arm)) > 1) return false;
            return true;
        }
    }

    private int ExitsOf(JunctionArm arm) => Arms.Count(a => a != arm && a.Out.Length > 0 && !IsBack(arm, a));

    // The two carriageways of a road that parts lead back as well, though they leave each other at a wider angle.
    private bool IsBack(JunctionArm from, JunctionArm to)
    {
        var angle = MathF.Abs(TurnTo(from, to));
        if (angle <= CarriagewayAngle || angle > UTurnAngle || from.Out.Length > 0 || to.In.Length > 0) return angle > UTurnAngle;
        foreach (var arm in Arms)
            if (arm.In.Length > 0 && arm.Out.Length > 0 && MathF.Abs(TurnTo(from, arm)) < 1f && MathF.Abs(TurnTo(arm, to)) < 1f) return true;
        return false;
    }

    /// <summary>Whether the junction is made up of the same roads as <paramref name="other" />, though they may have changed.</summary>
    public bool IsSamePlace(RoadJunction other)
    {
        foreach (var part in Parts)
            if (!Array.Exists(other.Parts, p => p.Road.Path.SplineId == part.Road.Path.SplineId)) return false;
        return Parts.Length == other.Parts.Length;
    }

    /// <summary>The ends of a road that no other road goes on from, given the junctions along it.</summary>
    internal static JunctionArm[] LooseEnds(RoadLinks road, List<RoadJunction> junctions)
    {
        var path = road.Path;
        if (path.Closed || path.Profile.HasRails) return [];
        var ends = new List<JunctionArm>(2);
        foreach (var atStart in (ReadOnlySpan<bool>)[true, false])
            if (!junctions.Exists(j => Array.Exists(j.Parts, p => p.Road.Path == path && (atStart ? p.From <= ShortestArm : p.To >= path.Length - ShortestArm))))
                ends.Add(new JunctionArm(road, atStart ? 0f : path.Length, forward: !atStart, yields: false));
        return [.. ends];
    }

    /// <summary>The junctions along a road, from its start.</summary>
    /// <param name="linksOf">Gives the links of the other roads.</param>
    /// <param name="inOrder">Compares two roads by which one goes first.</param>
    /// <param name="settingsAt">Gives what was chosen for a junction at a place.</param>
    internal static List<RoadJunction> Along(RoadLinks road, Func<RoadPath, RoadLinks?> linksOf, Comparison<RoadPath> inOrder, Func<Vector2, LevelJunction?>? settingsAt)
    {
        var known = new Dictionary<(RoadLinks, int), (float From, float To)[]>();
        var all = new Dictionary<Guid, RoadLinks?> { [road.Path.SplineId] = road };
        var junctions = new List<RoadJunction>();
        for (var i = 0; i < road.All.Length; i++)
        {
            if (!IsMeeting(road, i)) continue;
            foreach (var (from, to) in CoresOf(road, i))
            {
                if (junctions.Exists(j => Array.Exists(j.Parts, p => p.Road == road && Overlaps(road.Path, p.From, p.To, from, to, 0.01f)))) continue;
                var junction = new RoadJunction(Gather(new Part(road, from, to)), inOrder);
                if (junction.Arms.Length < 2) continue;
                var settings = settingsAt?.Invoke(junction.Position);
                junctions.Add(new RoadJunction(junction, settings));
            }
        }
        junctions.Sort((a, b) => FromOf(a).CompareTo(FromOf(b)));
        return junctions;

        float FromOf(RoadJunction junction) => Array.Find(junction.Parts, p => p.Road == road).From;

        // All that hangs together with a part of a road.
        List<Part> Gather(Part first)
        {
            var parts = new List<Part> { first };
            for (var again = true; again;)
            {
                again = false;
                for (var p = 0; p < parts.Count && parts.Count < MostRoads; p++)
                {
                    // Those that get added can merge with it. The next round sees to what that brings in.
                    var (links, partFrom, partTo) = parts[p];
                    for (var i = 0; i < links.All.Length; i++)
                    {
                        if (!IsMeeting(links, i)) continue;
                        foreach (var (from, to) in CoresOf(links, i))
                        {
                            if (!Overlaps(links.Path, partFrom, partTo, from, to, Gap)) continue;
                            again |= Add(links, from, to);
                            if (RoadOf(links.All[i].Other) is not { } other) continue;
                            // What the other road has there.
                            var middle = links.Path.PointAt(links.Path.Wrap((from + to) * 0.5f), 0f);
                            var reach = (to - from) * 0.5f + links.Path.HalfWidth + links.Widest + other.Path.HalfWidth + other.Widest + 1f;
                            for (var n = 0; n < other.All.Length; n++)
                            {
                                if (other.All[n].Other != links.Path || !IsMeeting(other, n)) continue;
                                foreach (var core in CoresOf(other, n))
                                    if ((other.Path.PointAt(other.Path.Wrap((core.From + core.To) * 0.5f), 0f) - middle).Length < reach + (core.To - core.From) * 0.5f) again |= Add(other, core.From, core.To);
                            }
                        }
                    }
                }
            }
            // Nobody waits on a short piece in the middle of a junction.
            for (var a = 0; a < parts.Count; a++)
            for (var b = parts.Count - 1; b > a; b--)
            {
                if (parts[a].Road != parts[b].Road || !Overlaps(parts[a].Road.Path, parts[a].From, parts[a].To, parts[b].From, parts[b].To, ShortestStay)) continue;
                parts[a] = Joined(parts[a], parts[b].From, parts[b].To, ShortestStay);
                parts.RemoveAt(b);
                b = parts.Count;
            }
            return parts;

            // Takes the stretch into the part that it touches, or makes it a new one. Gives whether that changed anything.
            bool Add(RoadLinks links, float from, float to)
            {
                for (var p = 0; p < parts.Count; p++)
                {
                    var part = parts[p];
                    if (part.Road != links || !Overlaps(links.Path, part.From, part.To, from, to, Gap)) continue;
                    var wider = Joined(part, from, to, Gap);
                    if (wider == part) return false;
                    parts[p] = wider;
                    // It may now touch others of the same road.
                    for (var n = parts.Count - 1; n >= 0; n--)
                    {
                        if (n == p || parts[n].Road != links || !Overlaps(links.Path, wider.From, wider.To, parts[n].From, parts[n].To, Gap)) continue;
                        var (lost, _) = (parts[n], parts[n] = parts[^1]);
                        parts.RemoveAt(parts.Count - 1);
                        Add(links, lost.From, lost.To);
                        break;
                    }
                    return true;
                }
                parts.Add(new Part(links, from, to));
                return true;
            }
        }

        RoadLinks? RoadOf(RoadPath path) => all.TryGetValue(path.SplineId, out var links) ? links : all[path.SplineId] = linksOf(path);

        bool IsMeeting(RoadLinks links, int i) => links.All[i].Touches && !links.Path.Profile.HasRails && !links.All[i].Other.Profile.HasRails && RoadOf(links.All[i].Other) is not null;

        (float From, float To)[] CoresOf(RoadLinks links, int i) =>
            known.TryGetValue((links, i), out var core) ? core : known[(links, i)] = Cores(links, links.All[i], RoadOf(links.All[i].Other)!);
    }

    private static Part Joined(in Part part, float from, float to, float gap)
    {
        var path = part.Road.Path;
        if (path.Closed)
        {
            while (from > part.To + gap) (from, to) = (from - path.Length, to - path.Length);
            while (to < part.From - gap) (from, to) = (from + path.Length, to + path.Length);
        }
        if (from >= part.From - 1e-3f && to <= part.To + 1e-3f) return part;
        var wider = part with { From = MathF.Min(from, part.From), To = MathF.Max(to, part.To) };
        // All around a roundabout.
        return path.Closed && wider.To - wider.From > path.Length ? wider with { From = 0f, To = path.Length } : wider;
    }

    // Whether a road ends at another one, rather than going on beside it as one more road.
    private static bool EndsAt(RoadLinks road, bool atStart, RoadPath other)
    {
        if (road.Path.Closed) return false;
        var (at, outward) = road.Path.EndAt(atStart);
        if (!(atStart ? road.Start : road.Finish).Goes)
            return other.NearestRow(at, other.HalfWidth + 1.5f, out _) is >= 0 and var row && !RoadEnd.IsApart(outward, other, other.Locate(at, row - 2, row + 2));
        if (other.Closed) return false;
        foreach (var start in (ReadOnlySpan<bool>)[true, false])
        {
            var (there, back) = other.EndAt(start);
            var away = there - at;
            if (Vector2.Dot(outward, back) < 0.3f && MathF.Abs(Vector2.Dot(away, outward)) < 1.5f &&
                MathF.Abs(Vector2.PerpDot(away, outward)) < MathF.Max(road.Path.HalfWidth, other.HalfWidth) + 1f) return true;
        }
        return false;
    }

    private static bool Overlaps(RoadPath path, float from, float to, float otherFrom, float otherTo, float gap)
    {
        if (from - gap < otherTo && otherFrom - gap < to) return true;
        return path.Closed && (from - gap < otherTo + path.Length && otherFrom + path.Length - gap < to || from - gap < otherTo - path.Length && otherFrom - path.Length - gap < to);
    }

    // The stretches of a road where the other one's roadway lies on its own, or comes close enough for cars to wait.
    private static (float From, float To)[] Cores(RoadLinks road, in RoadLinks.Link link, RoadLinks other)
    {
        var path = road.Path;
        var cores = new List<(float From, float To)>();
        var (starts, ends) = (EndsAt(road, true, other.Path), EndsAt(road, false, other.Path));
        var (otherStarts, otherEnds) = (EndsAt(other, true, path), EndsAt(other, false, path));
        for (var along = link.From; ; along = MathF.Min(along + 0.5f, link.To))
        {
            var at = path.Wrap(along);
            var (left, right) = road.EdgesAt(at);
            for (var i = 0; i < 5; i++)
            {
                var point = path.PointAt(at, float.Lerp(left, right, 0.01f + 0.245f * i));
                var there = other.Path.Locate(point, link.OtherFirstRow, link.OtherLastRow);
                if (there.Beyond > 0.01f) continue;
                var here = path.PlaceAt(at, 0f);
                if (RoadLinks.AreApart(path, at, here.Height, other.Path, there.Along, there.Height)) continue;
                var across = MathF.Abs(Vector2.PerpDot(here.Direction, there.Direction));
                // Roads that lie side by side only meet where one of them ends.
                if (across < Beside && !IsNear(path, at, starts, ends) && !IsNear(other.Path, there.Along, otherStarts, otherEnds)) continue;
                var (otherLeft, otherRight) = other.EdgesAt(there.Along);
                var outside = MathF.Max(otherLeft - there.Side, there.Side - otherRight);
                if (outside >= MathF.Min(Mouth, 0.45f * link.Radius) * across - 0.1f) continue;
                if (cores.Count > 0 && along - cores[^1].To <= Gap) cores[^1] = cores[^1] with { To = along };
                else cores.Add((along, along));
                break;
            }
            if (along >= link.To) break;
        }
        if (cores.Count > 0)
        {
            // Roads that part from the same place, side by side at first, part there rather than some way on.
            if (cores[0].From is > 0f and < 20f && LeavesWith(true)) cores[0] = cores[0] with { From = 0f };
            if (cores[^1].To > path.Length - 20f && cores[^1].To < path.Length && LeavesWith(false)) cores[^1] = cores[^1] with { To = path.Length };
            return [.. cores];
        }
        // They only touch, most often with their ends.
        if (starts || ends)
        {
            var (fromStart, fromEnd) = (float.MaxValue, float.MaxValue);
            if (starts) other.Path.NearestRow(path.EndAt(true).At, 1e4f, out fromStart);
            if (ends) other.Path.NearestRow(path.EndAt(false).At, 1e4f, out fromEnd);
            if (MathF.Min(fromStart, fromEnd) <= other.Path.HalfWidth + other.Widest + 1f) return [fromStart < fromEnd ? (0f, 0f) : (path.Length, path.Length)];
        }
        foreach (var start in (ReadOnlySpan<bool>)[true, false])
        {
            if (!(start ? otherStarts : otherEnds)) continue;
            if (path.NearestRow(other.Path.EndAt(start).At, path.HalfWidth + road.Widest + 1f, out _) is not (>= 0 and var row)) continue;
            var along = path.Locate(other.Path.EndAt(start).At, row - 2, row + 2).Along;
            return [(along, along)];
        }
        return [];

        bool LeavesWith(bool atStart)
        {
            if (path.Closed || other.Path.Closed) return false;
            var (at, outward) = path.EndAt(atStart);
            foreach (var start in (ReadOnlySpan<bool>)[true, false])
            {
                var (there, back) = other.Path.EndAt(start);
                if (Vector2.Dot(outward, back) > 0.9f && MathF.Abs(Vector2.Dot(there - at, outward)) < 1.5f &&
                    MathF.Abs(Vector2.PerpDot(there - at, outward)) < path.HalfWidth + other.Path.HalfWidth + 1f) return true;
            }
            return false;
        }

        static bool IsNear(RoadPath path, float along, bool start, bool end) => start && along < 20f || end && along > path.Length - 20f;
    }

    // Between carriageways that part too, which is never quite all the way around.
    private const float UTurnAngle = 2.4f;
    private const float CarriagewayAngle = 1.9f;

    // From -π on the left to π on the right.
    private static float TurnTo(JunctionArm from, JunctionArm to) => MathF.Atan2(Vector2.PerpDot(from.Into, -to.Into), Vector2.Dot(from.Into, -to.Into));

    private RoadJunction(RoadJunction junction, LevelJunction? settings)
    {
        (Parts, Position, Radius, Arms, Settings) = (junction.Parts, junction.Position, junction.Radius, junction.Arms, settings);
        var made = new List<LaneConnection>();
        foreach (var arm in Arms) Connect(arm, made);
        FeedOthers(made);
        Connections = [.. made];
    }

    /// <summary>The turns that lead from an arm to others, the leftmost first.</summary>
    public List<(JunctionArm To, RoadTurns Turn)> TurnsOf(JunctionArm arm)
    {
        var exits = new List<(JunctionArm To, float Angle, float Place)>();
        foreach (var isStrict in (ReadOnlySpan<bool>)[true, false])
        {
            foreach (var other in Arms)
            {
                if (other.Out.Length == 0) continue;
                var angle = other == arm || IsBack(arm, other) ? -MathF.PI : TurnTo(arm, other);
                if (isStrict && !CanReach(arm, other, angle)) continue;
                // Roads that run on side by side are told apart by where they are rather than by their directions.
                var place = other.At - other.Into * 12f - arm.At;
                exits.Add((other, angle, MathF.Abs(angle) > UTurnAngle ? angle : MathF.Atan2(Vector2.PerpDot(arm.Into, place), Vector2.Dot(arm.Into, place))));
            }
            if (exits.Exists(e => MathF.Abs(e.Angle) <= UTurnAngle)) break;
            if (isStrict) exits.Clear();
        }
        exits.Sort((a, b) => a.Place.CompareTo(b.Place));
        var (ahead, least) = (-1, float.MaxValue);
        var count = exits.Count(e => MathF.Abs(e.Angle) <= UTurnAngle);
        for (var i = 0; i < exits.Count; i++)
            // Of two that go on almost the same way, the wider one is the road's continuation.
            if (MathF.Abs(exits[i].Angle) < (count == 1 ? 2f : 0.87f) && MathF.Abs(exits[i].Angle) - 0.08f * exits[i].To.Out.Length is var off && off < least) (ahead, least) = (i, off);
        return exits.Select((e, i) => (e.To, MathF.Abs(e.Angle) > UTurnAngle ? RoadTurns.UTurn : i == ahead ? RoadTurns.Through
            : ahead >= 0 ? i < ahead ? RoadTurns.Left : RoadTurns.Right : e.Angle < 0f ? RoadTurns.Left : RoadTurns.Right)).ToList();
    }

    // Whether one gets from an arm to another without going backwards or straight across to the side.
    private static bool CanReach(JunctionArm arm, JunctionArm other, float angle)
    {
        if (MathF.Abs(angle) > UTurnAngle) return true;
        var way = other.At - arm.At;
        var (onwards, aside) = (Vector2.Dot(way, arm.Into), Vector2.PerpDot(arm.Into, way));
        var most = 0.7f * MathF.Max(0f, onwards) + 0.5f * (arm.Path.HalfWidth + other.Path.HalfWidth) + 1.5f;
        const float slight = 0.87f;
        return onwards > -3f && (angle < -slight || aside > -most) && (angle > slight || aside < most);
    }

    private void Connect(JunctionArm arm, List<LaneConnection> made)
    {
        if (arm.In.Length == 0) return;
        var turns = TurnsOf(arm);
        var chosen = new HashSet<int>();
        foreach (var route in Settings?.Routes ?? [])
        {
            var from = Array.FindIndex(arm.In, port => port.Ref == route.From);
            if (from < 0 || !chosen.Add(from)) continue;
            foreach (var to in route.To)
            foreach (var exit in Arms)
            foreach (var port in exit.Out)
                if (port.Ref == to) made.Add(Curve(arm, arm.In[from], exit, port, TurnInto(exit), isChosen: true, byChange: false));
        }
        foreach (var ban in Settings?.Bans ?? [])
            if (ban.From == arm.SplineId && ban.FromForward == arm.Forward) turns.RemoveAll(t => t.To.SplineId == ban.To && t.To.Forward != ban.ToForward);

        // Bikes keep to themselves where they can.
        Lead(port => port.Lane.Kind == RoadLaneKind.Bike);
        Lead(port => port.Lane.Kind != RoadLaneKind.Bike);

        // One may choose a way that wouldn't be there by itself.
        RoadTurns TurnInto(JunctionArm exit)
        {
            foreach (var (to, turn) in turns)
                if (to == exit) return turn;
            var angle = exit == arm ? -MathF.PI : TurnTo(arm, exit);
            return MathF.Abs(angle) > UTurnAngle ? RoadTurns.UTurn : angle < -0.5f ? RoadTurns.Left : angle > 0.5f ? RoadTurns.Right : RoadTurns.Through;
        }

        void Lead(Func<LanePort, bool> isMine)
        {
            var lanes = new List<int>();
            for (var i = 0; i < arm.In.Length; i++)
                if (isMine(arm.In[i])) lanes.Add(i);
            if (lanes.Count == 0) return;
            var there = RoadTurns.None;
            var ahead = 0;
            foreach (var (to, turn) in turns)
            {
                there |= turn;
                if (turn == RoadTurns.Through) ahead = to.Out.Count(isMine);
            }
            var allowed = Allowed(arm, lanes, there, ahead);
            foreach (var (to, turn) in turns)
            {
                var from = lanes.Where((_, n) => (allowed[n] & turn) != 0).ToArray();
                // Lanes share out several roads on the same side.
                var alike = turns.FindAll(t => t.Turn == turn);
                if (alike.Count > 1 && from.Length > 1)
                {
                    var place = alike.FindIndex(t => t.To == to);
                    var first = place * from.Length / alike.Count;
                    from = from[first..Math.Max(first + 1, (place + 1) * from.Length / alike.Count)];
                }
                var into = to.Out.Where(isMine).ToArray();
                if (into.Length == 0) into = to.Out;
                for (var n = 0; n < from.Length; n++)
                {
                    if (chosen.Contains(from[n])) continue;
                    var lane = turn switch
                    {
                        RoadTurns.Through => Ahead(arm, from, into, n),
                        RoadTurns.Right => Math.Max(0, into.Length - from.Length + n),
                        _ => Math.Min(n, into.Length - 1)
                    };
                    made.Add(Curve(arm, arm.In[from[n]], to, into[lane], turn, isChosen: false, byChange: false));
                }
            }
        }
    }

    // Which turns one may take from each of the lanes.
    private static RoadTurns[] Allowed(JunctionArm arm, List<int> lanes, RoadTurns there, int ahead)
    {
        var allowed = new RoadTurns[lanes.Count];
        var usual = there == RoadTurns.UTurn ? there : there & ~RoadTurns.UTurn;
        var (left, through, right) = ((usual & RoadTurns.Left) != 0, (usual & RoadTurns.Through) != 0, (usual & RoadTurns.Right) != 0);
        for (var n = 0; n < allowed.Length; n++)
        {
            var isFirst = n == 0;
            var isLast = n == allowed.Length - 1;
            if (through)
            {
                allowed[n] = RoadTurns.Through | (isFirst && left ? RoadTurns.Left : 0) | (isLast && right ? RoadTurns.Right : 0);
                // More lanes than there are ahead: the outer ones only turn.
                var spare = allowed.Length - ahead;
                if (allowed.Length > 1 && spare > 0 && (isFirst && left || isLast && right && (spare > 1 || !left))) allowed[n] &= ~RoadTurns.Through;
            }
            else if (left && right) allowed[n] = allowed.Length == 1 ? usual : n < allowed.Length / 2 ? RoadTurns.Left : RoadTurns.Right;
            else allowed[n] = usual;

            if (arm.In[lanes[n]].Lane.Turns is not RoadTurns.None and var turns)
            {
                // What a lane was made for may not be there, such as a slight left where the road bends.
                if ((turns & there) != 0) allowed[n] = turns & there;
                else if (through) allowed[n] = RoadTurns.Through;
            }
        }
        return allowed;
    }

    // The lane ahead that's reached with the least shift to the side, with the other lanes beside it.
    private static int Ahead(JunctionArm arm, int[] from, LanePort[] into, int n)
    {
        var right = new Vector2(-arm.Into.Y, arm.Into.X);
        var (best, least) = (0, float.MaxValue);
        var spare = into.Length - from.Length;
        for (var shift = Math.Min(0, spare); shift <= Math.Max(0, spare); shift++)
        {
            var off = 0f;
            for (var i = 0; i < from.Length; i++)
                if (i + shift is >= 0 and var to && to < into.Length) off += MathF.Abs(Vector2.Dot(into[to].At - arm.In[from[i]].At, right));
            if (off < least - 0.05f) (best, least) = (shift, off);
        }
        return Math.Clamp(n + best, 0, into.Length - 1);
    }

    // A lane that begins here is reached from the one beside it.
    private void FeedOthers(List<LaneConnection> made)
    {
        foreach (var arm in Arms)
        {
            var fed = Array.ConvertAll(arm.Out, port => made.FindIndex(c => c.To.Ref == port.Ref));
            for (var i = 0; i < fed.Length; i++)
            {
                if (fed[i] >= 0) continue;
                var (from, away) = (-1, int.MaxValue);
                for (var n = 0; n < fed.Length; n++)
                    if (fed[n] >= 0 && Math.Abs(n - i) < away && !made[fed[n]].ByChange && (arm.Out[n].Lane.Kind == RoadLaneKind.Bike) == (arm.Out[i].Lane.Kind == RoadLaneKind.Bike))
                        (from, away) = (fed[n], Math.Abs(n - i));
                if (from < 0 || made[from].IsChosen) continue;
                var beside = made[from];
                var start = Array.Find(Arms, a => Array.Exists(a.In, p => p.Ref == beside.From.Ref))!;
                made.Add(Curve(start, beside.From, arm, arm.Out[i], beside.Turn, isChosen: false, byChange: true));
            }
        }
    }

    private static LaneConnection Curve(JunctionArm from, in LanePort a, JunctionArm to, in LanePort b, RoadTurns turn, bool isChosen, bool byChange)
    {
        var (p, q) = Handles(a.At, from.Into, b.At, -to.Into);
        return new LaneConnection(a, b, turn, a.At, p, q, b.At, isChosen, byChange);
    }

    /// <summary>The inner points of a curve that leaves one point and comes to another in given directions, as near to an arc as it can be.</summary>
    public static (Vector2 B, Vector2 C) Handles(Vector2 from, Vector2 into, Vector2 to, Vector2 outOf)
    {
        var turn = MathF.Acos(Math.Clamp(Vector2.Dot(into, outOf), -1f, 1f));
        var reach = (to - from).Length * (turn < 0.05f ? 1f / 3f : 4f / 3f * MathF.Tan(turn * 0.25f) / (2f * MathF.Sin(MathF.Max(0.05f, turn * 0.5f))));
        return (from + into * reach, to - outOf * reach);
    }
}
