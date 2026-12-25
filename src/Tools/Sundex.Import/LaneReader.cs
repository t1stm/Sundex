using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>Reads the lanes of OpenStreetMap's roads.</summary>
// ponytail: for traffic on the right. Elsewhere the lanes against a road's direction are on the wrong side of it.
internal sealed class LaneReader
{
    private readonly Dictionary<Vector2, List<(MapWay Way, bool AtEnd)>> _ends = [];
    // Roads can only be joined when they share their lanes.
    private readonly Dictionary<string, RoadLane[]> _known = [];

    public LaneReader(List<MapWay> ways)
    {
        foreach (var way in ways)
        {
            if (way["highway"] is null || way.Points.Count < 2) continue;
            Add(way.Points[0], (way, false));
            Add(way.Points[^1], (way, true));
        }

        void Add(Vector2 at, (MapWay, bool) end)
        {
            if (!_ends.TryGetValue(at, out var there)) _ends[at] = there = [];
            there.Add(end);
        }
    }

    /// <param name="usual">How many lanes the road has when the map doesn't say.</param>
    /// <param name="laneWidth">How wide each one is then.</param>
    public RoadLane[] Read(MapWay way, bool oneWay, int usual, float laneWidth)
    {
        var total = Count(way["lanes"]);
        var lanes = new List<RoadLane>();
        if (oneWay)
        {
            var turns = way["turn:lanes"] ?? way["turn:lanes:forward"];
            AddWay(total ?? Listed(turns) ?? usual, RoadLaneDirection.Forward, turns, way["bus:lanes"] ?? way["psv:lanes"] ?? way["bus:lanes:forward"],
                Count(way["lanes:psv"]) ?? Count(way["lanes:bus"]) ?? 0);
        }
        else
        {
            var forward = Count(way["lanes:forward"]) ?? Listed(way["turn:lanes:forward"]);
            var backward = Count(way["lanes:backward"]) ?? Listed(way["turn:lanes:backward"]);
            var middle = Count(way["lanes:both_ways"]) ?? 0;
            var all = total ?? (forward + backward + middle ?? Math.Max(usual, (forward ?? backward ?? 0) + 1));
            var rest = all - middle - (forward ?? 0) - (backward ?? 0);
            if (forward is null && backward is null)
            {
                (forward, backward) = (rest / 2, rest / 2);
                rest %= 2;
            }
            else if (forward is null) (forward, rest) = (Math.Max(0, rest), 0);
            else if (backward is null) (backward, rest) = (Math.Max(0, rest), 0);
            if (forward + backward == 0) lanes.Add(new RoadLane(RoadLaneKind.Car, RoadLaneDirection.Both, laneWidth));
            else
            {
                // One that changes its direction, or that nobody gave one.
                for (; rest > 0; rest--)
                    if (LeadsOnBackward(way)) backward++;
                    else forward++;
                AddWay(backward.Value, RoadLaneDirection.Backward, way["turn:lanes:backward"], way["bus:lanes:backward"] ?? way["psv:lanes:backward"], Count(way["lanes:psv:backward"]) ?? Count(way["lanes:bus:backward"]) ?? 0);
                for (var i = 0; i < middle; i++) lanes.Add(new RoadLane(RoadLaneKind.Car, RoadLaneDirection.Both, laneWidth, RoadTurns.Left));
                AddWay(forward.Value, RoadLaneDirection.Forward, way["turn:lanes:forward"], way["bus:lanes:forward"] ?? way["psv:lanes:forward"], Count(way["lanes:psv:forward"]) ?? Count(way["lanes:bus:forward"]) ?? 0);
            }
        }
        AddBeside("cycleway", value => value is "lane" or "track;lane", RoadLaneKind.Bike);
        AddBeside("parking", value => value is "lane", RoadLaneKind.Parking);
        AddEmergency();
        if (lanes.Count > RoadLanes.Most) lanes.RemoveRange(RoadLanes.Most, lanes.Count - RoadLanes.Most);

        var key = string.Join('|', lanes);
        return _known.TryGetValue(key, out var known) ? known : _known[key] = [.. lanes];

        void AddWay(int count, RoadLaneDirection direction, string? turns, string? buses, int busCount)
        {
            var turnOf = turns?.Split('|');
            var busOf = buses?.Split('|');
            var first = lanes.Count;
            for (var i = 0; i < count; i++)
            {
                var isBus = busOf is not null ? busOf.Length == count && busOf[i] is "designated" or "yes" && busOf.Contains("") | busOf.Contains("no") : i >= count - busCount && busCount < count;
                lanes.Add(new RoadLane(isBus ? RoadLaneKind.Bus : RoadLaneKind.Car, direction, laneWidth, turnOf?.Length == count ? Turns(turnOf[i]) : RoadTurns.None));
            }
            // They're listed from left to right as one drives there.
            if (direction == RoadLaneDirection.Backward) lanes.Reverse(first, count);
        }

        // Motorways have one unless the map says that they don't, which it seldom does.
        void AddEmergency()
        {
            var side = way["shoulder"];
            var (left, right) = (side is "left" or "both" || way["shoulder:left"] == "yes" || side == "yes" && !oneWay,
                side is "right" or "both" or "yes" || way["shoulder:right"] == "yes" || way["highway"] == "motorway" && side is null && way["shoulder:right"] is null);
            if (Array.IndexOf(["motorway", "trunk"], way["highway"]) < 0) return;
            var width = RoadLane.WidthOf(RoadLaneKind.Emergency);
            if (right && lanes.Count < RoadLanes.Most) lanes.Add(new RoadLane(RoadLaneKind.Emergency, RoadLaneDirection.Forward, width));
            if (left && lanes.Count < RoadLanes.Most) lanes.Insert(0, new RoadLane(RoadLaneKind.Emergency, oneWay ? RoadLaneDirection.Forward : RoadLaneDirection.Backward, width));
        }

        void AddBeside(string tag, Func<string?, bool> isLane, RoadLaneKind kind)
        {
            var both = isLane(way[tag + ":both"]) || isLane(way[tag]);
            if (both || isLane(way[tag + ":right"])) lanes.Add(new RoadLane(kind, RoadLaneDirection.Forward, RoadLane.WidthOf(kind)));
            if ((both && !oneWay || isLane(way[tag + ":left"]) || isLane(way[tag + ":both"])) && lanes.Count < RoadLanes.Most)
                lanes.Insert(0, new RoadLane(kind, oneWay ? RoadLaneDirection.Forward : RoadLaneDirection.Backward, RoadLane.WidthOf(kind)));
        }
    }

    /// <summary>Whether the lanes look the same from both ends of the road.</summary>
    public static bool IsEven(IReadOnlyList<RoadLane> lanes) => RoadLanes.Turned(lanes).AsSpan().SequenceEqual([.. lanes]);

    // Whether the road that this one goes on as has more lanes against this one's direction than along it.
    private bool LeadsOnBackward(MapWay way)
    {
        var (along, against) = (0, 0);
        foreach (var atEnd in (ReadOnlySpan<bool>)[false, true])
            foreach (var (other, otherAtEnd) in _ends.GetValueOrDefault(way.Points[atEnd ? ^1 : 0], []))
            {
                if (other == way || other["highway"] != way["highway"]) continue;
                var (forward, backward) = other["oneway"] == "yes" ? (Count(other["lanes"]) ?? 0, 0) : (Count(other["lanes:forward"]) ?? 0, Count(other["lanes:backward"]) ?? 0);
                if (otherAtEnd == atEnd) (forward, backward) = (backward, forward);
                (along, against) = (Math.Max(along, forward), Math.Max(against, backward));
            }
        return against > along;
    }

    private static int? Count(string? value) => int.TryParse(value, CultureInfo.InvariantCulture, out var count) && count is >= 0 and <= 10 ? count : null;

    private static int? Listed(string? value) => value?.Split('|').Length is <= 10 and var count ? count : null;

    private static RoadTurns Turns(string value)
    {
        var turns = RoadTurns.None;
        foreach (var turn in value.Split(';'))
            turns |= turn switch
            {
                "left" or "sharp_left" or "slight_left" => RoadTurns.Left,
                "through" => RoadTurns.Through,
                "right" or "sharp_right" or "slight_right" => RoadTurns.Right,
                "reverse" => RoadTurns.UTurn,
                _ => RoadTurns.None
            };
        return turns;
    }
}
