using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>A paving that comes with the engine.</summary>
public enum RoadTexture : byte
{
    Asphalt = 0,
    Concrete = 1,
    Cobblestone = 2,
    Slabs = 3,
    Bricks = 4,
    Gravel = 5
}

/// <summary>What a part of a road is paved with: one of the engine's textures, or a textured material of the level.</summary>
public readonly record struct RoadSurface(RoadTexture Texture, byte? MaterialId = null);

/// <summary>Something placed on a road.</summary>
public enum RoadDetailKind : byte
{
    Pothole = 0,
    Patch = 1,
    Cracks = 2,
    Stain = 3,
    Manhole = 4,
    Drain = 5,
    Crosswalk = 6
}

/// <summary>
///     A pothole, a crosswalk or another <see cref="RoadDetailKind" /> on a road, <see cref="Along" /> metres from its
///     start and <see cref="Side" /> metres right of its middle.
/// </summary>
// ponytail: placed by distance from the road's start, so lengthening the road before a detail moves it along. Keep the
// segment and the place in it instead if that gets in the way.
public readonly record struct RoadDetail(
    Guid Id,
    RoadDetailKind Kind,
    float Along,
    float Side,
    float Size,
    float Depth = 0f,
    float Rotation = 0f,
    float Stretch = 1f,
    bool Scattered = false)
{
    /// <summary>A detail of <paramref name="kind" /> at its usual size.</summary>
    public static RoadDetail Create(RoadDetailKind kind, float along, float side) => new(Guid.NewGuid(), kind, along, side, kind switch
    {
        RoadDetailKind.Pothole => 0.45f,
        RoadDetailKind.Patch => 0.9f,
        RoadDetailKind.Cracks => 1.8f,
        RoadDetailKind.Stain => 0.6f,
        RoadDetailKind.Manhole => 0.4f,
        RoadDetailKind.Drain => 0.32f,
        _ => 1.8f
    }, kind == RoadDetailKind.Pothole ? 0.08f : 0f);

    /// <summary>How far from its middle a detail reaches along the road, in metres, whichever way it's turned.</summary>
    internal float Reach => Size * MathF.Max(1f, Stretch) * (Kind is RoadDetailKind.Patch or RoadDetailKind.Drain ? 1.5f : 1.3f)
                            + (Kind == RoadDetailKind.Crosswalk ? 2f : 0f);
}

/// <summary>
///     Other sidewalks from <see cref="From" /> to <see cref="To" /> metres along a road: a width of 0 leaves the sidewalk
///     out there, null keeps the road's own.
/// </summary>
public readonly record struct RoadStretch(float From, float To, float? LeftSidewalk, float? RightSidewalk);

/// <summary>
///     Where a road leaves the ground, from <see cref="From" /> to <see cref="To" /> metres along it: a deck on piers with
///     railings. It runs at the height of the road's points, and the ground under it stays as it is. One that goes on as another
///     road's reaches past the end of this one.
/// </summary>
public readonly record struct RoadBridge(float From, float To, BridgeStyle Style = BridgeStyle.Modern);

/// <summary>How a <see cref="RoadBridge" /> is built.</summary>
public enum BridgeStyle
{
    /// <summary>A concrete deck on piers, with steel railings.</summary>
    Modern,

    /// <summary>Stone arches with a parapet. It has a single arch where another road runs under it.</summary>
    Stone,

    /// <summary>A deck and railings of wood on trestles.</summary>
    Wood
}

/// <summary>What a <see cref="LevelSpline" /> is built as when it's a paved road rather than paint on the ground.</summary>
public sealed record RoadProfile
{
    public const float CurbWidth = 0.15f;

    /// <summary>How far the shoulder or the widest sidewalk reaches from the edge of the roadway.</summary>
    public float WidestSide
    {
        get
        {
            var sidewalk = MathF.Max(LeftSidewalk, RightSidewalk);
            foreach (var stretch in Stretches)
                sidewalk = MathF.Max(sidewalk, MathF.Max(stretch.LeftSidewalk ?? 0f, stretch.RightSidewalk ?? 0f));
            if (Bridges.Count > 0) sidewalk = MathF.Max(sidewalk, BridgeSidewalk);
            return MathF.Max(Shoulder, sidewalk > 0f ? sidewalk + CurbWidth : 0f);
        }
    }

    /// <summary>How far above the graded ground the edge of the road lies.</summary>
    public const float Lift = 0.03f;

    /// <summary>How far below the road the ground is dug out, so that potholes and distant terrain stay below it.</summary>
    public const float BedDepth = 0.35f;

    /// <summary>How thick the deck of a bridge is, from the edge of the roadway down.</summary>
    public const float DeckDepth = 1f;

    /// <summary>A bridge has a sidewalk at least this wide on both sides, for its railings to stand on.</summary>
    public const float BridgeSidewalk = 0.75f;

    public RoadSurface Surface { get; init; } = new(RoadTexture.Asphalt);
    public RoadSurface SidewalkSurface { get; init; } = new(RoadTexture.Slabs);
    public RoadSurface CurbSurface { get; init; } = new(RoadTexture.Concrete);

    /// <summary>
    ///     From left to right along the road, up to <see cref="RoadLanes.Most" />. They share the width of its spline in
    ///     proportion to their own.
    /// </summary>
    public IReadOnlyList<RoadLane> Lanes { get; init; } = TwoLanes;

    private static readonly RoadLane[] TwoLanes = RoadLanes.Even(2);
    private static readonly RoadLane[] OneLane = RoadLanes.Even(1);

    /// <summary>
    ///     How far right of its spline the middle of the roadway is, in metres. Lanes can be added on one side with it while
    ///     the others stay where they are.
    /// </summary>
    public float Offset { get; init; }

    /// <summary>
    ///     The lane of another road that this one's lanes go on as at its start: the first of them, as counted on that road.
    ///     Null leaves it to the roads.
    /// </summary>
    public LanePlace? StartOn { get; init; }

    /// <summary>As <see cref="StartOn" />, at the road's end.</summary>
    public LanePlace? FinishOn { get; init; }

    /// <summary>Whether there's paint between the lanes, before junctions and on lanes for buses and bikes.</summary>
    public bool LaneLines { get; init; } = true;

    public bool EdgeLines { get; init; } = true;
    public bool YellowCentreLine { get; init; }

    /// <summary>Widths of the sidewalks without their curb, in metres; 0 for none.</summary>
    public float LeftSidewalk { get; init; }

    public float RightSidewalk { get; init; }
    public float CurbHeight { get; init; } = 0.14f;

    /// <summary>Width of the gravel beside the road where it has no sidewalk, in metres.</summary>
    public float Shoulder { get; init; } = 0.6f;

    /// <summary>How old the road looks: 0 is new, 1 is badly cracked with most of its paint gone.</summary>
    public float Wear { get; init; } = 0.35f;

    /// <summary>How far apart the rails of a tram track are, in metres; 0 for a road without rails.</summary>
    public float RailGauge { get; init; }

    public bool HasRails => RailGauge > 0f;

    public IReadOnlyList<RoadDetail> Details { get; init; } = [];
    public IReadOnlyList<RoadStretch> Stretches { get; init; } = [];
    public IReadOnlyList<RoadBridge> Bridges { get; init; } = [];

    /// <summary>A two-lane road between fields.</summary>
    public static RoadProfile Country { get; } = new();

    /// <summary>A street with a sidewalk on each side.</summary>
    public static RoadProfile Street { get; } = new() { LeftSidewalk = 2f, RightSidewalk = 2f, EdgeLines = false, Wear = 0.25f };

    /// <summary>A narrow gravel track.</summary>
    public static RoadProfile Track { get; } = new()
    {
        Surface = new RoadSurface(RoadTexture.Gravel), Lanes = OneLane, LaneLines = false, EdgeLines = false, Wear = 0.6f
    };

    /// <summary>A tram track on ballast. Where it runs along a street, its rails lie in the street.</summary>
    public static RoadProfile Tram { get; } = new()
    {
        Surface = new RoadSurface(RoadTexture.Gravel), Lanes = OneLane, LaneLines = false, EdgeLines = false, Shoulder = 0.3f, Wear = 0.4f,
        RailGauge = 1.435f
    };

    /// <summary>Whether two roads of the same width need the ground under them shaped the same.</summary>
    public static bool ShareGround(RoadProfile? a, RoadProfile? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.LeftSidewalk != b.LeftSidewalk || a.RightSidewalk != b.RightSidewalk ||
            a.CurbHeight != b.CurbHeight || a.Shoulder != b.Shoulder || a.HasRails != b.HasRails ||
            a.Offset != b.Offset || a.StartOn != b.StartOn || a.FinishOn != b.FinishOn || !a.Stretches.SequenceEqual(b.Stretches) ||
            !a.Bridges.SequenceEqual(b.Bridges)) return false;
        // Curbs are lower at crosswalks.
        var (i, j) = (0, 0);
        while (true)
        {
            while (i < a.Details.Count && a.Details[i].Kind != RoadDetailKind.Crosswalk) i++;
            while (j < b.Details.Count && b.Details[j].Kind != RoadDetailKind.Crosswalk) j++;
            if (i == a.Details.Count || j == b.Details.Count) return i == a.Details.Count && j == b.Details.Count;
            if (a.Details[i].Along != b.Details[j].Along || a.Details[i].Size != b.Details[j].Size) return false;
            i++;
            j++;
        }
    }

    /// <summary>The road with the engine's own paving wherever it was paved with material <paramref name="id" />.</summary>
    public RoadProfile WithoutMaterial(byte id)
    {
        if (Surface.MaterialId != id && SidewalkSurface.MaterialId != id && CurbSurface.MaterialId != id) return this;
        return this with { Surface = Own(Surface), SidewalkSurface = Own(SidewalkSurface), CurbSurface = Own(CurbSurface) };

        RoadSurface Own(RoadSurface surface) => surface.MaterialId == id ? surface with { MaterialId = null } : surface;
    }

    /// <summary>Width of the sidewalk on the right (or left) of the road <paramref name="along" /> metres from its start.</summary>
    public float SidewalkAt(bool right, float along)
    {
        const float taper = 1.5f;
        var width = MathF.Max(0f, right ? RightSidewalk : LeftSidewalk);
        for (var i = 0; i < Stretches.Count; i++)
        {
            var stretch = Stretches[i];
            if ((right ? stretch.RightSidewalk : stretch.LeftSidewalk) is not { } other) continue;
            var inside = MathF.Min(along - stretch.From, stretch.To - along) / taper + 0.5f;
            width = float.Lerp(width, MathF.Max(0f, other), Smooth(inside));
        }
        // It's there in full where the bridge begins.
        if (Bridges.Count > 0 && width < BridgeSidewalk)
            width = float.Lerp(width, BridgeSidewalk, Smooth(1f + InsideBridge(along) / (taper * 2f)));
        return width;
    }

    /// <summary>The bridge that the road is on <paramref name="along" /> metres from its start.</summary>
    public RoadBridge? BridgeAt(float along)
    {
        for (var i = 0; i < Bridges.Count; i++)
            if (along >= Bridges[i].From && along <= Bridges[i].To) return Bridges[i];
        return null;
    }

    /// <summary>How far inside a bridge a place along the road is, or below 0 how far the nearest one is.</summary>
    public float InsideBridge(float along)
    {
        var inside = float.MinValue;
        for (var i = 0; i < Bridges.Count; i++) inside = MathF.Max(inside, MathF.Min(along - Bridges[i].From, Bridges[i].To - along));
        return inside;
    }

    /// <summary>
    ///     Height of the curb above the road's edge <paramref name="along" /> metres from its start: lower at crosswalks and
    ///     where the sidewalk narrows to nothing.
    /// </summary>
    public float CurbAt(bool right, float along)
    {
        var height = MathF.Max(0f, CurbHeight);
        for (var i = 0; i < Details.Count; i++)
        {
            var detail = Details[i];
            if (detail.Kind != RoadDetailKind.Crosswalk) continue;
            height = float.Lerp(MathF.Min(height, 0.02f), height, Smooth((MathF.Abs(along - detail.Along) - detail.Size) / 1.2f));
        }
        return height * Math.Clamp(SidewalkAt(right, along) / 0.5f, 0f, 1f);
    }

    internal static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
