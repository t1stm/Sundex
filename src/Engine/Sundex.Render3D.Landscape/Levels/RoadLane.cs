using System.Globalization;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>What a lane is for.</summary>
public enum RoadLaneKind : byte
{
    Car = 0,
    Bus = 1,
    Bike = 2,
    Parking = 3,

    /// <summary>A hatched strip that nobody drives on.</summary>
    Median = 4,

    /// <summary>The paved strip beside the lanes of a motorway, for stopping in an emergency.</summary>
    Emergency = 5
}

/// <summary>Which way a lane runs, against the way its road was drawn.</summary>
public enum RoadLaneDirection : byte
{
    Forward = 0,
    Backward = 1,
    Both = 2
}

/// <summary>Where one may go from the end of a lane. None leaves it to the junction.</summary>
[Flags]
public enum RoadTurns : byte
{
    None = 0,
    Left = 1,
    Through = 2,
    Right = 4,
    UTurn = 8
}

/// <summary>What's painted between two lanes.</summary>
public enum RoadLine : byte
{
    /// <summary>Follows from the two lanes.</summary>
    Auto = 0,
    None = 1,
    Dashed = 2,
    Solid = 3,
    Double = 4
}

/// <summary>One lane of a road, from left to right along it.</summary>
/// <param name="Line">What's painted between it and the lane to its right.</param>
public readonly record struct RoadLane(
    RoadLaneKind Kind,
    RoadLaneDirection Direction,
    float Width = RoadLane.UsualWidth,
    RoadTurns Turns = RoadTurns.None,
    RoadLine Line = RoadLine.Auto)
{
    public const float UsualWidth = 3.25f;
    public const float MinWidth = 0.5f;
    public const float MaxWidth = 12f;

    public bool IsDriven => Kind <= RoadLaneKind.Bike;

    /// <summary>Whether one drives on it along the road (or against it).</summary>
    public bool Runs(bool forward) => IsDriven && Direction != (forward ? RoadLaneDirection.Backward : RoadLaneDirection.Forward);

    /// <summary>The width that a lane of this kind usually has.</summary>
    public static float WidthOf(RoadLaneKind kind) => kind switch
    {
        RoadLaneKind.Bike => 1.5f,
        RoadLaneKind.Parking => 2.2f,
        RoadLaneKind.Median => 1.5f,
        RoadLaneKind.Emergency => 2.5f,
        _ => UsualWidth
    };
}

/// <summary>A lane of a road, counted from the left as the road was drawn.</summary>
public readonly record struct LanePlace(Guid Road, int Lane);

/// <summary>Works on the lanes of a road.</summary>
public static class RoadLanes
{
    /// <summary>A road can't have more lanes than this.</summary>
    public const int Most = 16;

    /// <summary>
    ///     Car lanes that share the road evenly, those that run against it on its left. A single one runs both ways, unless
    ///     the road is <paramref name="oneWay" />.
    /// </summary>
    public static RoadLane[] Even(int count, bool oneWay = false, float width = RoadLane.UsualWidth)
    {
        count = Math.Clamp(count, 1, Most);
        var lanes = new RoadLane[count];
        for (var i = 0; i < count; i++)
            lanes[i] = new RoadLane(RoadLaneKind.Car, oneWay ? RoadLaneDirection.Forward
                : count == 1 ? RoadLaneDirection.Both : i < count / 2 ? RoadLaneDirection.Backward : RoadLaneDirection.Forward, width);
        return lanes;
    }

    public static float WidthOf(IReadOnlyList<RoadLane> lanes)
    {
        var width = 0f;
        for (var i = 0; i < lanes.Count; i++) width += lanes[i].Width;
        return width;
    }

    /// <summary>The same lanes on a road that's drawn the other way.</summary>
    public static RoadLane[] Turned(IReadOnlyList<RoadLane> lanes)
    {
        var turned = new RoadLane[lanes.Count];
        for (var i = 0; i < turned.Length; i++)
        {
            var from = turned.Length - 1 - i;
            turned[i] = lanes[from] with { Direction = Opposite(lanes[from].Direction), Line = from > 0 ? lanes[from - 1].Line : RoadLine.Auto };
        }
        return turned;
    }

    public static RoadLaneDirection Opposite(RoadLaneDirection direction) => direction switch
    {
        RoadLaneDirection.Forward => RoadLaneDirection.Backward,
        RoadLaneDirection.Backward => RoadLaneDirection.Forward,
        _ => direction
    };

    /// <summary>Whether all that's driven on runs along the road (or against it).</summary>
    public static bool IsOneWay(IReadOnlyList<RoadLane> lanes, out bool forward)
    {
        var (along, against) = (false, false);
        for (var i = 0; i < lanes.Count; i++)
        {
            along |= lanes[i].Kind != RoadLaneKind.Bike && lanes[i].Runs(true);
            against |= lanes[i].Kind != RoadLaneKind.Bike && lanes[i].Runs(false);
        }
        forward = along;
        return along != against;
    }

    /// <summary>What's painted right of lane <paramref name="index" />, with <see cref="RoadLine.Auto" /> resolved.</summary>
    public static RoadLine LineAfter(IReadOnlyList<RoadLane> lanes, int index)
    {
        if (index < 0 || index >= lanes.Count - 1) return RoadLine.None;
        var (left, right) = (lanes[index], lanes[index + 1]);
        if (left.Line != RoadLine.Auto) return left.Line;
        if (left.Kind != right.Kind || !left.IsDriven) return left.Kind == RoadLaneKind.Parking && right.Kind == RoadLaneKind.Parking ? RoadLine.None : RoadLine.Solid;
        if (left.Direction == right.Direction || left.Direction == RoadLaneDirection.Both || right.Direction == RoadLaneDirection.Both) return RoadLine.Dashed;
        var (along, against) = (0, 0);
        for (var i = 0; i < lanes.Count; i++)
        {
            if (lanes[i].Kind is not (RoadLaneKind.Car or RoadLaneKind.Bus)) continue;
            if (lanes[i].Direction == RoadLaneDirection.Forward) along++;
            else if (lanes[i].Direction == RoadLaneDirection.Backward) against++;
        }
        return along > 1 && against > 1 ? RoadLine.Double : along > 1 || against > 1 ? RoadLine.Solid : RoadLine.Dashed;
    }

    /// <summary>A lane as levels hold it, such as <c>backward 3.5 left through</c>. What's usual is left out.</summary>
    internal static string Write(in RoadLane lane)
    {
        var text = lane.Direction.ToString().ToLowerInvariant();
        if (lane.Kind != RoadLaneKind.Car) text += " " + lane.Kind.ToString().ToLowerInvariant();
        text += string.Create(CultureInfo.InvariantCulture, $" {lane.Width:0.###}");
        foreach (var turn in (ReadOnlySpan<RoadTurns>)[RoadTurns.Left, RoadTurns.Through, RoadTurns.Right, RoadTurns.UTurn])
            if ((lane.Turns & turn) != 0) text += " " + turn.ToString().ToLowerInvariant();
        if (lane.Line != RoadLine.Auto) text += $" {lane.Line.ToString().ToLowerInvariant()}-line";
        return text;
    }

    internal static RoadLane Read(string text, string owner)
    {
        var lane = new RoadLane(RoadLaneKind.Car, RoadLaneDirection.Forward);
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var width) && float.IsFinite(width))
                lane = lane with { Width = Math.Clamp(width, RoadLane.MinWidth, RoadLane.MaxWidth) };
            else if (word.EndsWith("-line", StringComparison.Ordinal) && Is(word[..^5], out RoadLine line)) lane = lane with { Line = line };
            else if (Is(word, out RoadLaneDirection direction)) lane = lane with { Direction = direction };
            else if (Is(word, out RoadLaneKind kind)) lane = lane with { Kind = kind };
            else if (Is(word, out RoadTurns turn)) lane = lane with { Turns = lane.Turns | turn };
            else throw new InvalidDataException($"{owner} has a lane with an unknown '{word}'.");
        }
        return lane;

        static bool Is<T>(string word, out T value) where T : struct, Enum =>
            Enum.TryParse(word, ignoreCase: true, out value) && Enum.IsDefined(value) && !char.IsAsciiDigit(word[0]);
    }

    /// <summary>The lanes of a road from before they had directions, which look the same.</summary>
    internal static RoadLane[] FromCount(int count, RoadLine centre)
    {
        var lanes = Even(count);
        for (var i = 0; i < lanes.Length - 1; i++) lanes[i] = lanes[i] with { Line = i == lanes.Length / 2 - 1 && lanes.Length % 2 == 0 ? centre : RoadLine.Dashed };
        return lanes;
    }
}
