using DotRecast.Detour;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Navigation;

/// <summary>Walkable surface area classifications baked into navmesh polygons.</summary>
public enum NavArea : byte
{
    Unwalkable = 0,
    Ground = 1,
    Road = 2,
    Wade = 3,
    Swim = 4,
    Jump = 5,
    Ladder = 6
}

/// <summary>Polygon capability flags queried by <see cref="NavQueryFilter" />.</summary>
[Flags]
public enum NavPolyFlags : ushort
{
    None = 0,
    Walk = 1 << 0,
    Swim = 1 << 1,
    Jump = 1 << 2,
    Disabled = 1 << 4,
    All = 0xFFFF
}

/// <summary>Recast/Detour voxelization and agent parameters aligned to Sundex's 32×32 m <c>LevelChunk</c> grid.</summary>
public sealed record NavBakeSettings
{
    public float CellSize { get; init; } = 0.25f;
    public float CellHeight { get; init; } = 0.20f;
    public float AgentRadius { get; init; } = 0.40f;
    public float AgentHeight { get; init; } = 1.80f;
    public float MaxSlopeDegrees { get; init; } = 45f;
    public float MaxClimb { get; init; } = 0.50f;

    /// <summary>Extra border voxels around each 32×32 m tile so cross-chunk portals stitch cleanly.</summary>
    public int BorderVoxels { get; init; } = 4;

    public float RegionMinArea { get; init; } = 8f;
    public float RegionMergeArea { get; init; } = 20f;
    public float EdgeMaxLen { get; init; } = 12f;
    public float EdgeMaxError { get; init; } = 1.3f;
    public int MaxVertsPerPoly { get; init; } = 6;
    public float DetailSampleDist { get; init; } = 6f;
    public float DetailSampleMaxError { get; init; } = 1f;

    /// <summary>Minimum tree trunk radius (meters) baked as a solid cylindrical obstacle.</summary>
    public float MinTrunkObstacleRadius { get; init; } = 0.15f;

    /// <summary>Maximum water depth (meters) classified as <see cref="NavArea.Wade" />.</summary>
    public float ShallowWaterDepth { get; init; } = 0.35f;

    /// <summary>When true, deeper water becomes <see cref="NavArea.Swim" />; otherwise it is unwalkable.</summary>
    public bool AllowSwimArea { get; init; }

    public int TileVoxels => Math.Max(16, (int)MathF.Round(LevelChunk.Side / CellSize));
    public int WalkableRadiusVoxels => (int)MathF.Ceiling(AgentRadius / CellSize);
    public int WalkableHeightVoxels => (int)MathF.Ceiling(AgentHeight / CellHeight);
    public int WalkableClimbVoxels => (int)MathF.Floor(MaxClimb / CellHeight);
    public int TotalBorderVoxels => Math.Max(BorderVoxels, WalkableRadiusVoxels + 3);
}

/// <summary>Per-area traversal cost and capability filter for navigation queries.</summary>
public sealed class NavQueryFilter
{
    private readonly float[] _costs = new float[64];
    private DtQueryDefaultFilter _inner;

    public NavQueryFilter(
        NavPolyFlags includeFlags = NavPolyFlags.Walk | NavPolyFlags.Jump,
        NavPolyFlags excludeFlags = NavPolyFlags.Disabled)
    {
        Array.Fill(_costs, 1f);
        _costs[(int)NavArea.Ground] = 1.0f;
        _costs[(int)NavArea.Road] = 0.60f;
        _costs[(int)NavArea.Wade] = 2.5f;
        _costs[(int)NavArea.Swim] = 4.0f;
        _costs[(int)NavArea.Jump] = 1.5f;
        _costs[(int)NavArea.Ladder] = 1.8f;
        _inner = new DtQueryDefaultFilter((int)includeFlags, (int)excludeFlags, _costs);
    }

    public static NavQueryFilter Default { get; } = new();

    public void SetAreaCost(NavArea area, float cost)
    {
        _costs[(int)area] = MathF.Max(0.01f, cost);
        _inner = new DtQueryDefaultFilter(_inner.GetIncludeFlags(), _inner.GetExcludeFlags(), _costs);
    }

    public float GetAreaCost(NavArea area) => _costs[(int)area];

    public NavPolyFlags IncludeFlags
    {
        get => (NavPolyFlags)_inner.GetIncludeFlags();
        set => _inner.SetIncludeFlags((int)value);
    }

    public NavPolyFlags ExcludeFlags
    {
        get => (NavPolyFlags)_inner.GetExcludeFlags();
        set => _inner.SetExcludeFlags((int)value);
    }

    internal IDtQueryFilter Inner => _inner;
}

/// <summary>A dynamic runtime obstacle (cylinder or oriented box) carved into overlapping navmesh tiles.</summary>
public readonly record struct NavDynamicObstacle(
    int Id,
    bool IsBox,
    Vector3 Center,
    Vector3 HalfExtents,
    float Radius,
    float Height,
    float YawRadians)
{
    public (Vector2 MinXZ, Vector2 MaxXZ) WorldBoundsXZ()
    {
        if (!IsBox)
            return (new Vector2(Center.X - Radius, Center.Z - Radius), new Vector2(Center.X + Radius, Center.Z + Radius));
        var c = MathF.Abs(MathF.Cos(YawRadians));
        var s = MathF.Abs(MathF.Sin(YawRadians));
        var rx = HalfExtents.X * c + HalfExtents.Z * s;
        var rz = HalfExtents.X * s + HalfExtents.Z * c;
        return (new Vector2(Center.X - rx, Center.Z - rz), new Vector2(Center.X + rx, Center.Z + rz));
    }
}

/// <summary>Walkable polygon triangles, edges, and off-mesh links for <c>DebugDraw3D</c> visualization.</summary>
public sealed class NavDebugGeometry
{
    public List<(Vector3 A, Vector3 B, Vector3 C, NavArea Area)> Triangles { get; } = [];
    public List<(Vector3 A, Vector3 B)> Edges { get; } = [];
    public List<(Vector3 Start, Vector3 End, bool Bidirectional)> OffMeshLinks { get; } = [];

    public void Clear()
    {
        Triangles.Clear();
        Edges.Clear();
        OffMeshLinks.Clear();
    }
}
