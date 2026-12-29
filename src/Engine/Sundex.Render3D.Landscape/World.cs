using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Buildings;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;
using Sundex.Render3D.Landscape.Water;
using Sundex.Render3D;

namespace Sundex.Render3D.Landscape;

/// <summary>What covers a patch of ground. Later passes read it to place grass, trees and rocks.</summary>
public enum SurfaceType : byte
{
    Grass,
    Dirt,
    Stone,
    Tree
}

/// <summary>
///     The ground at a point, for footsteps and friction: the material that covers most of it there (painted, or the
///     built-in one the generator puts there), its footstep tag and roughness, how much snow lies on it, and its normal.
/// </summary>
public readonly record struct SurfaceSample(byte MaterialId, string FootstepTag, float Roughness, float SnowWeight, Vector3 Normal);

/// <summary>A tree's species. Its order matches <see cref="Levels.Level.TreeBark" />.</summary>
public enum TreeKind : byte
{
    Oak,
    Birch,
    Spruce
}

/// <summary>A tree's trunk for collision: where it meets the ground, its approximate radius and height in metres.</summary>
public readonly record struct TreeTrunkInfo(Vector3 Position, float Radius, float Height, TreeKind Species);

/// <summary>Precipitation weather mode. Auto triggers snowfall in winter and stays clear in summer.</summary>
public enum WeatherMode : byte
{
    Auto,
    Clear,
    LightSnow,
    HeavySnow,
    LightRain,
    HeavyRain
}

/// <summary>One tree: where its trunk meets the ground, its unique seed, turn, size, stand coverage, snag flag, and normalized age.</summary>
internal readonly record struct Tree(Vector3 Position, TreeSpecies Species, uint Seed, float Yaw, float Scale,
    float StandCoverage, bool IsSnag, float Age);

/// <summary>One 32×32 m logical square of the infinite world: cached height bounds and deterministic trees.</summary>
internal sealed class Chunk(Vector2i coord, long revision = 0)
{
    public Vector2i Coord { get; } = coord;
    public long Revision { get; } = revision;
    public Vector3 Origin => new(Coord.X * World.ChunkSize, 0f, Coord.Y * World.ChunkSize);
    public List<Tree> Trees { get; } = [];
    public float MinHeight { get; set; }
    public float MaxHeight { get; set; }
    internal long LastUsedStamp;
}

/// <summary>
///     Infinite deterministic procedural countryside with rolling hills, broad valleys, alpine mountain ridges,
///     and an on-demand thread-safe LRU chunk cache. Analytic math matches <c>Assets/Shaders/world_terrain.slang</c>
///     bit-for-bit across all positive and negative coordinates.
/// </summary>
public sealed class World
{
    public const float ChunkSize = 32f;
    public const float HeightStep = 1f;
    public const float TrunkSink = 0.3f;

    /// <summary>Side of the cells that each hold at most one tree.</summary>
    private const float TreeSpacing = 4f;
    // Keep the age distribution in sync with distant_tree_scatter.slang.
    private const float SaplingChance = 0.09f;
    private const float SnagChance = 0.02f;
    private const float EmergentChance = 0.06f;
    private const float SaplingScale = 0.54f;
    private const float SnagScale = 0.72f;
    private const float EmergentScale = 1.40f;

    /// <summary>Chance that a cell on <see cref="SurfaceType.Tree" /> ground grows a tree.</summary>
    private const float TreeDensity = 0.85f;

    private const int MaxCachedChunks = 3072;
    private const int PruneTargetChunks = 2048;

    private readonly ConcurrentDictionary<(Vector2i Coord, bool ForestEdges), Chunk> _chunkCache = new();
    private long _accessClock;
    private int _pruning;
    private long _placementGeneration;
    private long _levelGeneration;
    private long _valleyBaselineRevision = -1;
    private float _season = Seasons.Summer;
    private readonly Dictionary<Vector2i, float> _valleyBaselines = [];
    private Level? _level;

    /// <summary>Continuous wrapping season scalar in [0, 4): 0 = Winter, 1 = Spring, 2 = Summer, 3 = Autumn.</summary>
    public float Season
    {
        get => _season;
        set => _season = Seasons.Wrap(value);
    }

    /// <summary>Active precipitation weather preset (defaults to <see cref="WeatherMode.Auto" />).</summary>
    public WeatherMode Weather { get; set; } = WeatherMode.Auto;

    /// <summary>Foliage shading features that grass and trees draw with.</summary>
    public VegetationFeatures Vegetation { get; set; } = VegetationFeatures.All;

    /// <summary>How many of the 16 nested near-field grass sub-patches are drawn. Fewer means sparser near grass, down to none.</summary>
    public int GrassDetailRanks { get; set; } = 16;

    public TreeDetail TreeDetail { get; set; } = TreeDetail.High;

    /// <summary>Whether the ground, walls and other objects with a height texture show their relief close to the camera.</summary>
    public bool SurfaceRelief { get; set; } = true;

    /// <summary>
    ///     How far from the camera trees are full models, in meters, 150 to 475. They turn into impostors over the last
    ///     64 m.
    /// </summary>
    public float NearTreeDistance
    {
        get;
        set => field = Math.Clamp(value, 150f, GpuTrees.MaxStreamRadiusMeters);
    } = GpuTrees.MaxStreamRadiusMeters;

    /// <summary>
    ///     How far from the camera ray-traced bounced light sees trees in full detail, in meters, up to 120; farther ones
    ///     have coarse crowns. The point and spot lights' shadows always see full detail.
    /// </summary>
    public float RtTreeDetailDistance { get; set; } = GpuTrees.DefaultRtFullDetailRadiusMeters;

    /// <summary>Distance in metres where the farthest distant trees have faded out.</summary>
    public float ForestHorizon { get; set; } = 3820f;

    /// <summary>Scale on the number of falling leaves and of rain or snow particles, 0 to 1.</summary>
    public float FallingLeafAmount { get; set; } = 1f;
    public float PrecipitationAmount { get; set; } = 1f;

    /// <summary>Resolves the effective precipitation type and normalized intensity [0..1] for the current weather and season.</summary>
    public (bool IsRain, float Intensity) ResolveWeather() => Weather switch
    {
        WeatherMode.Clear => (false, 0f),
        WeatherMode.LightSnow => (false, 0.50f),
        WeatherMode.HeavySnow => (false, 1.00f),
        WeatherMode.LightRain => (true, 0.52f),
        WeatherMode.HeavyRain => (true, 1.00f),
        _ => Seasons.SnowWeight(_season) is var snowW && snowW > 0.15f
            ? (false, Math.Clamp((snowW - 0.15f) / 0.85f * 0.72f, 0f, 0.72f))
            : (false, 0f)
    };

    internal PlacementRequest ActivePlacement { get; private set; }
    internal PlacementRequest? PendingPlacement { get; private set; }
    public VistaFeatures FrameFeatures { get; private set; }

    public void BeginVistaFrame(VistaFeatures requested, Vector3 cameraPosition)
    {
        if (ViewIndex == 0) Level?.ComposeAround(cameraPosition.Xz);
        else Level?.ComposeForSecondView(cameraPosition.Xz);
        var features = requested & VistaFeatures.Placement;
        if (features != (PendingPlacement ?? ActivePlacement).Features)
        {
            PendingPlacement?.Cancel();
            PendingPlacement = features == ActivePlacement.Features
                ? null : new PlacementRequest(features, ++_placementGeneration);
        }

        if (PendingPlacement is { } pending)
        {
            var treesReady = GpuTrees?.StagePlacement(pending, cameraPosition.Xz) ?? true;
            var windReady = WindField?.StagePlacement(pending, cameraPosition.Xz) ?? true;
            if (treesReady && windReady
                && (GpuGrass?.PlacementReady(pending, cameraPosition) ?? true)
                && (ChunkProxies?.PlacementReady(pending) ?? true))
            {
                ActivePlacement.Cancel();
                GpuTrees?.PublishPlacement(pending);
                WindField?.PublishPlacement(pending);
                ActivePlacement = pending;
                PendingPlacement = null;
            }
        }

        FrameFeatures = (requested & ~VistaFeatures.Placement) | ActivePlacement.Features;
    }

    internal bool Accepts(PlacementRequest request) =>
        request.Generation == ActivePlacement.Generation || request.Generation == PendingPlacement?.Generation;

    public float ValleyBaselineAt(Vector2 position)
    {
        var rev = LevelRevision;
        if (_valleyBaselineRevision != rev)
        {
            _valleyBaselines.Clear();
            _valleyBaselineRevision = rev;
        }
        const float regionSize = 768f;
        var region = position / regionSize;
        var cell = new Vector2i((int)MathF.Floor(region.X), (int)MathF.Floor(region.Y));
        var blend = region - new Vector2(cell.X, cell.Y);
        var x = SmoothStep(0f, 1f, blend.X);
        var z = SmoothStep(0f, 1f, blend.Y);
        return float.Lerp(
            float.Lerp(Baseline(cell), Baseline(cell + Vector2i.UnitX), x),
            float.Lerp(Baseline(cell + Vector2i.UnitY), Baseline(cell + Vector2i.One), x), z);

        float Baseline(Vector2i coord)
        {
            if (_valleyBaselines.TryGetValue(coord, out var cached)) return cached;
            Span<float> samples = stackalloc float[25];
            for (var j = 0; j < 5; j++)
            for (var i = 0; i < 5; i++)
            {
                // Without the splines, whose ground may not be composed yet.
                var at = new Vector2(coord.X + (i - 2) * 0.25f, coord.Y + (j - 2) * 0.25f) * regionSize;
                if (Level is { } level) at = level.ClampWorldForVoid(at.X, at.Y);
                samples[j * 5 + i] = HeightWithoutSplines(at.X, at.Y);
            }
            samples.Sort();
            if (_valleyBaselines.Count >= 128) _valleyBaselines.Clear();
            return _valleyBaselines[coord] = samples[5];
        }
    }

    public World(int seed, VistaFeatures initialFeatures = VistaFeatures.None)
    {
        Seed = seed;
        ActivePlacement = new PlacementRequest(initialFeatures & VistaFeatures.Placement, 0);
        FrameFeatures = initialFeatures;
        Roads = new RoadNetwork(HeightWithoutSplines);
        SpawnPosition = FindScenicSpawn();
    }

    public World(Level level, VistaFeatures initialFeatures = VistaFeatures.All)
    {
        ArgumentNullException.ThrowIfNull(level);
        _level = level;
        Roads = new RoadNetwork(HeightWithoutSplines);
        Roads.Sync(level);
        level.SyncSplines();
        Seed = level.Seed;
        Season = level.Environment.Season;
        Weather = level.Environment.Weather;
        ActivePlacement = new PlacementRequest(initialFeatures & VistaFeatures.Placement, 0);
        FrameFeatures = initialFeatures;
        SpawnPosition = level.Spawn.Position;
    }

    public int Seed { get; private set; }

    /// <summary>1 for the world of a <see cref="Levels.LevelView" />, which draws a level that another world draws too.</summary>
    internal int ViewIndex { get; init; }

    /// <summary>Scenic meadow spawn location overlooking rolling forested hills and distant mountain ridges.</summary>
    public Vector2 SpawnPosition { get; private set; }

    /// <summary>Active editable level, or null for pure procedural Forest.</summary>
    public Level? Level => Volatile.Read(ref _level);

    /// <summary>Height clamping and frustum/sun-march ceiling range for this world.</summary>
    public LevelHeightRange TerrainHeightRange => Level?.HeightRange ?? new LevelHeightRange();

    /// <summary>Monotonic revision of the active level (0 when no level is attached).</summary>
    public long LevelRevision => Level?.Revision ?? 0L;

    /// <summary>Monotonic counter incremented whenever a different level is loaded or switched.</summary>
    public long LevelGeneration => Volatile.Read(ref _levelGeneration);

    /// <summary>The level's <see cref="Levels.Level.TreeLine" />.</summary>
    public float TreeLine => Level?.TreeLine ?? Levels.Level.DefaultTreeLine;

    /// <summary>The level's <see cref="Levels.Level.SnowLine" />.</summary>
    public float SnowLine => Level?.SnowLine ?? Levels.Level.DefaultSnowLine;

    /// <summary>Bit 0 = flat base generator, bit 1 = void outside fixed bounds, bit 2 = measured ground, bit 3 = ground edits/paint.</summary>
    public uint LevelFlags
    {
        get
        {
            var lvl = Level;
            if (lvl is null) return 0u;
            uint flags = 0u;
            if (lvl.Generator == LevelGenerator.Flat) flags |= 1u;
            if (lvl.IsVoidOutside) flags |= 2u;
            if (lvl.Ground is not null) flags |= 4u;
            if (lvl.HasGroundEdits) flags |= 8u;
            return flags;
        }
    }

    /// <summary>World-space XZ bounds (minX, minZ, maxX, maxZ) for void clamping, or huge values when unbounded.</summary>
    public Vector4 LevelWorldBounds
    {
        get
        {
            var lvl = Level;
            if (lvl?.Bounds is not { } b || lvl.Outside != LevelOutside.Void)
                return new Vector4(-1e9f, -1e9f, 1e9f, 1e9f);
            var min = b.MinWorld;
            var max = b.MaxWorld;
            return new Vector4(min.X, min.Y, max.X, max.Y);
        }
    }

    /// <summary>Neighborhood revision covering the 3×3 chunk stencil plus global level/material changes.</summary>
    public long GetNeighborhoodRevision(Vector2i coord) => Level?.GetNeighborhoodRevision(coord) ?? 0L;

    public bool IsChunkOutsideVoid(Vector2i coord) => Level?.IsChunkOutsideVoid(coord) ?? false;

    public bool IsOutsideVoid(float x, float z) => Level?.IsOutsideVoid(x, z) ?? false;

    /// <summary>Switches the active level live without restarting, resetting all caches and stateful GPU systems.</summary>
    public void SetLevel(Level? level)
    {
        PendingPlacement?.Cancel();
        PendingPlacement = null;
        ActivePlacement.Cancel();
        ActivePlacement = new PlacementRequest(ActivePlacement.Features, ++_placementGeneration);

        Volatile.Write(ref _level, level);
        Roads.Sync(level);
        level?.SyncSplines();
        if (level is not null)
        {
            Seed = level.Seed;
            SpawnPosition = level.Spawn.Position;
            Season = level.Environment.Season;
            Weather = level.Environment.Weather;
        }
        else
        {
            SpawnPosition = FindScenicSpawn();
        }

        _chunkCache.Clear();
        _valleyBaselines.Clear();
        _valleyBaselineRevision = -1;
        Interlocked.Increment(ref _levelGeneration);

        GpuTerrain?.ResetForLevelSwitch();
        WindField?.ResetForLevelSwitch();
        TurbulenceField?.ResetForLevelSwitch();
        GpuTrees?.ResetForLevelSwitch();
        GpuDistantTrees?.ResetForLevelSwitch();
        GpuGrass?.ResetForLevelSwitch();
        ChunkProxies?.ResetForLevelSwitch();
        GpuPrecipitation?.ResetForLevelSwitch();
        GpuFallingLeaves?.ResetForLevelSwitch();
        GpuWater?.ResetForLevelSwitch();
        GpuRoads?.ResetForLevelSwitch();
        GpuBuildings?.ResetForLevelSwitch();
    }

    /// <summary>Number of 32×32 m chunks currently resident in the CPU LRU cache.</summary>
    public int CachedChunkCount => _chunkCache.Count;

    /// <summary>GPU nested clipmap terrain + 8-level toroidal height/splat clipmap producer.</summary>
    public GpuTerrain? GpuTerrain { get; private set; }

    /// <summary>Decoupled 256×256 cascaded wind &amp; ground-interaction field.</summary>
    public WindField? WindField { get; private set; }

    /// <summary>Live toroidal 64×16×64 3D airflow &amp; turbulence volume around the camera.</summary>
    public TurbulenceField? TurbulenceField { get; private set; }

    /// <summary>Streaming per-frame full-3D GPU tree generator (0 .. ~520 m).</summary>
    public GpuTrees? GpuTrees { get; private set; }

    /// <summary>GPU procedural distant tree impostors (~430 m .. 3.8 km).</summary>
    public GpuDistantTrees? GpuDistantTrees { get; private set; }

    /// <summary>Rolling-window mesh-shader grass with a distance-faded proxy handoff.</summary>
    public GpuGrass? GpuGrass { get; private set; }

    /// <summary>Streaming mid-distance chunk aggregate grass proxy system (76 .. 320 m).</summary>
    public ChunkProxySystem? ChunkProxies { get; private set; }

    /// <summary>Stateful GPU rain &amp; snow precipitation coupled to <see cref="TurbulenceField" />.</summary>
    public GpuPrecipitation? GpuPrecipitation { get; private set; }

    /// <summary>Stateful GPU autumn falling leaves &amp; ground leaf-piles coupled to <see cref="TurbulenceField" />.</summary>
    public GpuFallingLeaves? GpuFallingLeaves { get; private set; }

    /// <summary>GPU water surface renderer (lakes, polygons, spline rivers, oceans, ripples, underwater post-process).</summary>
    public GpuWater? GpuWater { get; private set; }

    /// <summary>The level's paved roads and sidewalks.</summary>
    public GpuRoads? GpuRoads { get; private set; }

    /// <summary>The blocks on the level's plots.</summary>
    public GpuBuildings? GpuBuildings { get; private set; }

    /// <summary>Returns the cached logical chunk at <paramref name="coord" />, generating its trees &amp; bounds on demand.</summary>
    internal Chunk GetChunk(Vector2i coord, VistaFeatures features = VistaFeatures.None)
    {
        var edges = features.HasFlag(VistaFeatures.ForestEdges);
        var key = (coord, edges);
        var expectedRev = GetNeighborhoodRevision(coord);
        var stamp = Interlocked.Increment(ref _accessClock);
        if (_chunkCache.TryGetValue(key, out var existing) && existing.Revision == expectedRev)
        {
            Volatile.Write(ref existing.LastUsedStamp, stamp);
            return existing;
        }

        // Loop at most twice if a concurrent edit lands mid-generation so stale chunks are never inserted into cache.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var revBefore = GetNeighborhoodRevision(coord);
            var created = GenerateChunk(coord, stamp, edges, revBefore);
            var revAfter = GetNeighborhoodRevision(coord);
            if (revAfter != revBefore) continue;

            var chunk = _chunkCache.AddOrUpdate(
                key,
                created,
                (_, current) => current.Revision >= created.Revision ? current : created);
            Volatile.Write(ref chunk.LastUsedStamp, stamp);

            if (_chunkCache.Count > MaxCachedChunks)
                TryPruneChunkCache();

            return chunk;
        }

        return GenerateChunk(coord, stamp, edges, GetNeighborhoodRevision(coord));
    }

    /// <summary>Fast O(1) height bounds estimate for a 32×32 m chunk without spawning its trees or composing its splines.</summary>
    /// <param name="isFinal">Whether they stay the same until the ground changes. Not while the chunk's splines aren't composed.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public (float MinHeight, float MaxHeight) EstimateChunkHeightBounds(Vector2i coord, out bool isFinal)
    {
        var ox = coord.X * ChunkSize;
        var oz = coord.Y * ChunkSize;
        var h0 = EvalBaseHeight(ox, oz);
        var h1 = EvalBaseHeight(ox + ChunkSize, oz);
        var h2 = EvalBaseHeight(ox, oz + ChunkSize);
        var h3 = EvalBaseHeight(ox + ChunkSize, oz + ChunkSize);
        var hc = EvalBaseHeight(ox + ChunkSize * 0.5f, oz + ChunkSize * 0.5f);
        var minH = MathF.Min(MathF.Min(MathF.Min(h0, h1), MathF.Min(h2, h3)), hc) - 6f;
        var maxH = MathF.Max(MathF.Max(MathF.Max(h0, h1), MathF.Max(h2, h3)), hc) + 6f;
        var loaded = Level?.TryGetLoadedChunk(coord);
        isFinal = loaded is not null || Level?.Stamps.At(coord) is null;
        if ((loaded ?? Level?.TryGetChunkUnder(coord)) is { HasHeightEdits: true } edited)
        {
            minH += MathF.Min(0f, edited.MinHeightDelta);
            maxH += MathF.Max(0f, edited.MaxHeightDelta);
        }
        return (minH, maxH);
    }

    /// <summary>The level's paved roads.</summary>
    public RoadNetwork Roads { get; }

    /// <summary>
    ///     Exact height of the ground, on the 1 m grid triangles matching GPU Level 0 terrain, or of the paved road over it.
    /// </summary>
    /// <remarks>Bridges don't count, since what lies under them is there too.</remarks>
    public float HeightAt(float x, float z) => Roads.Raise(x, z, TerrainHeightAt(x, z));

    /// <summary>As <see cref="HeightAt(float, float)" />, or the surface of a bridge there that's no higher than <paramref name="below" />.</summary>
    public float HeightAt(float x, float z, float below) => Roads.Raise(x, z, TerrainHeightAt(x, z), below);

    /// <summary>
    ///     About the height that <see cref="HeightAt(float, float, float)" /> gives, without waiting for anything: where splines aren't
    ///     composed yet it's the ground without them, and roads that aren't built are left out.
    /// </summary>
    public float HeightNow(float x, float z, float below)
    {
        var (cx, cz) = (LevelChunk.FloorDiv32((int)MathF.Floor(x)), LevelChunk.FloorDiv32((int)MathF.Floor(z)));
        var (toX, toZ) = (LevelChunk.FloorDiv32((int)MathF.Floor(x) + 1), LevelChunk.FloorDiv32((int)MathF.Floor(z) + 1));
        var isThere = true;
        if (Level is { Stamps.Count: > 0 } level)
            for (var j = cz; j <= toZ; j++)
            for (var i = cx; i <= toX; i++)
                isThere &= level.TryGetLoadedChunk(new Vector2i(i, j)) is not null || level.Stamps.At(new Vector2i(i, j)) is null;
        return Roads.Raise(x, z, isThere ? EvalHeight(x, z) : HeightWithoutSplines(x, z), below, waits: false);
    }

    private float TerrainHeightAt(float x, float z)
    {
        var gx = MathF.Floor(x);
        var gz = MathF.Floor(z);
        int ix = (int)gx, iz = (int)gz;
        float fx = x - gx, fz = z - gz;

        var ha = EvalHeight(ix, iz);
        var hb = EvalHeight(ix + 1, iz);
        var hc = EvalHeight(ix, iz + 1);
        var hd = EvalHeight(ix + 1, iz + 1);
        // Matches GpuTerrain's b-c quad diagonal split.
        return fx + fz < 1f
            ? ha + (hb - ha) * fx + (hc - ha) * fz
            : hd + (hc - hd) * (1f - fx) + (hb - hd) * (1f - fz);
    }

    /// <summary>Smooth analytic terrain normal at world (x, z).</summary>
    public Vector3 NormalAt(float x, float z) => EvalNormal(x, z, HeightStep);

    /// <summary>Deterministic surface classification at world (x, z).</summary>
    public SurfaceType SurfaceAt(float x, float z)
    {
        var h = EvalHeight(x, z);
        var ny = EvalNormal(x, z, HeightStep).Y;
        return Classify(x, z, h, ny);
    }

    /// <summary>The ground at world (x, z). See <see cref="SurfaceSample" />.</summary>
    public SurfaceSample QuerySurface(float x, float z)
    {
        var id = SurfaceAt(x, z) switch
        {
            SurfaceType.Dirt => SurfaceMaterialTable.BuiltInDirt,
            SurfaceType.Stone => SurfaceMaterialTable.BuiltInStone,
            SurfaceType.Tree => SurfaceMaterialTable.BuiltInForestFloor,
            _ => SurfaceMaterialTable.BuiltInGrass
        };
        var level = Level;
        if (Roads.Find(x, z, out _, out var side) is { } road)
        {
            // ponytail: a road tilts little, so it counts as level ground.
            var surface = MathF.Abs(side) > road.Path.HalfWidth && road.Path.Profile.LeftSidewalk + road.Path.Profile.RightSidewalk > 0f
                ? road.Path.Profile.SidewalkSurface : road.Path.Profile.Surface;
            var paving = surface.MaterialId is { } custom ? level?.Materials[custom] : null;
            return new SurfaceSample(paving?.Id ?? SurfaceMaterialTable.BuiltInStone,
                paving?.EffectiveFootstepTag ?? (surface.Texture == RoadTexture.Gravel ? "dirt" : "stone"),
                paving?.Roughness ?? 0.85f, 0f, Vector3.UnitY);
        }
        if (level is not null)
        {
            var (matA, matB, blendB, cover) =
                LevelChunk.UnpackSurface(level.SampleSurfacePackedGrid((int)MathF.Round(x), (int)MathF.Round(z)));
            if (cover >= 128) id = blendB >= 128 ? matB : matA;
        }

        var material = (level?.Materials ?? BuiltInMaterials)[id] ?? BuiltInMaterials[SurfaceMaterialTable.BuiltInGrass]!;
        // ponytail: snow is the season's snow weight times the material's response, not the shader's slope-aware cover.
        var snow = Math.Clamp(Seasons.SnowWeight(_season) * material.Snow, 0f, 1f);
        return new SurfaceSample(id, material.EffectiveFootstepTag, material.Roughness, snow, NormalAt(x, z));
    }

    /// <summary>Zero-allocation hydrology query at world (x, z), supporting lakes, polygons, spline rivers, and oceans.</summary>
    public WaterSample QueryWater(float x, float z) => QueryWaterWithBody(x, z, out _);

    /// <summary>The height of the ground as it would be if nothing were stamped along splines.</summary>
    public float HeightWithoutSplines(float x, float z)
    {
        var (gx, gz) = ((int)MathF.Round(x), (int)MathF.Round(z));
        var under = Level?.TryGetChunkUnder(new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz)));
        return EvalBaseHeight(gx, gz) + (under?.GetHeightDelta(LevelChunk.Mod32(gx), LevelChunk.Mod32(gz)) ?? 0f);
    }

    internal WaterSample QueryWaterWithBody(float x, float z, out LevelWaterBody? body)
    {
        body = null;
        var lvl = Level;
        if (lvl is null || lvl.WaterBodies.Count == 0)
            return default;
        if (lvl.IsOutsideVoid(x, z))
            return default;

        var index = lvl.GetWaterIndex();
        if (!index.HasAny || !index.TrySampleSurface(x, z, out var surfaceY, out var flow, out var id, out body))
            return default;

        var terrainY = HeightAt(x, z);
        var depth = surfaceY - terrainY;
        if (depth <= 0f)
        {
            body = null;
            return default;
        }
        return new WaterSample(true, surfaceY, depth, flow, id);
    }

    /// <summary>Returns true and sets <paramref name="waterY" /> when world (x, z) lies inside an active water body above terrain.</summary>
    public bool TryGetWaterHeight(float x, float z, out float waterY)
    {
        var sample = QueryWater(x, z);
        if (sample.InWater)
        {
            waterY = sample.SurfaceY;
            return true;
        }
        waterY = 0f;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsUnderwaterForVegetation(float x, float z, float terrainHeight)
    {
        var lvl = Level;
        if (lvl is null || lvl.WaterBodies.Count == 0) return false;
        var index = lvl.GetWaterIndex();
        if (!index.HasAny || !index.TrySampleSurface(x, z, out var surfaceY, out _, out _, out _)
                          || surfaceY - terrainHeight <= -0.5f) return false;
        // The same as worldWaterKeepsBare in world_terrain.slang.
        var reach = 0.65f * Noise(x / 11f, z / 11f, 701) + 0.35f * Noise(x / 2.5f, z / 2.5f, 702);
        return surfaceY - terrainHeight > 0.65f * reach - 0.5f;
    }

    /// <summary>
    ///     Adds the trunks of every tree standing in the rectangle from <paramref name="minXZ" /> to
    ///     <paramref name="maxXZ" /> to <paramref name="results" />, as the trees currently drawn place them.
    /// </summary>
    public void QueryTreeTrunks(Vector2 minXZ, Vector2 maxXZ, List<TreeTrunkInfo> results)
    {
        var features = ActivePlacement.Features;
        var cx0 = (int)MathF.Floor(minXZ.X / ChunkSize);
        var cz0 = (int)MathF.Floor(minXZ.Y / ChunkSize);
        var cx1 = (int)MathF.Floor(maxXZ.X / ChunkSize);
        var cz1 = (int)MathF.Floor(maxXZ.Y / ChunkSize);
        for (var cz = cz0; cz <= cz1; cz++)
        for (var cx = cx0; cx <= cx1; cx++)
        {
            foreach (var tree in GetChunk(new Vector2i(cx, cz), features).Trees)
            {
                var p = tree.Position;
                if (p.X < minXZ.X || p.X > maxXZ.X || p.Z < minXZ.Y || p.Z > maxXZ.Y) continue;
                // ponytail: species-average trunk size scaled per tree; the baked variants vary their height a little.
                var height = tree.Species.Height * tree.Scale;
                var kind = (TreeKind)Math.Max(0, Array.IndexOf(TreeSpecies.All, tree.Species));
                results.Add(new TreeTrunkInfo(p, height * tree.Species.Ratio, height, kind));
            }
        }
    }

    private static readonly SurfaceMaterialTable BuiltInMaterials = new();

    /// <summary>How tall grass grows at world (x, z), as <see cref="SurfaceMaterial.GrassHeight" /> of what's painted there.</summary>
    internal float GrassHeightAt(float x, float z)
    {
        if (Level is not { } level) return 1f;
        var materials = level.Materials;
        var wild = materials[SurfaceMaterialTable.BuiltInGrass]?.GrassHeight ?? 1f;
        var packed = level.SampleSurfacePackedGrid((int)MathF.Round(x), (int)MathF.Round(z));
        if (packed == 0u) return wild;
        var (a, b, blend, cover) = LevelChunk.UnpackSurface(packed);
        var painted = float.Lerp(materials[a]?.GrassHeight ?? 1f, materials[b]?.GrassHeight ?? 1f, blend / 255f);
        return float.Lerp(wild, painted, cover / 255f);
    }

    /// <summary>Feathered grass allowance [0..1] at world (x, z) matching <c>terrain_clipmap.slang</c>.</summary>
    public float GrassDensityAt(float x, float z)
    {
        if (Level?.IsVegetationExcluded(x, z) == true) return 0f;
        if (IsUnderwaterForVegetation(x, z, EvalHeight(x, z))) return 0f;
        const float r = 0.9f;
        var c = RawGrassDensity(x, z, SurfaceAt(x, z));
        var n0 = RawGrassDensity(x - r, z, SurfaceAt(x - r, z));
        var n1 = RawGrassDensity(x + r, z, SurfaceAt(x + r, z));
        var n2 = RawGrassDensity(x, z - r, SurfaceAt(x, z - r));
        var n3 = RawGrassDensity(x, z + r, SurfaceAt(x, z + r));
        var blurred = c * 0.36f + (n0 + n1 + n2 + n3) * 0.16f;
        return c <= 0f ? MathF.Max(0f, (blurred - 0.20f) * 1.15f) : blurred;
    }

    /// <summary>Full RGBA grass splat sample (R=density, G=height, B=lushness, A=biome tag) matching GPU clipmap.</summary>
    public Vector4 GrassSplatAt(float x, float z, VistaFeatures features = VistaFeatures.None)
    {
        var excluded = Level?.IsVegetationExcluded(x, z) == true || IsUnderwaterForVegetation(x, z, EvalHeight(x, z));
        var surface = SurfaceAt(x, z);
        var geological = (features & VistaFeatures.GeologicalMaterials) != 0;
        var density = excluded || geological ? 0f : GrassDensityAt(x, z);
        float heightMul;
        float biome;
        switch (surface)
        {
            case SurfaceType.Grass:
                heightMul = 0.62f + 0.38f * Fbm(x / 14f, z / 14f, 3, 7);
                biome = 1.0f;
                break;
            case SurfaceType.Tree:
                heightMul = 0.56f + 0.40f * Fbm(x / 11f, z / 11f, 3, 9);
                biome = 0.55f;
                break;
            case SurfaceType.Dirt:
                heightMul = 0.25f;
                biome = 0.25f;
                break;
            default: // Stone
                heightMul = 0.20f;
                biome = 0.0f;
                break;
        }
        if (excluded) heightMul = 0f;
        var tint = Fbm(x / 26f, z / 26f, 3, 10);
        if ((features & VistaFeatures.Placement) != 0)
        {
            var vista = VistaSurfaceAt(x, z, features);
            density = excluded ? 0f : VistaGrassDensity(density, vista, geological);
            if (geological)
            {
                tint = float.Lerp(tint, vista.Z, 0.67f);
                heightMul = excluded ? 0f : float.Lerp(0.62f, 1.0f, tint);
                if (biome < 0.55f) biome = 1.0f;
            }
            if ((features & VistaFeatures.ForestEdges) != 0)
                biome = float.Lerp(1.0f, 0.55f, vista.W);
        }
        return new Vector4(density, heightMul, tint, biome);
    }

    /// <summary>
    ///     Height before any level chunk deltas: 0 for Flat, otherwise the Forest terrain with the level's
    ///     <see cref="Levels.Level.Ground" /> over it.
    /// </summary>
    public float EvalBaseHeight(float x, float z) => EvalBaseHeight(Level, x, z);

    // The same as evalBaseWorldHeight in world_terrain.slang.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float EvalBaseHeight(Level? lvl, float x, float z)
    {
        if (lvl is { Generator: LevelGenerator.Flat })
            return 0f;
        if (lvl?.Ground is not { } ground)
            return EvalForestHeight(x, z);

        var weight = ground.WeightAt(x, z);
        if (weight <= 0f) return EvalForestHeight(x, z) + ground.Lift;
        var h = ground.HeightAt(x, z, out var slope);
        // The bumps between the samples, larger where it's steep.
        h += (Fbm(x / 46f, z / 46f, 4, 14) - 0.5f) * float.Lerp(1.2f, 16f, SmoothStep(0.15f, 0.9f, slope));
        return weight >= 1f ? h : float.Lerp(EvalForestHeight(x, z) + ground.Lift, h, weight);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float EvalForestHeight(float x, float z)
    {
        var hills = (Fbm(x / 190f, z / 190f, 5, 0) - 0.5f) * 52f;
        var valley = (Fbm(x / 1600f, z / 1600f, 3, 4) - 0.48f) * 105f;

        var mtnMask = SmoothStep(0.45f, 0.78f, Fbm(x / 2500f, z / 2500f, 3, 5));
        var r1 = 1f - MathF.Abs(Noise(x / 920f, z / 920f, 96) * 2f - 1f);
        var r2 = 1f - MathF.Abs(Noise(x / 440f, z / 440f, 97) * 2f - 1f);
        var r3 = 1f - MathF.Abs(Noise(x / 200f, z / 200f, 98) * 2f - 1f);
        var ridge = r1 * r1 * 0.58f + r2 * r2 * 0.29f + r3 * r3 * 0.13f;
        var mountains = mtnMask * ridge * 250f;

        return hills + valley + mountains;
    }

    /// <summary>Infinite macro-landform + rolling rural countryside heightfield (metres), including active level edits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float EvalHeight(float x, float z)
    {
        var lvl = Level;
        if (lvl is null)
            return EvalForestHeight(x, z);

        var p = lvl.IsVoidOutside ? lvl.ClampWorldForVoid(x, z) : new Vector2(x, z);
        var baseH = EvalBaseHeight(lvl, p.X, p.Y);
        return lvl.HasGroundEdits ? baseH + lvl.SampleHeightDelta(p.X, p.Y) : baseH;
    }

    public Vector3 EvalNormal(float x, float z, float eps) => Vector3.Normalize(new Vector3(
        EvalHeight(x - eps, z) - EvalHeight(x + eps, z),
        2f * eps,
        EvalHeight(x, z - eps) - EvalHeight(x, z + eps)));

    /// <summary>Builds the GPU scene and streaming custom geometry pipeline.</summary>
    public Scene3DData CreateSceneData(IGraphicsDevice device, ShaderPool shaders, bool grass = true)
    {
        var pool = new MeshPool();
        var opaque = new GpuScene(16);
        var materials = new MaterialTable();
        var textures = new List<GPUTexture>();
        var lods = new MeshLods();

        var windField = new WindField(this, shaders);
        GpuTerrain? gpuTerrain = null;
        TurbulenceField? turbulenceField = null;
        GpuTrees? gpuTrees = null;
        GpuDistantTrees? gpuDistantTrees = null;
        GpuGrass? gpuGrass = null;
        ChunkProxySystem? chunkProxies = null;
        GpuPrecipitation? gpuPrecipitation = null;
        GpuFallingLeaves? gpuFallingLeaves = null;

        if (device.Capabilities.Supports3D)
        {
            gpuTerrain = new GpuTerrain(this, windField, device, shaders);
            turbulenceField = new TurbulenceField(this, windField, gpuTerrain, shaders);
            gpuTrees = new GpuTrees(this, TrunkSink, windField, gpuTerrain, device, shaders);
            gpuDistantTrees = new GpuDistantTrees(this, gpuTerrain, gpuTrees, shaders);

            if (grass)
            {
                gpuGrass = new GpuGrass(this, windField, gpuTerrain, shaders);
                chunkProxies = new ChunkProxySystem(this, windField, gpuGrass, gpuTerrain, highEndGpu: true, shaders);
            }

            gpuPrecipitation = new GpuPrecipitation(this, windField, turbulenceField, gpuTerrain, shaders);
            gpuFallingLeaves = new GpuFallingLeaves(this, windField, turbulenceField, gpuTerrain, shaders);
        }
        else
        {
            BuildFallbackTerrainAroundSpawn(pool, opaque, materials);
        }

        GpuTerrain = gpuTerrain;
        WindField = windField;
        TurbulenceField = turbulenceField;
        GpuTrees = gpuTrees;
        GpuDistantTrees = gpuDistantTrees;
        GpuGrass = gpuGrass;
        ChunkProxies = chunkProxies;
        GpuPrecipitation = gpuPrecipitation;
        GpuFallingLeaves = gpuFallingLeaves;
        var gpuWater = new GpuWater(this, windField, gpuPrecipitation, shaders);
        GpuWater = gpuWater;
        GpuRoads = new GpuRoads(this, device, shaders);
        GpuBuildings = new GpuBuildings(this, shaders);

        var scene = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(1),
            Materials = materials,
            Lights = new LightTable
            {
                SunDirection = Vector3.Normalize(new Vector3(-0.62f, -0.52f, -0.58f)),
                SunColor = new Vector3(1.0f, 0.94f, 0.84f),
                SunIntensity = 3.8f,
                AmbientSky = new Vector3(0.42f, 0.56f, 0.82f),
                AmbientGround = new Vector3(0.17f, 0.21f, 0.12f),
                AmbientIntensity = 0.32f
            },
            Textures = textures,
            Lods = lods
        };

        // Producers first (Terrain clipmap, WindField, 3D TurbulenceField), then consumers (Trees, Distant Impostors, Grass, Proxies, Precipitation, Falling Leaves).
        if (gpuTerrain is not null) scene.CustomGeometry.Add(gpuTerrain);
        scene.CustomGeometry.Add(windField);
        if (turbulenceField is not null) scene.CustomGeometry.Add(turbulenceField);
        scene.CustomGeometry.Add(GpuRoads);
        scene.CustomGeometry.Add(GpuBuildings);
        if (gpuTerrain is not null) scene.CustomGeometry.Add(new GpuWallRelief(this, shaders));
        if (gpuTrees is not null) scene.CustomGeometry.Add(gpuTrees);
        if (gpuDistantTrees is not null) scene.CustomGeometry.Add(gpuDistantTrees);
        if (gpuGrass is not null) scene.CustomGeometry.Add(gpuGrass);
        if (chunkProxies is not null) scene.CustomGeometry.Add(chunkProxies);
        if (gpuPrecipitation is not null) scene.CustomGeometry.Add(gpuPrecipitation);
        if (gpuFallingLeaves is not null) scene.CustomGeometry.Add(gpuFallingLeaves);
        scene.CustomGeometry.Add(gpuWater);
        return scene;
    }

    private Chunk GenerateChunk(Vector2i coord, long stamp, bool forestEdges, long revision)
    {
        var chunk = new Chunk(coord, revision) { LastUsedStamp = stamp };
        var origin = chunk.Origin;
        float minH = float.MaxValue, maxH = float.MinValue;

        // Sample 9x9 coarse grid (every 4 m) for tight chunk height bounds in <10 µs.
        const int boundSamples = 9;
        const float boundStep = ChunkSize / (boundSamples - 1);
        for (var bz = 0; bz < boundSamples; bz++)
        for (var bx = 0; bx < boundSamples; bx++)
        {
            var h = EvalHeight(origin.X + bx * boundStep, origin.Z + bz * boundStep);
            if (h < minH) minH = h;
            if (h > maxH) maxH = h;
        }
        chunk.MinHeight = minH - 2f;
        chunk.MaxHeight = maxH + 2f;

        if (!IsChunkOutsideVoid(coord))
            SpawnTrees(chunk, forestEdges);
        return chunk;
    }

    private void SpawnTrees(Chunk chunk, bool forestEdges)
    {
        const int cells = (int)(ChunkSize / TreeSpacing);
        for (var j = 0; j < cells; j++)
        for (var i = 0; i < cells; i++)
        {
            int gx = chunk.Coord.X * cells + i, gz = chunk.Coord.Y * cells + j;
            var lx = (i + 0.15f + Hash(gx, gz, 40) * 0.7f) * TreeSpacing;
            var lz = (j + 0.15f + Hash(gx, gz, 41) * 0.7f) * TreeSpacing;
            float x = chunk.Origin.X + lx, z = chunk.Origin.Z + lz;
            var spawnHash = Hash(gx, gz, 42);
            if (spawnHash > TreeDensity) continue;

            var h = EvalHeight(x, z);
            if (IsUnderwaterForVegetation(x, z, h)) continue;
            var ny = EvalNormal(x, z, HeightStep).Y;
            var scale = 0.75f + Hash(gx, gz, 45) * 0.5f;
            float coverage;
            if (forestEdges)
            {
                coverage = StandCoverage(x, z, h, ny, Timberline(x, z));
                if (spawnHash >= TreeDensity * coverage) continue;
                scale *= float.Lerp(0.55f, 1f, SmoothStep(0.10f, 0.88f, coverage));
            }
            else
            {
                if (Level?.IsVegetationExcluded(x, z) == true) continue;
                if (Classify(x, z, h, ny) != SurfaceType.Tree) continue;
                coverage = StandCoverage(x, z, h, ny, Timberline(x, z));
            }

            var age = Hash(gx, gz, 47);
            var snag = age >= SaplingChance && age < SaplingChance + SnagChance;
            float treeAge;
            if (age < SaplingChance)
            {
                scale *= SaplingScale;
                treeAge = float.Lerp(0.12f, 0.34f, age / SaplingChance);
            }
            else if (snag)
            {
                scale *= SnagScale;
                treeAge = 0.75f;
            }
            else if (age >= 1f - EmergentChance)
            {
                scale *= EmergentScale;
                treeAge = float.Lerp(0.90f, 1.0f, (age - (1f - EmergentChance)) / EmergentChance);
            }
            else
            {
                var matureSpan = 1f - SaplingChance - SnagChance - EmergentChance;
                var tMature = Math.Clamp((age - (SaplingChance + SnagChance)) / matureSpan, 0f, 1f);
                treeAge = float.Lerp(0.45f, 0.88f, tMature);
            }

            var treeSeed = unchecked((uint)gx * 374761393u + (uint)gz * 668265263u + (uint)(Seed + 43) * 1442695041u);
            chunk.Trees.Add(new Tree(
                new Vector3(x, HeightAt(x, z), z),
                PickSpecies(x, z, h, forestEdges ? Hash(gx, gz, 46) : null),
                treeSeed,
                Hash(gx, gz, 44) * MathHelper.TwoPi,
                scale,
                coverage,
                snag,
                treeAge));
        }

        if (Level is not { } level) return;
        foreach (ref readonly var tree in level.GrownTreesIn(chunk.Coord))
            // On its own as far as shrubs around it go.
            chunk.Trees.Add(new Tree(tree.Position, TreeSpecies.All[(int)tree.Species], tree.Seed, tree.Yaw, tree.Scale, 0.04f, tree.IsDead, tree.Age));
    }

    private Vector2 FindScenicSpawn()
    {
        // Search a deterministic grid around the origin for an open grassy meadow overlook facing (-Z)
        // with clear sightlines for the first 100 m, flanking woods at 150..400 m, and dramatic mountain
        // peaks rising 1.5..6 km ahead.
        var bestPos = new Vector2(0f, 0f);
        var bestScore = float.NegativeInfinity;

        for (var iz = -8; iz <= 8; iz++)
        for (var ix = -8; ix <= 8; ix++)
        {
            var x = ix * 140f + 16f;
            var z = iz * 140f + 16f;
            var h = EvalHeight(x, z);
            if (IsUnderwaterForVegetation(x, z, h)) continue;
            var ny = EvalNormal(x, z, HeightStep).Y;
            var surf = Classify(x, z, h, ny);
            if (surf != SurfaceType.Grass || ny < 0.92f || h < -10f || h > 70f) continue;

            // Require an open sightline straight ahead (-Z) so launch never stares into a wall of trunks.
            var blockedNear = false;
            for (var d = 12f; d <= 96f; d += 14f)
            {
                var aheadH = EvalHeight(x, z - d);
                if (aheadH > h + d * 0.16f || SurfaceAt(x, z - d) == SurfaceType.Tree)
                {
                    blockedNear = true;
                    break;
                }
            }
            if (blockedNear) continue;

            // Reward forests flanking and across the valley (150..500 m) + grand distant mountain ridges (1.5..5.5 km).
            var forestSight = 0f;
            for (var k = -2; k <= 2; k++)
            {
                if (SurfaceAt(x + k * 75f, z - 240f) == SurfaceType.Tree) forestSight += 1f;
                if (SurfaceAt(x + k * 110f, z - 440f) == SurfaceType.Tree) forestSight += 1f;
            }
            var farPeak = MathF.Max(
                MathF.Max(EvalHeight(x, z - 2200f), EvalHeight(x - 800f, z - 3200f)),
                MathF.Max(EvalHeight(x + 800f, z - 3400f), EvalHeight(x, z - 5200f)));
            var valleyDrop = h - EvalHeight(x, z - 200f);

            var score = forestSight * 14f
                      + Math.Clamp(farPeak - h, -30f, 240f) * 1.1f
                      + Math.Clamp(valleyDrop, -15f, 35f) * 2.8f;
            if (score > bestScore)
            {
                bestScore = score;
                bestPos = new Vector2(x, z);
            }
        }

        return bestPos;
    }

    private void TryPruneChunkCache()
    {
        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0) return;
        try
        {
            var count = _chunkCache.Count;
            if (count <= MaxCachedChunks) return;

            var entries = _chunkCache.ToArray();
            Array.Sort(entries, static (a, b) => Volatile.Read(ref a.Value.LastUsedStamp).CompareTo(Volatile.Read(ref b.Value.LastUsedStamp)));
            var toRemove = entries.Length - PruneTargetChunks;
            for (var i = 0; i < toRemove; i++)
                _chunkCache.TryRemove(entries[i].Key, out _);
        }
        finally
        {
            Volatile.Write(ref _pruning, 0);
        }
    }

    private TreeSpecies PickSpecies(float x, float z, float h, float? mix)
    {
        var stand = Fbm(x / 110f, z / 110f, 2, 3) + (PlantHeight(h) - 25f) / 110f;
        if (mix is { } draw)
        {
            var spruce = SmoothStep(0.56f, 0.68f, stand);
            var birchOrSpruce = SmoothStep(0.39f, 0.51f, stand);
            return draw < spruce ? TreeSpecies.Spruce : draw < birchOrSpruce ? TreeSpecies.Birch : TreeSpecies.Oak;
        }
        return stand > 0.62f ? TreeSpecies.Spruce : stand > 0.45f ? TreeSpecies.Birch : TreeSpecies.Oak;
    }

    private float Timberline(float x, float z) => TreeLine + Fbm(x / 180f, z / 180f, 2, 6) * 35f;

    /// <summary>
    ///     A height as it counts for plants and rock: on the scale of a level with the default tree line, which is short
    ///     as its hills are low. On real mountains, with the line at 1850 m, spruce takes over at about 1250 m.
    /// </summary>
    private float PlantHeight(float h)
    {
        var raised = TreeLine - Levels.Level.DefaultTreeLine;
        return h + (TreeLine - h) * (raised / (raised + 334f)) - raised;
    }

    /// <summary>The measured forest cover at (x, z), and how much it counts against the generator's.</summary>
    private (float Cover, float Weight) RealForestAt(float x, float z)
    {
        if (Level?.Ground is not { HasForest: true } ground) return default;
        var weight = ground.WeightAt(x, z);
        return weight > 0f ? (ground.ForestAt(x, z), weight) : default;
    }

    private SurfaceType Classify(float x, float z, float h, float ny)
    {
        var lvl = Level;
        if (lvl is not null)
        {
            if (lvl.IsOutsideVoid(x, z))
                return SurfaceType.Stone;
            if (lvl.HasGroundEdits)
            {
                lvl.SampleSurfaceResponse(x, z, out var pw, out var avgGrass, out var avgTrees, out var avgRock);
                if (pw > 0.5f)
                {
                    if (avgTrees > 0.5f) return SurfaceType.Tree;
                    if (avgRock > 0.5f) return SurfaceType.Stone;
                    if (avgGrass > 0.5f) return SurfaceType.Grass;
                    return SurfaceType.Dirt;
                }
            }
            if (lvl.Generator == LevelGenerator.Flat)
                return SurfaceType.Grass;
        }

        var tl = Timberline(x, z);
        var real = RealForestAt(x, z);
        var rooted = real.Cover * real.Weight;
        if (ny < 0.80f - rooted || (ny < 0.86f - rooted && PlantHeight(h) > 70f) || (h > tl && real.Weight < 0.5f)) return SurfaceType.Stone;

        var forest = StandField(x, z, h, tl, real);
        if (forest > 0.55f) return SurfaceType.Tree;
        if (Fbm(x / 22f, z / 22f, 3, 2) > 0.65f) return SurfaceType.Dirt;
        return SurfaceType.Grass;
    }

    private float StandField(float x, float z, float h, float tl, (float Cover, float Weight) real)
    {
        var clumps = Fbm(x / 75f, z / 75f, 3, 1);
        var stand = clumps + (Fbm(x / 650f, z / 650f, 2, 12) - 0.5f) * 0.28f;
        // Measured forest fills in, and the clumps only fray its edges.
        stand = float.Lerp(stand, 0.28f + 0.60f * real.Cover + (clumps - 0.5f) * 0.30f, real.Weight);
        return stand - SmoothStep(tl - 35f, tl, h) * 0.35f * (1f - real.Weight);
    }

    private float StandCoverage(float x, float z, float h, float ny, float tl)
    {
        var lvl = Level;
        if (lvl is not null && (lvl.IsOutsideVoid(x, z) || lvl.IsVegetationExcluded(x, z) || IsUnderwaterForVegetation(x, z, h)))
            return 0f;

        var baseCov = lvl is { Generator: LevelGenerator.Flat }
            ? 0f
            : ForestStandCoverage(x, z, h, ny, tl);

        if (lvl is not { HasGroundEdits: true })
            return baseCov;

        lvl.SampleSurfaceResponse(x, z, out var paintWeight, out _, out var avgTrees, out _);
        return paintWeight > 0f ? float.Lerp(baseCov, avgTrees, paintWeight) : baseCov;
    }

    private float ForestStandCoverage(float x, float z, float h, float ny, float tl)
    {
        var real = RealForestAt(x, z);
        var stand = StandField(x, z, h, tl, real);
        var coverage = 0.07f * SmoothStep(0.43f, 0.52f, stand) + 0.93f * SmoothStep(0.50f, 0.66f, stand);
        var slopeLimit = float.Lerp(0.80f, 0.86f, SmoothStep(60f, 80f, PlantHeight(h)));
        var room = SmoothStep(slopeLimit - 0.045f, slopeLimit + 0.045f, ny) * (1f - SmoothStep(tl - 12f, tl + 2f, h));
        return coverage * float.Lerp(room, 1f, real.Weight); // measured forest stands however steep or high it is
    }

    public Vector4 VistaSurfaceAt(float x, float z, VistaFeatures features)
    {
        var lvl = Level;
        if (lvl is not null && lvl.IsOutsideVoid(x, z))
            return new Vector4(1f, 0f, 0.28f, 0f);

        var h = EvalHeight(x, z);
        var tl = Timberline(x, z);
        var baseCoverage = (features & VistaFeatures.ForestEdges) != 0
            ? (lvl is { Generator: LevelGenerator.Flat } ? 0f : ForestStandCoverage(x, z, h, NormalAt(x, z).Y, tl))
            : 0f;

        float soil = 0f, rock = 0f, moisture = 0.28f;
        if ((features & VistaFeatures.GeologicalMaterials) != 0)
        {
            // Graph mean curvature with a 4 m world-space stencil. Positive values mark convex ridges.
            const float e = 4f;
            var l = EvalHeight(x - e, z);
            var r = EvalHeight(x + e, z);
            var d = EvalHeight(x, z - e);
            var u = EvalHeight(x, z + e);
            var dx = (r - l) / (2f * e);
            var dz = (u - d) / (2f * e);
            var xx = (l + r - 2f * h) / (e * e);
            var zz = (d + u - 2f * h) / (e * e);
            var xz = (EvalHeight(x + e, z + e) - EvalHeight(x + e, z - e)
                    - EvalHeight(x - e, z + e) + EvalHeight(x - e, z - e)) / (4f * e * e);
            var ny = 1f / MathF.Sqrt(1f + dx * dx + dz * dz);
            var curvature = -(xx * (1f + dz * dz) - 2f * dx * dz * xz + zz * (1f + dx * dx))
                            * 0.5f * ny * ny * ny;
            var ridge = SmoothStep(0.004f, 0.042f, curvature);
            var drainage = SmoothStep(0.003f, 0.036f, -curvature);
            var real = RealForestAt(x, z);
            // Where the forest is measured, the ground above it may be meadow and needn't be rock.
            var alpine = SmoothStep(tl - 26f, tl + 14f, h) * (1f - 0.75f * real.Weight);
            var slope = MathF.Sqrt(dx * dx + dz * dz);
            moisture = Math.Clamp(0.28f + drainage * 0.68f - slope * 0.18f - alpine * 0.24f, 0f, 1f);

            var down = new Vector2(-dx, -dz) / MathF.Max(0.08f, slope);
            var warp = (Noise(x / 31f, z / 31f, 206) - 0.5f) * 10f;
            var p = (new Vector2(x, z) + new Vector2(-down.Y, down.X) * warp) / 12f;
            var along = down * 0.85f;
            var grains = (Noise(p.X - along.X, p.Y - along.Y, 207) + 2f * Noise(p.X, p.Y, 207)
                         + Noise(p.X + along.X, p.Y + along.Y, 207)) * 0.25f;
            var streak = 1f - MathF.Abs(2f * grains - 1f);
            rock = SmoothStep(0.49f, 0.96f, slope + 0.23f * ridge + 0.76f * alpine + 0.15f * (streak - 0.5f));
            rock *= 1f - 0.8f * real.Cover * real.Weight;
            soil = (1f - rock) * SmoothStep(0.30f, 0.71f, 0.29f * streak + 0.40f * slope
                                + 0.36f * ridge + 0.38f * alpine - 0.23f * moisture);
        }
        else
        {
            moisture = 0f;
        }

        var coverage = baseCoverage;
        if (lvl is { HasGroundEdits: true })
        {
            lvl.SampleSurfaceResponse(x, z, out var paintWeight, out var avgGrass, out var avgTrees, out var avgRock);
            if (paintWeight > 0f)
            {
                if ((features & VistaFeatures.GeologicalMaterials) != 0)
                {
                    var pRock = MathF.Min(avgRock, 1f - avgGrass);
                    var pSoil = MathF.Max(0f, 1f - avgGrass - pRock);
                    soil = float.Lerp(soil, pSoil, paintWeight);
                    rock = float.Lerp(rock, pRock, paintWeight);
                }
                if ((features & VistaFeatures.ForestEdges) != 0)
                    coverage = float.Lerp(coverage, avgTrees, paintWeight);
            }
        }

        if (lvl is not null && (lvl.IsVegetationExcluded(x, z) || IsUnderwaterForVegetation(x, z, h)))
            coverage = 0f;

        return new Vector4(soil, rock, moisture, coverage);
    }

    public float GrassDensityAt(float x, float z, VistaFeatures features)
    {
        if (Level?.IsVegetationExcluded(x, z) == true) return 0f;
        if (IsUnderwaterForVegetation(x, z, EvalHeight(x, z))) return 0f;
        if ((features & VistaFeatures.Placement) == 0) return GrassDensityAt(x, z);
        var geological = (features & VistaFeatures.GeologicalMaterials) != 0;
        return VistaGrassDensity(geological ? 0f : GrassDensityAt(x, z), VistaSurfaceAt(x, z, features), geological);
    }

    private static float VistaGrassDensity(float legacyDensity, Vector4 surface, bool geological)
    {
        var grass = geological ? Math.Clamp(1f - surface.X - surface.Y, 0f, 1f) : legacyDensity;
        return grass * float.Lerp(1f, 0.24f, surface.W);
    }

    private float RawGrassDensity(float x, float z, SurfaceType surface) => surface switch
    {
        SurfaceType.Grass => 1f,
        SurfaceType.Tree => Math.Clamp(0.78f + Fbm(x / 14f, z / 14f, 3, 8) * 0.28f, 0.78f, 1.0f),
        _ => 0f
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float Fbm(float x, float z, int octaves, int layer)
    {
        float sum = 0f, total = 0f, amplitude = 0.5f;
        for (var o = 0; o < octaves; o++)
        {
            sum += Noise(x, z, layer * 16 + o) * amplitude;
            total += amplitude;
            x *= 2f;
            z *= 2f;
            amplitude *= 0.5f;
        }
        return sum / total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float Noise(float x, float z, int salt)
    {
        var fx0 = MathF.Floor(x);
        var fz0 = MathF.Floor(z);
        int x0 = (int)fx0, z0 = (int)fz0;
        float fx = Fade(x - fx0), fz = Fade(z - fz0);
        var top = float.Lerp(Hash(x0, z0, salt), Hash(x0 + 1, z0, salt), fx);
        var bottom = float.Lerp(Hash(x0, z0 + 1, salt), Hash(x0 + 1, z0 + 1, salt), fx);
        return float.Lerp(top, bottom, fz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private float Hash(int x, int z, int salt)
    {
        unchecked
        {
            var h = (uint)x * 374761393u + (uint)z * 668265263u + (uint)(Seed + salt) * 1442695041u;
            h = (h ^ (h >> 13)) * 1274126177u;
            return (h ^ (h >> 16)) * (1f / 4294967295f);
        }
    }

    private void BuildFallbackTerrainAroundSpawn(MeshPool pool, GpuScene opaque, MaterialTable materials)
    {
        const int cells = 64;
        const int side = cells + 1;
        const float span = 256f;
        const float step = span / cells;
        var origin = new Vector2(SpawnPosition.X - span * 0.5f, SpawnPosition.Y - span * 0.5f);
        var positions = new Vector3[side * side];
        var normals = new CookedOctahedral16x2[side * side];
        var tangents = new CookedOctahedral16x2[side * side];
        var signs = new sbyte[side * side];
        var uvs = new CookedHalf2[side * side];
        float min = float.MaxValue, max = float.MinValue;
        for (var z = 0; z < side; z++)
        for (var x = 0; x < side; x++)
        {
            var i = z * side + x;
            float wx = origin.X + x * step, wz = origin.Y + z * step;
            var h = EvalHeight(wx, wz);
            min = MathF.Min(min, h);
            max = MathF.Max(max, h);
            positions[i] = new Vector3(x * step, h, z * step);
            normals[i] = CookedMesh.EncodeOctahedral(EvalNormal(wx, wz, step));
            tangents[i] = CookedMesh.EncodeOctahedral(Vector3.UnitX);
            signs[i] = 1;
            uvs[i] = new CookedHalf2 { U = (Half)(x / (float)cells), V = (Half)(z / (float)cells) };
        }
        var indices = new uint[cells * cells * 6];
        var k = 0;
        for (var z = 0; z < cells; z++)
        for (var x = 0; x < cells; x++)
        {
            var a = (uint)(z * side + x);
            uint b = a + 1, c = a + side, d = c + 1;
            indices[k++] = c; indices[k++] = d; indices[k++] = b;
            indices[k++] = c; indices[k++] = b; indices[k++] = a;
        }
        var boundsMin = new Vector3(0f, min, 0f);
        var boundsMax = new Vector3(span, max, span);
        var mesh = new CookedMesh
        {
            FloatPositions = positions,
            Normals = normals,
            Tangents = tangents,
            TangentSigns = signs,
            UVs = uvs,
            Indices = indices,
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
            BoundsCenter = (boundsMin + boundsMax) * 0.5f,
            BoundsRadius = (boundsMax - boundsMin).Length * 0.5f,
            Submeshes = [new SubmeshDescriptor { IndexCount = (uint)indices.Length, BoundsMin = boundsMin, BoundsMax = boundsMax }],
            Lods = [new LodDescriptor { SubmeshCount = 1 }],
            Materials = [new CookedMaterial()]
        };
        mesh.BuildMeshlets();
        var mat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.29f, 0.38f, 0.17f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.95f),
            AlphaCutoff = 0.5f
        });
        opaque.AddInstance(Matrix4.CreateTranslation(origin.X, 0f, origin.Y), pool.Add(mesh), mat);
    }
}
