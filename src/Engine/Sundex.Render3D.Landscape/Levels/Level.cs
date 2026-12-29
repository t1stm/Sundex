using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenTK.Mathematics;
using Machine = System.Environment;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Base terrain generator underneath edited chunks.</summary>
public enum LevelGenerator : uint
{
    Forest = 0,
    Flat = 1
}

/// <summary>What a fixed-size level renders beyond its chunk bounds.</summary>
public enum LevelOutside : uint
{
    Base = 0,
    Void = 1
}

/// <summary>Fixed chunk bounds in 32 m chunks; <see cref="MaxChunk" /> is excluded.</summary>
public readonly record struct LevelBounds(Vector2i MinChunk, Vector2i MaxChunk)
{
    public Vector2 MinWorld => new(MinChunk.X * LevelChunk.Side, MinChunk.Y * LevelChunk.Side);
    public Vector2 MaxWorld => new(MaxChunk.X * LevelChunk.Side, MaxChunk.Y * LevelChunk.Side);
    public int WidthChunks => MaxChunk.X - MinChunk.X;
    public int DepthChunks => MaxChunk.Y - MinChunk.Y;

    public bool ContainsChunk(Vector2i coord) =>
        coord.X >= MinChunk.X && coord.X < MaxChunk.X && coord.Y >= MinChunk.Y && coord.Y < MaxChunk.Y;

    public bool ContainsWorld(float x, float z) =>
        x >= MinChunk.X * LevelChunk.Side && x <= MaxChunk.X * LevelChunk.Side
        && z >= MinChunk.Y * LevelChunk.Side && z <= MaxChunk.Y * LevelChunk.Side;
}

/// <summary>Player/camera spawn pose in a level. The height comes from the terrain under <see cref="Position" />.</summary>
public readonly record struct LevelSpawn(Vector2 Position, float Yaw = -90f, float Pitch = 0f)
{
    public string Id { get; init; } = "spawn_main";
    public string Name { get; init; } = "Default Spawn";
    public IReadOnlyList<string> Tags { get; init; } = ["player"];

    public bool Equals(LevelSpawn other) =>
        Position == other.Position && Yaw == other.Yaw && Pitch == other.Pitch && Id == other.Id && Name == other.Name
        && Tags.SequenceEqual(other.Tags);

    public override int GetHashCode() => HashCode.Combine(Position, Yaw, Pitch, Id, Name);
}

/// <summary>The terrain heights a level's sculpting is clamped to, in metres.</summary>
public readonly record struct LevelHeightRange(float Min, float Max)
{
    public LevelHeightRange() : this(Level.MinSculptHeight, Level.MaxSculptHeight) { }
}

/// <summary>
///     A shared asset library a level uses: a folder resolved against the level folder or the host's search roots.
///     Assets in it are referenced as <c>$alias/path</c>, or by plain relative path when it has no alias.
/// </summary>
public sealed record LevelImport(string Path, string? Alias = null);

/// <summary>How a placed object collides.</summary>
public enum ColliderMode : byte
{
    None,
    Box,
    Convex,
    TriMesh
}

/// <summary>Time, season, calendar year, weather, wind, atmosphere, and image defaults saved in a level.</summary>
public readonly record struct LevelEnvironment(
    float Season = Seasons.Summer,
    float Time = 16f + 50f / 60f,
    int Year = 2027,
    WeatherMode Weather = WeatherMode.Auto,
    float DayLengthMinutes = 0f,
    float WindDirectionDeg = 35f,
    float WindStrength = 1.0f,
    float HazeDensity = 0.00050f,
    float HazeHeightFalloff = 0.016f,
    float CloudCoverage = 0.54f,
    Tonemapper Tonemapper = Tonemapper.TonyMcMapface,
    float? MoonAge = null,
    bool FollowCalendar = true,
    float NightSkyBrightness = 1.0f,
    float CloudDensity = 0.90f,
    float CloudShadowStrength = 0.55f,
    float PrecipitationAmount = 1.0f,
    float FallingLeafAmount = 1.0f,
    float SkyIntensity = 1.0f,
    float MieAnisotropy = 0.78f,
    bool AutoExposure = true,
    float ExposureEv = 0.0f,
    bool NightVision = true,
    float BloomIntensity = 0.5f,
    float BloomThreshold = 1.5f);

/// <summary>One typed component attached to a <see cref="LevelObject" />, kept as pure JSON so the level format stays decoupled from ECS and game assemblies.</summary>
public sealed record LevelComponentData(string Type, JsonElement Data)
{
    public bool Equals(LevelComponentData? other) =>
        other is not null
        && string.Equals(Type, other.Type, StringComparison.Ordinal)
        && string.Equals(RawText(Data), RawText(other.Data), StringComparison.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(Type ?? ""),
            StringComparer.Ordinal.GetHashCode(RawText(Data)));

    private static string RawText(JsonElement element) =>
        element.ValueKind == JsonValueKind.Undefined ? "" : element.GetRawText();
}

/// <summary>
///     A placed 3D model instance in a level. Rotation is Euler degrees [X, Y, Z] applied Rx * Ry * Rz. Undo, the
///     editor and games refer to it by <see cref="Id" />, which stays the same across saves.
/// </summary>
public sealed record LevelObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ParentId { get; init; }
    public Guid? PrefabInstanceId { get; init; }
    public string? PrefabMemberId { get; init; }
    public string Name { get; init; } = "Object";
    public string Mesh { get; init; } = "";
    public Vector3 Position { get; init; }
    public Vector3 Rotation { get; init; }
    public Vector3 Scale { get; init; } = Vector3.One;
    public string Layer { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Static { get; init; } = true;
    public bool CastShadows { get; init; } = true;

    /// <summary>When true, stays inline in <c>level.snx.json</c> even in world-partitioned levels (landmarks, global triggers).</summary>
    public bool AlwaysLoaded { get; init; }

    public ColliderMode Collider { get; init; } = ColliderMode.None;

    /// <summary>Extra horizontal radius in metres around this object's footprint where grass and trees are suppressed.</summary>
    public float ClearVegetationPadding { get; init; }

    /// <summary>Game-specific values, kept as JSON so the level format doesn't need to know the game's types.</summary>
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;

    /// <summary>The spline this prop was scattered along and follows, or null for one placed on its own.</summary>
    public SplinePropLink? SplineLink { get; init; }

    /// <summary>Typed ECS components attached to this object, serialized as <c>components[]</c> in <c>level.snx.json</c>.</summary>
    public IReadOnlyList<LevelComponentData> Components { get; init; } = [];

    /// <summary>Node graphs that run on this object, serialized as <c>graphs[]</c>.</summary>
    public IReadOnlyList<LevelGraphRef> Graphs { get; init; } = [];

    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public Matrix4 BuildWorldMatrix() =>
        Matrix4.CreateScale(Scale)
        * Matrix4.CreateRotationX(MathHelper.DegreesToRadians(Rotation.X))
        * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(Rotation.Y))
        * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(Rotation.Z))
        * Matrix4.CreateTranslation(Position);
}

/// <summary>Dirty world rectangle produced by a terrain/surface edit.</summary>
public readonly record struct LevelDirtyRect(
    Vector2 MinXZ,
    Vector2 MaxXZ,
    bool HeightChanged,
    bool SurfaceChanged,
    long Revision)
{
    /// <summary>Nothing changed: ground or water that had been too far from the camera to be drawn right now is.</summary>
    internal bool Arrived { get; init; }
}

/// <summary>
///     In-memory level: base generator, optional fixed bounds, 256-entry material table, placed objects,
///     and lock-free immutable edited 32×32 m chunks with monotonic revision tracking.
/// </summary>
public sealed class Level
{
    public const int FormatVersion = 2;
    public const int MaxChunks = 16_384;
    public const float MinSculptHeight = -80f;
    public const float MaxSculptHeight = 310f;
    public const float DefaultTreeLine = 135f;
    public const float DefaultSnowLine = 240f;

    private sealed record EditedChunkBounds(int MinX, int MinZ, int MaxX, int MaxZ)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsChunk(int cx, int cz) =>
            cx >= MinX && cx <= MaxX && cz >= MinZ && cz <= MaxZ;

        public EditedChunkBounds Expand(Vector2i c) =>
            ContainsChunk(c.X, c.Y)
                ? this
                : new EditedChunkBounds(
                    Math.Min(MinX, c.X), Math.Min(MinZ, c.Y),
                    Math.Max(MaxX, c.X), Math.Max(MaxZ, c.Y));
    }

    // The ground that's there to read. Chunks with splines in them come and go, as they're composed from the next two.
    private readonly ConcurrentDictionary<Vector2i, LevelChunk> _chunks = new();
    private readonly ConcurrentDictionary<Vector2i, LevelChunk> _under = new();
    private readonly ConcurrentDictionary<Vector2i, LevelChunk> _over = new();
    private readonly HashSet<Vector2i> _touched = [];
    private World? _bare;
    private readonly ConcurrentDictionary<Vector2i, long> _chunkRevisions = new();
    private readonly object _dirtyLock = new();
    // The first is the view the level is played or edited in. A second one is there while a LevelView draws it too.
    private volatile GpuReader[] _gpuReaders = [new()];
    private int _chunkCount;
    private int _hasChunkRevisions;
    private EditedChunkBounds? _editedBounds;

    private long _revision = 1;
    private long _globalRevision = 1;
    private long _materialRevision = 1;
    private long _treeBarkRevision = 1;
    private long _structureRevision = 1;
    private long _exclusionRevision = 1;
    private long _waterRevision = 1;
    private long _waterBoxRevision = 1;

    private WaterSpatialIndex? _waterIndex;
    private WaterSpatialIndex? _notifiedWater;

    /// <summary>What a view of the level hasn't taken to the GPU yet, and the water around its camera.</summary>
    private sealed class GpuReader
    {
        public readonly List<LevelDirtyRect> Rects = [];
        public readonly HashSet<Vector2i> Chunks = [];
        public bool NeedsFullRebuild = true;
        public WaterGpuGrid? Water;
        public Vector2 WaterAround;
    }

    private sealed record ExclusionSnapshot(VegetationExclusion[] Boxes, Vector2 MinXZ, Vector2 MaxXZ);
    private ExclusionSnapshot? _exclusionSnapshot;
    private VegetationExclusion[] _objectExclusions = [];
    private VegetationExclusion[] _volumeExclusions = [];

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Untitled";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Tags { get; } = [];
    public List<LevelImport> Imports { get; } = [];
    public LevelHeightRange HeightRange
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            DropComposed();
        }
    } = new(MinSculptHeight, MaxSculptHeight);

    public LevelBounds? Bounds { get; set; }
    public WorldPartitionConfig? WorldPartition { get; set; }
    public LevelOutside Outside { get; set; } = LevelOutside.Base;
    public LevelGenerator Generator { get; set; } = LevelGenerator.Forest;
    public int Seed { get; set; } = 1337;

    /// <summary>Measured ground over the generator's, or null. Call <see cref="NotifyStructureChanged" /> after changing it.</summary>
    public RealGround? Ground { get; set; }

    /// <summary>The level's houses, or null.</summary>
    public LevelPlots? Plots
    {
        get => Stamps.Plots;
        set
        {
            if (ReferenceEquals(Stamps.Plots, value)) return;
            Stamps.Plots = value;
            LoadChunks([.. Chunks], [.. ChunksOnTop]);
        }
    }

    /// <summary>
    ///     The height forests thin out at, in metres. How high each species and bare rock start follows from it.
    ///     Call <see cref="NotifyStructureChanged" /> after changing it.
    /// </summary>
    public float TreeLine { get; set; } = DefaultTreeLine;

    /// <summary>The height snow lies above in spring and autumn, in metres.</summary>
    public float SnowLine { get; set; } = DefaultSnowLine;

    public List<LevelSpawn> Spawns { get; } = [new(new Vector2(-1104f, 996f))];

    /// <summary>The first spawn, which editors and games start at unless they ask for one by tag.</summary>
    public LevelSpawn Spawn
    {
        get => Spawns.Count > 0 ? Spawns[0] : new LevelSpawn(new Vector2(-1104f, 996f));
        set
        {
            if (Spawns.Count > 0) Spawns[0] = value;
            else Spawns.Add(value);
        }
    }

    /// <summary>The first spawn carrying <paramref name="tag" />, or <see cref="Spawn" /> when none does.</summary>
    public LevelSpawn GetSpawn(string tag)
    {
        foreach (var spawn in Spawns)
            if (spawn.Tags.Contains(tag))
                return spawn;
        return Spawn;
    }

    /// <summary>The placed object with <paramref name="id" />, or null.</summary>
    public LevelObject? FindObject(Guid id)
    {
        foreach (var obj in Objects)
            if (obj.Id == id)
                return obj;
        return null;
    }

    /// <summary>The placed light with <paramref name="id" />, or null.</summary>
    public LevelLight? FindLight(Guid id)
    {
        foreach (var light in Lights)
            if (light.Id == id)
                return light;
        return null;
    }

    /// <summary>The placed volume with <paramref name="id" />, or null.</summary>
    public LevelVolume? FindVolume(Guid id)
    {
        foreach (var volume in Volumes)
            if (volume.Id == id)
                return volume;
        return null;
    }

    /// <summary>The placed audio emitter with <paramref name="id" />, or null.</summary>
    public LevelAudioEmitter? FindAudioEmitter(Guid id)
    {
        foreach (var emitter in AudioEmitters)
            if (emitter.Id == id)
                return emitter;
        return null;
    }

    /// <summary>The water body with <paramref name="id" />, or null.</summary>
    public LevelWaterBody? FindWaterBody(Guid id)
    {
        foreach (var body in WaterBodies)
            if (body.Id == id)
                return body;
        return null;
    }

    /// <summary>The prefab instance with <paramref name="id" />, or null.</summary>
    public LevelPrefabInstance? FindPrefabInstance(Guid id)
    {
        foreach (var inst in PrefabInstances)
            if (inst.Id == id)
                return inst;
        return null;
    }

    /// <summary>The placed decal with <paramref name="id" />, or null.</summary>
    public LevelDecal? FindDecal(Guid id)
    {
        foreach (var decal in Decals)
            if (decal.Id == id)
                return decal;
        return null;
    }

    /// <summary>The placed lighting probe with <paramref name="id" />, or null.</summary>
    public LevelProbe? FindProbe(Guid id)
    {
        foreach (var probe in Probes)
            if (probe.Id == id)
                return probe;
        return null;
    }

    /// <summary>The off-mesh navigation link with <paramref name="id" />, or null.</summary>
    public LevelOffMeshLink? FindOffMeshLink(Guid id)
    {
        foreach (var link in OffMeshLinks)
            if (link.Id == id)
                return link;
        return null;
    }

    public LevelEnvironment Environment { get; set; } = new(Seasons.Summer);
    public byte[] TreeBark { get; } = [SurfaceMaterialTable.BuiltInOakBark, SurfaceMaterialTable.BuiltInBirchBark, SurfaceMaterialTable.BuiltInSpruceBark];
    public SurfaceMaterialTable Materials { get; } = new();
    public List<LevelObject> Objects { get; } = [];
    public List<LevelLight> Lights { get; } = [];
    public List<LevelVolume> Volumes { get; } = [];
    public List<LevelAudioEmitter> AudioEmitters { get; } = [];
    public List<LevelWaterBody> WaterBodies { get; } = [];
    public List<LevelSpline> Splines { get; } = [];
    public List<LevelDecal> Decals { get; } = [];
    public List<LevelProbe> Probes { get; } = [];
    public List<LevelOffMeshLink> OffMeshLinks { get; } = [];
    public List<LevelBookmark> Bookmarks { get; } = [];

    /// <summary>What was chosen for the places where paved roads meet. Replace one to change it.</summary>
    public List<LevelJunction> Junctions { get; } = [];
    public List<LevelPrefabInstance> PrefabInstances { get; } = [];

    /// <summary>
    ///     The level's node graphs as JSON text, by their path in the level such as <c>Graphs/door.snx.graph</c>. They're
    ///     loaded and saved with the level, and <see cref="LevelObject.Graphs" /> refers to them.
    /// </summary>
    public SortedDictionary<string, string> Graphs { get; } = new(StringComparer.Ordinal);

    // The graphs this level has had in its folder, so that saving removes the files of deleted ones and nothing else.
    internal HashSet<string> SavedGraphs { get; } = new(StringComparer.Ordinal);
    public List<VegetationExclusion> VegetationExclusions { get; } = [];

    /// <summary>Current folder path if loaded from or saved to disk.</summary>
    public string? FolderPath { get; set; }

    /// <summary>Path to the packed <c>.snx.lvl</c> archive when loaded from a single-file level bundle.</summary>
    public string? ArchivePath { get; set; }

    /// <summary>The splines stamped into the ground, by where they are.</summary>
    public SplineGround Stamps { get; } = new();

    /// <summary>How many chunks of sculpted or painted ground the level has, not counting what its splines do to it.</summary>
    public int ChunkCount => Volatile.Read(ref _chunkCount);

    /// <summary>The chunks whose ground may differ from the generator's: those that were edited, and those that splines pass.</summary>
    public IEnumerable<Vector2i> EditedCoords => _under.Keys.Union(_over.Keys).Union(Stamps.Coords);

    /// <summary>Whether any ground may differ from the generator's.</summary>
    internal bool HasGroundEdits => Volatile.Read(ref _editedBounds) is not null;
    public long Revision => Volatile.Read(ref _revision);
    public long GlobalRevision => Volatile.Read(ref _globalRevision);
    public long MaterialRevision => Volatile.Read(ref _materialRevision);
    public long TreeBarkRevision => Volatile.Read(ref _treeBarkRevision);
    public long StructureRevision => Volatile.Read(ref _structureRevision);
    public long ExclusionRevision => Volatile.Read(ref _exclusionRevision);
    public long WaterRevision => Volatile.Read(ref _waterRevision);
    public long WaterBoxRevision => Volatile.Read(ref _waterBoxRevision);

    /// <summary>
    ///     The water near the camera for <see cref="LevelGpu" />, for wet shores and to keep plants out of it. For the thread
    ///     that edits the level.
    /// </summary>
    internal WaterGpuGrid WaterForGpu(int view = 0)
    {
        var reader = ReaderOf(view);
        var index = GetWaterIndex(everyBody: true);
        if (reader.Water is { } last && last.Suits(index, reader.WaterAround)) return last;
        var next = index.GridAround(reader.WaterAround);
        // What came into range is on the ground already as far as anything but the GPU knows.
        if (next.Around is not null)
        {
            var before = new HashSet<WaterGpuBox>(reader.Water?.Boxes ?? []);
            lock (_dirtyLock)
                foreach (var box in next.Boxes)
                    if (!before.Contains(box) && box.WorldAabb() is var (min, max))
                        reader.Rects.Add(new LevelDirtyRect(min, max, HeightChanged: false, SurfaceChanged: true, Revision) { Arrived = true });
        }
        Interlocked.Increment(ref _waterBoxRevision);
        return reader.Water = next;
    }

    /// <summary>Rebuilds the spatial water index and marks GPU water/clipmap data dirty after editing <see cref="WaterBodies" /> or river splines.</summary>
    public void NotifyWaterBodiesChanged()
    {
        var wRev = Interlocked.Increment(ref _waterRevision);
        var before = _notifiedWater;
        var built = WaterSpatialIndex.Build(this, wRev, Volatile.Read(ref _waterIndex));
        Volatile.Write(ref _waterIndex, built);
        _notifiedWater = built;

        List<WaterGpuBox> was = [], now = [];
        if (!built.GroundChanged(before, was, now))
        {
            // Only water-rendering properties changed (color, clarity, waves, flow, name, etc.) — ground/clipmaps unaffected.
            foreach (var reader in _gpuReaders)
                if (reader.Water is { } grid && ReferenceEquals(grid.Index, before)) reader.Water = grid.For(built);
            return;
        }
        Interlocked.Increment(ref _waterBoxRevision);
        MarkChangedGround([.. was], [.. now], box => box.WorldAabb(), Interlocked.Increment(ref _revision));
    }

    internal WaterSpatialIndex GetWaterIndex(bool everyBody = false)
    {
        var snap = Volatile.Read(ref _waterIndex);
        if (snap is not null && (snap.Revision == Volatile.Read(ref _waterRevision) || WaterBodies.Count == 0) && snap.MatchesLevel(this, everyBody))
            return snap;

        var wRev = Interlocked.Increment(ref _waterRevision);
        var built = WaterSpatialIndex.Build(this, wRev, snap);
        Volatile.Write(ref _waterIndex, built);
        Interlocked.Increment(ref _waterBoxRevision);
        lock (_dirtyLock) RebuildOnGpu(dropChanges: false);
        return built;
    }

    /// <summary>Combined explicit and per-object vegetation exclusion OBBs mirrored to the GPU.</summary>
    public ReadOnlySpan<VegetationExclusion> ActiveExclusions =>
        Volatile.Read(ref _exclusionSnapshot) is { } snap ? snap.Boxes : ReadOnlySpan<VegetationExclusion>.Empty;

    /// <summary>True when (x, z) falls inside any explicit or per-object vegetation exclusion rectangle.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsVegetationExcluded(float x, float z)
    {
        if (Stamps.Count > 0 && IsClearedAlongSpline(x, z)) return true;
        var snap = Volatile.Read(ref _exclusionSnapshot);
        if (snap is null) return false;
        if (x < snap.MinXZ.X || x > snap.MaxXZ.X || z < snap.MinXZ.Y || z > snap.MaxXZ.Y) return false;
        var boxes = snap.Boxes;
        for (var i = 0; i < boxes.Length; i++)
            if (boxes[i].ContainsXZ(x, z))
                return true;
        return false;
    }

    // Matches levelIsCleared in level_data.slang.
    private bool IsClearedAlongSpline(float x, float z)
    {
        var (ix, iz) = ((int)MathF.Floor(x), (int)MathF.Floor(z));
        var (fx, fz) = (x - ix, z - iz);
        var top = float.Lerp(At(ix, iz), At(ix + 1, iz), fx);
        var bottom = float.Lerp(At(ix, iz + 1), At(ix + 1, iz + 1), fx);
        return float.Lerp(top, bottom, fz) < 128f;

        float At(int gx, int gz)
        {
            var chunk = TryGetChunk(new Vector2i(LevelChunk.FloorDiv32(gx), LevelChunk.FloorDiv32(gz)));
            return chunk?.Clearing?[(LevelChunk.Mod32(gz) << 5) | LevelChunk.Mod32(gx)] ?? 255f;
        }
    }

    /// <summary>Publishes the per-object exclusion boxes computed by <see cref="LevelRuntime" /> and refreshes the active snapshot.</summary>
    public void SetObjectExclusions(IReadOnlyList<VegetationExclusion> objectExclusions)
    {
        var arr = objectExclusions.Count == 0 ? [] : objectExclusions.ToArray();
        _objectExclusions = arr;
        RebuildExclusionSnapshot();
    }

    /// <summary>Publishes the exclusion boxes produced by <see cref="LevelVolumeKind.VegetationExclusion" /> volumes.</summary>
    public void SetVolumeExclusions(IReadOnlyList<VegetationExclusion> volumeExclusions)
    {
        var arr = volumeExclusions.Count == 0 ? [] : volumeExclusions.ToArray();
        _volumeExclusions = arr;
        RebuildExclusionSnapshot();
    }

    private LevelGrownTree[] _grownTrees = [];
    private Dictionary<Vector2i, LevelGrownTree[]>? _grownTreesByChunk;

    /// <summary>Plants the trees that objects stand for, in place of those from before.</summary>
    internal void SetGrownTrees(LevelGrownTree[] trees)
    {
        var before = _grownTrees;
        if (before.AsSpan().SequenceEqual(trees)) return;
        _grownTrees = trees;
        Volatile.Write(ref _grownTreesByChunk, trees.GroupBy(tree => ChunkAt(tree.Position)).ToDictionary(group => group.Key, group => group.ToArray()));
        MarkChangedGround(before, trees, tree => (tree.Position.Xz, tree.Position.Xz), Interlocked.Increment(ref _revision));

        static Vector2i ChunkAt(Vector3 at) => new((int)MathF.Floor(at.X / LevelChunk.Side), (int)MathF.Floor(at.Z / LevelChunk.Side));
    }

    internal ReadOnlySpan<LevelGrownTree> GrownTreesIn(Vector2i chunk) => Volatile.Read(ref _grownTreesByChunk)?.GetValueOrDefault(chunk);

    /// <summary>Rebuilds the lock-free exclusion snapshot after editing <see cref="VegetationExclusions" />.</summary>
    public void NotifyExclusionsChanged() => RebuildExclusionSnapshot();

    private void RebuildExclusionSnapshot()
    {
        var explicitList = VegetationExclusions;
        var objArr = _objectExclusions;
        var volArr = _volumeExclusions;
        var total = explicitList.Count + objArr.Length + volArr.Length;
        ExclusionSnapshot? next = null;
        if (total > 0)
        {
            var boxes = new VegetationExclusion[total];
            var cursor = 0;
            for (var i = 0; i < explicitList.Count; i++) boxes[cursor++] = explicitList[i];
            for (var i = 0; i < objArr.Length; i++) boxes[cursor++] = objArr[i];
            for (var i = 0; i < volArr.Length; i++) boxes[cursor++] = volArr[i];
            var minXZ = new Vector2(float.MaxValue, float.MaxValue);
            var maxXZ = new Vector2(float.MinValue, float.MinValue);
            for (var i = 0; i < boxes.Length; i++)
            {
                var (bMin, bMax) = boxes[i].WorldAabb();
                minXZ = Vector2.ComponentMin(minXZ, bMin);
                maxXZ = Vector2.ComponentMax(maxXZ, bMax);
            }
            next = new ExclusionSnapshot(boxes, minXZ, maxXZ);
        }

        var prev = Volatile.Read(ref _exclusionSnapshot);
        if (prev is null && next is null) return;
        if (prev is not null && next is not null && prev.Boxes.AsSpan().SequenceEqual(next.Boxes))
            return;

        Volatile.Write(ref _exclusionSnapshot, next);
        var rev = Interlocked.Increment(ref _revision);
        Interlocked.Increment(ref _exclusionRevision);
        MarkChangedGround(prev?.Boxes ?? [], next?.Boxes ?? [], box => box.WorldAabb(), rev);
    }

    // Marks the ground under the boxes that came, went or moved, so grass and trees are rebuilt there and not everywhere.
    private void MarkChangedGround<T>(T[] before, T[] after, Func<T, (Vector2 Min, Vector2 Max)> boundsOf, long rev)
    {
        var changed = new HashSet<T>(before);
        changed.SymmetricExceptWith(after);
        lock (_dirtyLock)
        {
            foreach (var box in changed)
            {
                var (min, max) = boundsOf(box);
                var (x0, z0) = ((int)MathF.Floor(min.X / LevelChunk.Side), (int)MathF.Floor(min.Y / LevelChunk.Side));
                var (x1, z1) = ((int)MathF.Floor(max.X / LevelChunk.Side), (int)MathF.Floor(max.Y / LevelChunk.Side));
                if ((x1 - x0 + 1L) * (z1 - z0 + 1L) > MaxChunks)
                {
                    Volatile.Write(ref _globalRevision, rev);
                    return;
                }
                for (var z = z0; z <= z1; z++)
                for (var x = x0; x <= x1; x++)
                    _chunkRevisions[new Vector2i(x, z)] = rev;
                Volatile.Write(ref _hasChunkRevisions, 1);
                MarkDirty(new LevelDirtyRect(min, max, HeightChanged: false, SurfaceChanged: true, rev));
            }
        }
    }

    /// <summary>The spline with <paramref name="id" />, or null.</summary>
    public LevelSpline? FindSpline(Guid id)
    {
        foreach (var spline in Splines)
            if (spline.Id == id)
                return spline;
        return null;
    }

    /// <summary>Counts how many edited chunk samples reference <paramref name="materialId" />.</summary>
    public int CountMaterialUsage(byte materialId)
    {
        var count = 0;
        foreach (var chunk in _under.Values.Concat(_over.Values))
        {
            if (!chunk.HasSurfaceEdits) continue;
            var surf = chunk.Surface;
            for (var i = 0; i < surf.Length; i++)
            {
                var packed = surf[i];
                if (packed == 0u) continue;
                var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(packed);
                if (cover > 0 && (matA == materialId || (blendB > 0 && matB == materialId)))
                    count++;
            }
        }
        return count;
    }

    /// <summary>Replaces every reference to <paramref name="oldId" /> in edited chunks with <paramref name="newId" />.</summary>
    public List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)> RemapMaterialInChunks(byte oldId, byte newId)
    {
        var changes = new List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)>();
        foreach (var coord in _under.Keys.Union(_over.Keys))
        {
            var (under, over) = (_under.GetValueOrDefault(coord), _over.GetValueOrDefault(coord));
            var (newUnder, newOver) = (Remap(under), Remap(over));
            if (ReferenceEquals(under, newUnder) && ReferenceEquals(over, newOver)) continue;
            var before = TryGetChunk(coord);
            if (TrySetSources(coord, newUnder, newOver, heightChanged: false, surfaceChanged: true))
                changes.Add((coord, before, TryGetChunk(coord)));
        }
        return changes;

        LevelChunk? Remap(LevelChunk? chunk)
        {
            if (chunk is not { HasSurfaceEdits: true }) return chunk;
            var (heights, surfaces) = chunk.CloneBuffers();
            for (var i = 0; i < surfaces.Length; i++)
                surfaces[i] = LevelChunk.RemapSurface(surfaces[i], oldId, newId);
            return surfaces.AsSpan().SequenceEqual(chunk.Surface) ? chunk : new LevelChunk(chunk.Coord, heights, surfaces, 0);
        }
    }

    public bool IsVoidOutside => Bounds.HasValue && Outside == LevelOutside.Void;

    /// <summary>The sculpted and painted ground, as it is under the stamped splines.</summary>
    public IEnumerable<LevelChunk> Chunks => _under.Values;

    /// <summary>
    ///     What was edited on top of the stamped splines: metres to add, and paint to put over theirs.
    /// </summary>
    public IEnumerable<LevelChunk> ChunksOnTop => _over.Values;

    /// <summary>The chunks to draw, which are all that are there to read without composing any.</summary>
    internal IEnumerable<LevelChunk> LoadedChunks => _chunks.Values;

    internal LevelChunk? TryGetLoadedChunk(Vector2i coord) => _chunks.GetValueOrDefault(coord);

    /// <summary>The ground of a chunk with the splines in it, or null when nothing has changed it.</summary>
    public LevelChunk? TryGetChunk(Vector2i coord)
    {
        var eb = Volatile.Read(ref _editedBounds);
        if (eb is null || !eb.ContainsChunk(coord.X, coord.Y)) return null;
        return _chunks.TryGetValue(coord, out var chunk) || Stamps.Count > 0 && TryCompose(coord, out chunk) ? chunk : null;
    }

    /// <summary>The ground of a chunk without the splines in it, or null when nothing has changed it.</summary>
    public LevelChunk? TryGetChunkUnder(Vector2i coord) => _under.GetValueOrDefault(coord);

    /// <summary>What was edited on top of the splines of a chunk, or null when nothing was.</summary>
    public LevelChunk? TryGetChunkOnTop(Vector2i coord) => _over.GetValueOrDefault(coord);

    // The level's ground without its chunks, for as long as what makes it is the same.
    private World Bare()
    {
        var bare = Volatile.Read(ref _bare);
        if (bare?.Level is { } of && of.Generator == Generator && of.Seed == Seed && ReferenceEquals(of.Ground, Ground)) return bare;
        bare = new World(new Level { Generator = Generator, Seed = Seed, Ground = Ground });
        Volatile.Write(ref _bare, bare);
        return bare;
    }

    // Composes a chunk that a spline passes and that isn't there to read. Others see it as if it always had been, so it
    // counts as no change: only what's drawn from the GPU's copy has to be drawn again.
    private bool TryCompose(Vector2i coord, [NotNullWhen(true)] out LevelChunk? chunk)
    {
        while (true)
        {
            chunk = null;
            if (Stamps.At(coord) is not { } pieces || !CanEditChunk(coord)) return false;
            var (under, over) = (_under.GetValueOrDefault(coord), _over.GetValueOrDefault(coord));
            var range = HeightRange;
            var composed = Stamps.Compose(this, Bare(), coord, pieces, under, over, Revision);
            lock (_dirtyLock)
            {
                if (_chunks.TryGetValue(coord, out chunk)) return true;
                if (!ReferenceEquals(pieces, Stamps.At(coord)) || !ReferenceEquals(under, _under.GetValueOrDefault(coord)) ||
                    !ReferenceEquals(over, _over.GetValueOrDefault(coord)) || range != HeightRange) continue;
                _chunks[coord] = chunk = composed;
                MarkDirty(ChunkDirtyRect(coord, true, true, composed.Revision) with { Arrived = true }, coord);
                return true;
            }
        }
    }

    // What a chunk is with these sources, or null when that's nothing.
    private LevelChunk? ChunkOf(Vector2i coord, LevelChunk? under, LevelChunk? over, long revision)
    {
        var pieces = Stamps.At(coord);
        return pieces is not null || over is not null ? Stamps.Compose(this, Bare(), coord, pieces, under, over, revision)
            : under is null || under.Revision == revision ? under
            : new LevelChunk(coord, under.HeightDelta.ToArray(), under.Surface.ToArray(), revision);
    }

    private void DropComposed()
    {
        lock (_dirtyLock)
        {
            foreach (var chunk in _chunks.Values)
                if (chunk.Sources is not null) _chunks.TryRemove(chunk.Coord, out _);
            if (Stamps.Count > 0 || !_over.IsEmpty) RebuildOnGpu(dropChanges: false);
            foreach (var over in _over.Values)
                _chunks[over.Coord] = ChunkOf(over.Coord, _under.GetValueOrDefault(over.Coord), over, Revision)!;
        }
    }

    /// <summary>
    ///     Brings the ground in step with <see cref="Splines" /> and <see cref="Junctions" />. Call it after changing any that's stamped; cheap when none
    ///     changed.
    /// </summary>
    public void SyncSplines()
    {
        _touched.Clear();
        if (!Stamps.Sync(Splines, Junctions, _touched) || _touched.Count == 0) return;
        var rev = Interlocked.Increment(ref _revision);
        var again = new List<LevelChunk>();
        lock (_dirtyLock)
        {
            foreach (var coord in _touched)
            {
                _splineTiles[new Vector2i(coord.X >> SplineTileShift, coord.Y >> SplineTileShift)] = rev;
                Volatile.Write(ref _editedBounds, _editedBounds?.Expand(coord) ?? new EditedChunkBounds(coord.X, coord.Y, coord.X, coord.Y));
                if (_chunks.TryGetValue(coord, out var chunk)) again.Add(chunk);
                else _chunkRevisions[coord] = rev;
            }
            if (Stamps.Count == 0 && _under.IsEmpty && _over.IsEmpty) Volatile.Write(ref _editedBounds, null);
            Volatile.Write(ref _hasChunkRevisions, 1);
        }
        Parallel.ForEach(again, before =>
        {
            var coord = before.Coord;
            var now = ChunkOf(coord, _under.GetValueOrDefault(coord), _over.GetValueOrDefault(coord), rev);
            var height = !before.HeightDelta.SequenceEqual(now is null ? new float[LevelChunk.SampleCount] : now.HeightDelta);
            var surface = !before.Surface.SequenceEqual(now is null ? new uint[LevelChunk.SampleCount] : now.Surface) ||
                          !before.Clearing.AsSpan().SequenceEqual(now?.Clearing);
            lock (_dirtyLock) Publish(coord, now, height, surface, rev);
        });
    }

    // Under the lock. Puts a chunk there to read and marks what has to be built again.
    private void Publish(Vector2i coord, LevelChunk? chunk, bool heightChanged, bool surfaceChanged, long rev)
    {
        if (chunk is null) _chunks.TryRemove(coord, out _);
        else
        {
            // Before the chunk, so that readers never miss it.
            Volatile.Write(ref _editedBounds, _editedBounds?.Expand(coord) ?? new EditedChunkBounds(coord.X, coord.Y, coord.X, coord.Y));
            _chunks[coord] = chunk;
        }
        if (!heightChanged && !surfaceChanged) return;
        _chunkRevisions[coord] = rev;
        Volatile.Write(ref _hasChunkRevisions, 1);
        MarkDirty(ChunkDirtyRect(coord, heightChanged, surfaceChanged, rev), coord);
    }

    // Under the lock, as the next one.
    private void MarkDirty(in LevelDirtyRect rect, Vector2i? chunk = null)
    {
        foreach (var reader in _gpuReaders)
        {
            reader.Rects.Add(rect);
            if (chunk is { } coord) reader.Chunks.Add(coord);
        }
    }

    private void RebuildOnGpu(bool dropChanges)
    {
        foreach (var reader in _gpuReaders)
        {
            reader.NeedsFullRebuild = true;
            if (!dropChanges) continue;
            reader.Chunks.Clear();
            reader.Rects.Clear();
        }
    }

    private GpuReader ReaderOf(int view)
    {
        if (view < _gpuReaders.Length) return _gpuReaders[view];
        lock (_dirtyLock)
        {
            while (view >= _gpuReaders.Length) _gpuReaders = [.. _gpuReaders, new GpuReader()];
            return _gpuReaders[view];
        }
    }

    /// <summary>Stops keeping changes for a second view.</summary>
    internal void ForgetSecondView()
    {
        lock (_dirtyLock) _gpuReaders = [_gpuReaders[0]];
    }

    private const int SplineTileShift = 5;
    internal const int SplineTileChunks = 1 << SplineTileShift;
    private readonly ConcurrentDictionary<Vector2i, long> _splineTiles = new();

    /// <summary>Changes whenever a stamped spline did in a square of <see cref="SplineTileChunks" />². 0 where none ever was.</summary>
    internal long SplineTileRevision(Vector2i tile) => _splineTiles.GetValueOrDefault(tile);

    // Chunks with splines in them that are kept however far away they are, and how far around the camera more are.
    private const int MaxFarComposed = 4096;
    private const float ComposeRange = 1200f;
    private const float KeepRange = ComposeRange * 1.2f;
    private const float FirstRange = 200f;

    // As many as fit in KeepRange.
    private const int MaxComposed = (int)(MathF.PI * (KeepRange / LevelChunk.Side + 1f) * (KeepRange / LevelChunk.Side + 1f));

    private Vector2 _composedAround = new(float.NaN);
    private long _composedRevision = -1;
    private Task _composing = Task.CompletedTask;
    private readonly List<(float Distance, Vector2i Coord)> _composeWanted = []; // of the pass that's running
    private int _composeNext;
    private volatile bool _composeIsStale;
    private volatile float _composedReach;

    /// <summary>The place whose surroundings are all composed, or no number while they aren't.</summary>
    internal Vector2 ComposedAround => _composing.IsCompleted && !_composeIsStale ? _composedAround : new Vector2(float.NaN);

    /// <summary>How far around a place the ground that splines pass is there.</summary>
    internal float ComposedReach(Vector2 at) => Stamps.Count == 0 || IsCutEverywhere && _composing.IsCompleted ? float.MaxValue
        : float.IsNaN(_composedAround.X) ? 0f : _composedReach - (at - _composedAround).Length;

    /// <summary>Whether the ground along the splines is there however far away, and not only around the camera.</summary>
    internal bool IsCutEverywhere => Stamps.Count <= MaxFarComposed;

    /// <summary>The most chunks with splines in them that <see cref="ComposeAround" /> gets ready at once.</summary>
    internal int ComposedCapacity => Math.Min(Stamps.Count, MaxComposed);

    /// <summary>
    ///     Gets the ground that splines pass ready to draw around a place, on other threads, and lets go of what's far from it.
    ///     Call it every frame from the thread that edits the level.
    /// </summary>
    public void ComposeAround(Vector2 at)
    {
        SyncSplines();
        _gpuReaders[0].WaterAround = at;
        if (Stamps.Count == 0) return;
        if (!_composing.IsCompleted)
        {
            // What's near by now comes first, so a pass for a place left behind stops.
            if ((at - _composedAround).LengthSquared > StaleRange * StaleRange) _composeIsStale = true;
            return;
        }
        var revision = Revision;
        if (!_composeIsStale && revision == _composedRevision && (at - _composedAround).LengthSquared < LevelChunk.Side * LevelChunk.Side) return;
        var isFirst = _composedRevision < 0;
        (_composedAround, _composedRevision, _composeIsStale, _composedReach) = (at, revision, false, 0f);

        if (isFirst)
        {
            FindWanted(at);
            var near = _composeWanted.FindIndex(w => w.Distance > FirstRange) is >= 0 and var i ? i : _composeWanted.Count;
            Parallel.For(0, near, n => TryGetChunk(_composeWanted[n].Coord));
        }
        _composing = Streaming.Run(() =>
        {
            FindWanted(at);
            _composeNext = -1;
            // Not on every thread there is, since roads and trees are built at the same time.
            Parallel.For(0, Math.Max(1, Machine.ProcessorCount / 4), Streaming.Parallel, _ =>
            {
                while (!_composeIsStale && Interlocked.Increment(ref _composeNext) is var next && next < _composeWanted.Count)
                {
                    _composedReach = _composeWanted[next].Distance - LevelChunk.Side;
                    TryGetChunk(_composeWanted[next].Coord);
                }
            });
            if (!_composeIsStale) _composedReach = IsCutEverywhere ? float.MaxValue : ComposeRange - LevelChunk.Side;
        });
    }

    /// <summary>
    ///     Gets the ground that splines pass ready around a second view's camera at once. <see cref="ComposeAround" /> lets go
    ///     of it again when the first view's camera is far from it.
    /// </summary>
    internal void ComposeForSecondView(Vector2 at)
    {
        SyncSplines();
        ReaderOf(1).WaterAround = at;
        if (Stamps.Count == 0) return;
        const int reach = (int)(ComposeRange / LevelChunk.Side) + 1;
        var center = new Vector2i(LevelChunk.FloorDiv32((int)MathF.Floor(at.X)), LevelChunk.FloorDiv32((int)MathF.Floor(at.Y)));
        var missing = new List<Vector2i>();
        for (var z = -reach; z <= reach; z++)
        for (var x = -reach; x <= reach; x++)
            if (center + new Vector2i(x, z) is var coord && !_chunks.ContainsKey(coord) && Stamps.At(coord) is not null) missing.Add(coord);
        Parallel.ForEach(missing, coord => TryGetChunk(coord));
    }

    // How far the camera gets from the place that a pass is for before the next one starts.
    private const float StaleRange = 128f;

    // Lists the chunks around a place that aren't composed, nearest first, and lets go of those far from it.
    private void FindWanted(Vector2 at)
    {
        _composeWanted.Clear();
        var all = IsCutEverywhere;
        if (all) foreach (var coord in Stamps.Coords) Want(coord);
        else
        {
            const int reach = (int)(ComposeRange / LevelChunk.Side) + 1;
            var (cx, cz) = (LevelChunk.FloorDiv32((int)MathF.Floor(at.X)), LevelChunk.FloorDiv32((int)MathF.Floor(at.Y)));
            for (var z = cz - reach; z <= cz + reach; z++)
            for (var x = cx - reach; x <= cx + reach; x++)
                if (Stamps.At(new Vector2i(x, z)) is not null) Want(new Vector2i(x, z));
            foreach (var entry in _chunks)
                if (entry.Value.Sources is { Over: null } && DistanceTo(entry.Key) > KeepRange)
                    lock (_dirtyLock)
                        // Not one that was edited since.
                        if (_chunks.TryRemove(entry))
                            foreach (var reader in _gpuReaders) reader.Chunks.Add(entry.Key);
        }
        _composeWanted.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));

        void Want(Vector2i coord)
        {
            if (_chunks.ContainsKey(coord) || !CanEditChunk(coord)) return;
            var distance = DistanceTo(coord);
            if (all || distance <= ComposeRange) _composeWanted.Add((distance, coord));
        }

        float DistanceTo(Vector2i coord) => (new Vector2(coord.X + 0.5f, coord.Y + 0.5f) * LevelChunk.Side - at).Length;
    }

    /// <summary>Strictly monotonic revision covering the 3×3 chunk neighborhood plus global vegetation/structure changes.</summary>
    public long GetNeighborhoodRevision(Vector2i coord)
    {
        var maxRev = Volatile.Read(ref _globalRevision);
        if (Volatile.Read(ref _hasChunkRevisions) == 0)
            return maxRev;
        for (var dz = -1; dz <= 1; dz++)
        for (var dx = -1; dx <= 1; dx++)
        {
            if (_chunkRevisions.TryGetValue(new Vector2i(coord.X + dx, coord.Y + dz), out var r) && r > maxRev)
                maxRev = r;
        }
        return maxRev;
    }

    public bool CanEditChunk(Vector2i coord) =>
        !Bounds.HasValue || Bounds.Value.ContainsChunk(coord);

    public bool IsOutsideVoid(float x, float z) =>
        Bounds is { } b && Outside == LevelOutside.Void && !b.ContainsWorld(x, z);

    public bool IsChunkOutsideVoid(Vector2i coord) =>
        Bounds is { } b && Outside == LevelOutside.Void && !b.ContainsChunk(coord);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 ClampWorldForVoid(float x, float z)
    {
        if (Bounds is not { } b || Outside != LevelOutside.Void)
            return new Vector2(x, z);
        var min = b.MinWorld;
        var max = b.MaxWorld;
        return new Vector2(Math.Clamp(x, min.X, max.X), Math.Clamp(z, min.Y, max.Y));
    }

    /// <summary>
    ///     Makes the ground of a chunk what <paramref name="chunk" /> holds, or the generator's when that's null or empty.
    ///     Where splines pass, what differs from what they do counts as edited on top of them. Returns false if adding a new
    ///     chunk would exceed <see cref="MaxChunks" />.
    /// </summary>
    public bool TrySetChunk(Vector2i coord, LevelChunk? chunk, bool heightChanged = true, bool surfaceChanged = true)
    {
        if (chunk is { IsEmpty: true }) chunk = null;
        if (Stamps.At(coord) is not { } pieces) return TrySetSources(coord, chunk, null, heightChanged, surfaceChanged);
        if (!CanEditChunk(coord)) return false;

        var under = _under.GetValueOrDefault(coord);
        var graded = Stamps.Compose(this, Bare(), coord, pieces, under, null, 0);
        var (heights, surfaces) = LevelChunk.CreateEmptyBuffers();
        for (var i = 0; i < LevelChunk.SampleCount; i++)
        {
            var by = (chunk is null ? 0f : chunk.HeightDelta[i]) - graded.HeightDelta[i];
            // What's left of adding and taking away the ground's height isn't an edit.
            if (MathF.Abs(by) > 2e-4f) heights[i] = by;
            var paint = chunk is null ? 0u : chunk.Surface[i];
            if (paint != graded.Surface[i]) surfaces[i] = paint == 0u ? LevelChunk.NoPaint : paint;
        }
        return TrySetSources(coord, under, new LevelChunk(coord, heights, surfaces, 0), heightChanged, surfaceChanged);
    }

    /// <summary>Makes the ground under the splines of a chunk what <paramref name="chunk" /> holds.</summary>
    public bool TrySetChunkUnder(Vector2i coord, LevelChunk? chunk, bool heightChanged = true, bool surfaceChanged = true) =>
        TrySetSources(coord, chunk, _over.GetValueOrDefault(coord), heightChanged, surfaceChanged);

    /// <summary>Restores a chunk that <see cref="TryGetChunk" /> gave, e.g. from undo/redo.</summary>
    public bool TryRestoreChunk(Vector2i coord, LevelChunk? snapshot) =>
        snapshot?.Sources is { } sources ? TrySetSources(coord, sources.Under, sources.Over, true, true)
            : TrySetSources(coord, snapshot, null, true, true);

    internal bool TrySetSources(Vector2i coord, LevelChunk? under, LevelChunk? over, bool heightChanged, bool surfaceChanged)
    {
        if (!CanEditChunk(coord))
            return false;
        if (under is { IsEmpty: true }) under = null;
        if (over is { IsEmpty: true }) over = null;
        if (under is not null && !_under.ContainsKey(coord) && Volatile.Read(ref _chunkCount) >= MaxChunks ||
            over is not null && !_over.ContainsKey(coord) && _over.Count >= MaxChunks)
            return false;

        var rev = Interlocked.Increment(ref _revision);
        var composed = ChunkOf(coord, under, over, rev);
        lock (_dirtyLock)
        {
            if (under is null) _under.TryRemove(coord, out _);
            // The same as what's there to read when that's all there is.
            else _under[coord] = composed is { Sources: null } ? composed : under;
            if (over is null) _over.TryRemove(coord, out _);
            else _over[coord] = over;
            Volatile.Write(ref _chunkCount, _under.Count);
            Publish(coord, composed, heightChanged, surfaceChanged, rev);
            if (Stamps.Count == 0 && _under.IsEmpty && _over.IsEmpty) Volatile.Write(ref _editedBounds, null);
        }
        return true;
    }

    /// <summary>
    ///     Makes what was edited on top of splines part of the ground in the chunks between two corners that no spline passes
    ///     any more.
    /// </summary>
    public void MergeLooseEdits(Vector2 min, Vector2 max)
    {
        if (_over.IsEmpty) return;
        for (var z = LevelChunk.FloorDiv32((int)MathF.Floor(min.Y)); z <= LevelChunk.FloorDiv32((int)MathF.Ceiling(max.Y)); z++)
        for (var x = LevelChunk.FloorDiv32((int)MathF.Floor(min.X)); x <= LevelChunk.FloorDiv32((int)MathF.Ceiling(max.X)); x++)
            if (new Vector2i(x, z) is var coord && _over.ContainsKey(coord) && Stamps.At(coord) is null)
                TrySetChunk(coord, TryGetChunk(coord), heightChanged: false, surfaceChanged: false);
    }

    /// <summary>Takes over the ground of another level's chunks, touching only those that differ.</summary>
    internal void TakeChunksOf(Level other)
    {
        foreach (var coord in _under.Keys.Union(_over.Keys).Union(other._under.Keys).Union(other._over.Keys))
        {
            var (under, over) = (other._under.GetValueOrDefault(coord), other._over.GetValueOrDefault(coord));
            if (!Same(under, _under.GetValueOrDefault(coord)) || !Same(over, _over.GetValueOrDefault(coord)))
                TrySetSources(coord, under, over, true, true);
        }

        static bool Same(LevelChunk? a, LevelChunk? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null && a.HeightDelta.SequenceEqual(b.HeightDelta) && a.Surface.SequenceEqual(b.Surface);
    }

    /// <summary>
    ///     Moves what was edited on top of the ground that <paramref name="spline" />'s stamp reaches to under it, and gives
    ///     the chunks that changed.
    /// </summary>
    public List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)> PutEditsUnder(LevelSpline spline)
    {
        var changes = new List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)>();
        if (_over.IsEmpty) return changes;
        foreach (var (coord, pieces) in SplineGround.PiecesOf(spline))
        {
            if (!_over.TryGetValue(coord, out var over) ||
                SplineGround.EditsUnder(spline, coord, pieces, _under.GetValueOrDefault(coord), over) is not { } sources) continue;
            var before = TryGetChunk(coord);
            if (TrySetSources(coord, sources.Under, sources.Over, true, true)) changes.Add((coord, before, TryGetChunk(coord)));
        }
        return changes;
    }

    /// <summary>
    ///     Bulk-loads the <see cref="Chunks" />, and the <see cref="ChunksOnTop" /> if there are any, and flags a full GPU upload.
    /// </summary>
    public void LoadChunks(IEnumerable<LevelChunk> chunks, IEnumerable<LevelChunk>? onTop = null)
    {
        lock (_dirtyLock)
        {
            _chunks.Clear();
            _under.Clear();
            _over.Clear();
            _chunkRevisions.Clear();
            var rev = Interlocked.Increment(ref _revision);
            EditedChunkBounds? eb = null;
            Load(chunks, _under);
            Load(onTop ?? [], _over);
            foreach (var coord in Stamps.Coords) eb = eb?.Expand(coord) ?? new EditedChunkBounds(coord.X, coord.Y, coord.X, coord.Y);
            foreach (var chunk in _under.Values)
                if (Stamps.At(chunk.Coord) is null) _chunks[chunk.Coord] = chunk;
            foreach (var over in _over.Values)
                _chunks[over.Coord] = ChunkOf(over.Coord, _under.GetValueOrDefault(over.Coord), over, rev)!;
            Volatile.Write(ref _editedBounds, eb);
            Volatile.Write(ref _chunkCount, _under.Count);
            Volatile.Write(ref _hasChunkRevisions, eb is not null ? 1 : 0);
            Volatile.Write(ref _globalRevision, rev);
            Interlocked.Increment(ref _structureRevision);
            RebuildOnGpu(dropChanges: true);

            void Load(IEnumerable<LevelChunk> from, ConcurrentDictionary<Vector2i, LevelChunk> into)
            {
                foreach (var chunk in from)
                {
                    if (into.Count >= MaxChunks)
                        throw new InvalidOperationException($"Level exceeds maximum of {MaxChunks} chunks.");
                    if (!CanEditChunk(chunk.Coord))
                        throw new InvalidOperationException($"Chunk {chunk.Coord} is outside fixed level bounds.");
                    if (chunk.IsEmpty) continue;
                    into[chunk.Coord] = chunk;
                    _chunkRevisions[chunk.Coord] = rev;
                    eb = eb?.Expand(chunk.Coord) ?? new EditedChunkBounds(chunk.Coord.X, chunk.Coord.Y, chunk.Coord.X, chunk.Coord.Y);
                }
            }
        }
    }

    /// <summary>Marks a material update; optionally invalidates vegetation and clipmaps when grass/trees/snow/variant changed.</summary>
    public void NotifyMaterialChanged(bool affectsVegetation, bool affectsBark = false)
    {
        var rev = Interlocked.Increment(ref _revision);
        Interlocked.Increment(ref _materialRevision);
        if (affectsBark)
            Interlocked.Increment(ref _treeBarkRevision);
        if (affectsVegetation)
            Volatile.Write(ref _globalRevision, rev);
    }

    public void SetTreeBark(int speciesIndex, byte materialId)
    {
        if ((uint)speciesIndex >= 3u)
            throw new ArgumentOutOfRangeException(nameof(speciesIndex));
        if (!Materials.Contains(materialId))
            throw new ArgumentException($"Unknown material ID {materialId}.", nameof(materialId));
        if (TreeBark[speciesIndex] == materialId) return;
        TreeBark[speciesIndex] = materialId;
        Interlocked.Increment(ref _revision);
        Interlocked.Increment(ref _treeBarkRevision);
    }

    public void NotifyStructureChanged()
    {
        var rev = Interlocked.Increment(ref _revision);
        Volatile.Write(ref _globalRevision, rev);
        Interlocked.Increment(ref _structureRevision);
        DropComposed();
        lock (_dirtyLock)
        {
            RebuildOnGpu(dropChanges: true);
        }
    }

    internal void DrainDirtyRects(List<LevelDirtyRect> target, int view = 0)
    {
        var reader = ReaderOf(view);
        lock (_dirtyLock)
        {
            if (reader.Rects.Count == 0) return;
            target.AddRange(reader.Rects);
            reader.Rects.Clear();
        }
    }

    internal bool DrainGpuDirty(HashSet<Vector2i> dirtyChunks, int view = 0)
    {
        var reader = ReaderOf(view);
        lock (_dirtyLock)
        {
            var full = reader.NeedsFullRebuild;
            reader.NeedsFullRebuild = false;
            dirtyChunks.Clear();
            if (!full) dirtyChunks.UnionWith(reader.Chunks);
            reader.Chunks.Clear();
            return full;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (int ix, int iz) ClampSampleCoord(int ix, int iz)
    {
        if (Bounds is not { } b || Outside != LevelOutside.Void)
            return (ix, iz);
        var minX = b.MinChunk.X * LevelChunk.Side;
        var minZ = b.MinChunk.Y * LevelChunk.Side;
        var maxX = b.MaxChunk.X * LevelChunk.Side - 1;
        var maxZ = b.MaxChunk.Y * LevelChunk.Side - 1;
        return (Math.Clamp(ix, minX, maxX), Math.Clamp(iz, minZ, maxZ));
    }

    /// <summary>Exact height delta sample at integer metre (ix, iz). Returns 0 if chunk is untouched.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SampleHeightDeltaGrid(int ix, int iz)
    {
        var eb = Volatile.Read(ref _editedBounds);
        if (eb is null) return 0f;
        (ix, iz) = ClampSampleCoord(ix, iz);
        var cx = LevelChunk.FloorDiv32(ix);
        var cz = LevelChunk.FloorDiv32(iz);
        if (!eb.ContainsChunk(cx, cz)) return 0f;
        if (TryGetChunk(new Vector2i(cx, cz)) is not { HasHeightEdits: true } chunk)
            return 0f;
        return chunk.GetHeightDelta(LevelChunk.Mod32(ix), LevelChunk.Mod32(iz));
    }

    /// <summary>Bilinear height delta on the 1 m sample grid, matching <c>level_data.slang</c> identically.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float SampleHeightDelta(float x, float z)
    {
        var eb = Volatile.Read(ref _editedBounds);
        if (eb is null) return 0f;
        var clamped = ClampWorldForVoid(x, z);
        var fx0 = MathF.Floor(clamped.X);
        var fz0 = MathF.Floor(clamped.Y);
        var ix = (int)fx0;
        var iz = (int)fz0;
        var cx = LevelChunk.FloorDiv32(ix);
        var cz = LevelChunk.FloorDiv32(iz);
        // Fast reject: bilinear stencil spans at most [cx, cx+1] × [cz, cz+1].
        if (cx + 1 < eb.MinX || cx > eb.MaxX || cz + 1 < eb.MinZ || cz > eb.MaxZ)
            return 0f;
        var fx = clamped.X - fx0;
        var fz = clamped.Y - fz0;
        if (fx == 0f && fz == 0f)
            return SampleHeightDeltaGrid(ix, iz);

        var lx = LevelChunk.Mod32(ix);
        var lz = LevelChunk.Mod32(iz);
        if (lx < LevelChunk.Side - 1 && lz < LevelChunk.Side - 1 && !IsVoidOutside)
        {
            if (TryGetChunk(new Vector2i(cx, cz)) is not { HasHeightEdits: true } chunk)
                return 0f;
            var d00s = chunk.GetHeightDelta(lx, lz);
            var d10s = chunk.GetHeightDelta(lx + 1, lz);
            var d01s = chunk.GetHeightDelta(lx, lz + 1);
            var d11s = chunk.GetHeightDelta(lx + 1, lz + 1);
            var topS = d00s + (d10s - d00s) * fx;
            var botS = d01s + (d11s - d01s) * fx;
            return topS + (botS - topS) * fz;
        }

        var d00 = SampleHeightDeltaGrid(ix, iz);
        var d10 = SampleHeightDeltaGrid(ix + 1, iz);
        var d01 = SampleHeightDeltaGrid(ix, iz + 1);
        var d11 = SampleHeightDeltaGrid(ix + 1, iz + 1);
        var top = d00 + (d10 - d00) * fx;
        var bot = d01 + (d11 - d01) * fx;
        return top + (bot - top) * fz;
    }

    /// <summary>Exact packed surface word at integer metre (ix, iz). Returns 0 if untouched.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint SampleSurfacePackedGrid(int ix, int iz)
    {
        var eb = Volatile.Read(ref _editedBounds);
        if (eb is null) return 0u;
        (ix, iz) = ClampSampleCoord(ix, iz);
        var cx = LevelChunk.FloorDiv32(ix);
        var cz = LevelChunk.FloorDiv32(iz);
        if (!eb.ContainsChunk(cx, cz)) return 0u;
        if (TryGetChunk(new Vector2i(cx, cz)) is not { HasSurfaceEdits: true } chunk)
            return 0u;
        return chunk.GetSurface(LevelChunk.Mod32(ix), LevelChunk.Mod32(iz));
    }

    /// <summary>
    ///     Bilinear painted material vegetation response at world (x, z), matching <c>level_data.slang</c> identically.
    ///     When <paramref name="paintWeight" /> is 0, no painted surface covers this point.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void SampleSurfaceResponse(
        float x,
        float z,
        out float paintWeight,
        out float avgGrass,
        out float avgTrees,
        out float avgRock)
    {
        paintWeight = 0f;
        avgGrass = 0f;
        avgTrees = 0f;
        avgRock = 0f;
        var eb = Volatile.Read(ref _editedBounds);
        if (eb is null) return;

        var clamped = ClampWorldForVoid(x, z);
        var fx0 = MathF.Floor(clamped.X);
        var fz0 = MathF.Floor(clamped.Y);
        var ix = (int)fx0;
        var iz = (int)fz0;
        var cx = LevelChunk.FloorDiv32(ix);
        var cz = LevelChunk.FloorDiv32(iz);
        if (cx + 1 < eb.MinX || cx > eb.MaxX || cz + 1 < eb.MinZ || cz > eb.MaxZ)
            return;
        var fx = clamped.X - fx0;
        var fz = clamped.Y - fz0;

        var s00 = SampleSurfacePackedGrid(ix, iz);
        var s10 = fx > 0f ? SampleSurfacePackedGrid(ix + 1, iz) : 0u;
        var s01 = fz > 0f ? SampleSurfacePackedGrid(ix, iz + 1) : 0u;
        var s11 = fx > 0f && fz > 0f ? SampleSurfacePackedGrid(ix + 1, iz + 1) : 0u;
        if ((s00 | s10 | s01 | s11) == 0u) return;

        float wSum = 0f, gSum = 0f, tSum = 0f, rSum = 0f;
        AccumulateTap(s00, (1f - fx) * (1f - fz), ref wSum, ref gSum, ref tSum, ref rSum);
        if (fx > 0f) AccumulateTap(s10, fx * (1f - fz), ref wSum, ref gSum, ref tSum, ref rSum);
        if (fz > 0f) AccumulateTap(s01, (1f - fx) * fz, ref wSum, ref gSum, ref tSum, ref rSum);
        if (fx > 0f && fz > 0f) AccumulateTap(s11, fx * fz, ref wSum, ref gSum, ref tSum, ref rSum);

        if (wSum <= 0f) return;
        paintWeight = Math.Clamp(wSum, 0f, 1f);
        var inv = 1f / wSum;
        avgGrass = gSum * inv;
        avgTrees = tSum * inv;
        avgRock = rSum * inv;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccumulateTap(uint packed, float tapWeight, ref float wSum, ref float gSum, ref float tSum, ref float rSum)
    {
        if (packed == 0u || tapWeight <= 0f) return;
        var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(packed);
        if (cover == 0) return;

        var coverF = cover * (1f / 255f);
        var bF = blendB * (1f / 255f);
        var w = tapWeight * coverF;
        var wA = w * (1f - bF);
        var wB = w * bF;
        wSum += w;

        if (wA > 0f && Materials[matA] is { } a)
        {
            gSum += wA * a.Grass;
            tSum += wA * a.Trees;
            if (a.Variant == SurfaceMaterialVariant.Rock) rSum += wA;
        }
        if (wB > 0f && Materials[matB] is { } b)
        {
            gSum += wB * b.Grass;
            tSum += wB * b.Trees;
            if (b.Variant == SurfaceMaterialVariant.Rock) rSum += wB;
        }
    }

    /// <summary>
    ///     Copies everything but the ground into <paramref name="target" />, a new level: metadata, environment,
    ///     materials and all that's placed. The ground is <see cref="Generator" />, <see cref="Seed" />,
    ///     <see cref="Bounds" />, <see cref="Outside" />, <see cref="Ground" />, <see cref="Plots" /> and the chunks.
    /// </summary>
    public void CopyContentTo(Level target)
    {
        target.Id = Id;
        target.Name = Name;
        target.Author = Author;
        target.Description = Description;
        target.WorldPartition = WorldPartition;
        target.HeightRange = HeightRange;
        target.TreeLine = TreeLine;
        target.SnowLine = SnowLine;
        target.Environment = Environment;
        target.Tags.AddRange(Tags);
        target.Imports.AddRange(Imports);
        // A new level comes with a spawn of its own.
        target.Spawns.Clear();
        target.Spawns.AddRange(Spawns);
        TreeBark.CopyTo(target.TreeBark, 0);
        foreach (var material in Materials.CustomMaterials) target.Materials.Set(material);
        target.Objects.AddRange(Objects);
        target.Lights.AddRange(Lights);
        target.Volumes.AddRange(Volumes);
        target.AudioEmitters.AddRange(AudioEmitters);
        target.WaterBodies.AddRange(WaterBodies);
        target.Splines.AddRange(Splines);
        target.Decals.AddRange(Decals);
        target.Probes.AddRange(Probes);
        target.OffMeshLinks.AddRange(OffMeshLinks);
        target.Bookmarks.AddRange(Bookmarks);
        target.Junctions.AddRange(Junctions);
        target.PrefabInstances.AddRange(PrefabInstances);
        target.VegetationExclusions.AddRange(VegetationExclusions);
        foreach (var (path, json) in Graphs) target.Graphs[path] = json;
        target.SyncSplines();
        target.NotifyExclusionsChanged();
        target.NotifyWaterBodiesChanged();
    }

    /// <summary>
    ///     Bakes a fixed-size level on a Forest base into stored chunks on a Flat base, preserving heights to &lt; 1 mm
    ///     on the 1 m grid, main surface materials, and tree stand coverage.
    /// </summary>
    public static Level BakeFixedToFlat(World sourceWorld, LevelBounds bounds, string name = "Baked level",
        LevelOutside outside = LevelOutside.Void)
    {
        var onTop = Array.Empty<LevelChunk>();
        var plots = sourceWorld.Level?.Plots;
        if (sourceWorld.Level is { } source && (plots is not null || source.Splines.Exists(s => s.Stamp is not null)))
        {
            // The ground without the stamped splines and the houses, which go on changing it.
            var bare = new Level { Bounds = source.Bounds, Outside = source.Outside, Generator = source.Generator, Seed = source.Seed, Ground = source.Ground };
            source.CopyContentTo(bare);
            for (var i = 0; i < bare.Splines.Count; i++) bare.Splines[i] = bare.Splines[i] with { Stamp = null };
            bare.LoadChunks(source.Chunks);
            bare.SyncSplines();
            bare.NotifyWaterBodiesChanged();
            sourceWorld = new World(bare);
            onTop = [.. source.ChunksOnTop];
        }
        var heightRange = sourceWorld.Level?.HeightRange ?? new LevelHeightRange();
        var baked = new Level
        {
            Name = name,
            Bounds = bounds,
            Outside = outside,
            HeightRange = heightRange,
            TreeLine = sourceWorld.TreeLine,
            SnowLine = sourceWorld.SnowLine,
            Generator = LevelGenerator.Flat,
            Seed = sourceWorld.Seed,
            Plots = plots,
            Spawn = new LevelSpawn(sourceWorld.SpawnPosition),
            Environment = new LevelEnvironment(sourceWorld.Season, 16.83f, 2027, sourceWorld.Weather)
        };

        var totalChunks = bounds.WidthChunks * bounds.DepthChunks;
        if (totalChunks <= 0 || totalChunks > MaxChunks)
            throw new InvalidOperationException($"Bake chunk count {totalChunks} out of range 1..{MaxChunks}.");

        var chunks = new List<LevelChunk>(totalChunks);
        const VistaFeatures bakeFeatures = VistaFeatures.GeologicalMaterials | VistaFeatures.ForestEdges;

        for (var cz = bounds.MinChunk.Y; cz < bounds.MaxChunk.Y; cz++)
        for (var cx = bounds.MinChunk.X; cx < bounds.MaxChunk.X; cx++)
        {
            var heights = new float[LevelChunk.SampleCount];
            var surfaces = new uint[LevelChunk.SampleCount];
            var ox = cx * LevelChunk.Side;
            var oz = cz * LevelChunk.Side;

            for (var lz = 0; lz < LevelChunk.Side; lz++)
            for (var lx = 0; lx < LevelChunk.Side; lx++)
            {
                var wx = ox + lx;
                var wz = oz + lz;
                var idx = (lz << 5) | lx;

                heights[idx] = Math.Clamp(sourceWorld.EvalHeight(wx, wz), heightRange.Min, heightRange.Max);
                var vista = sourceWorld.VistaSurfaceAt(wx, wz, bakeFeatures);
                surfaces[idx] = EncodeForestVistaAsSurface(vista);
            }

            chunks.Add(new LevelChunk(new Vector2i(cx, cz), heights, surfaces, 1));
        }

        baked.LoadChunks(chunks, onTop.Where(c => bounds.ContainsChunk(c.Coord)));
        return baked;
    }

    /// <summary>Encodes Forest's (soil, rock, moisture, coverage) into two built-in materials for baking.</summary>
    internal static uint EncodeForestVistaAsSurface(Vector4 vista)
    {
        var wStone = Math.Clamp(vista.Y, 0f, 1f);
        var wDirt = Math.Clamp(vista.X, 0f, 1f);
        var coverage = Math.Clamp(vista.W, 0f, 1f);
        var vegetated = Math.Clamp(1f - wStone - wDirt, 0f, 1f);

        // Match terrain_forward.slang:175-189 weight composition:
        // wGrass = vegetated * (1 - coverage), wDirt *= (1 - coverage), wTree = (1 - wStone) * coverage.
        var wGrass = vegetated * (1f - coverage);
        var wSoil = wDirt * (1f - coverage);
        var wTree = (1f - wStone) * coverage;

        // When forest stand coverage is present, preserve coverage accurately by keeping ForestFloor as one of the two
        // materials so baked trees match Forest's SpawnTrees within 1/255.
        if (coverage > 0.004f)
        {
            var otherId = wStone >= wSoil && wStone >= wGrass ? SurfaceMaterialTable.BuiltInStone
                : wSoil >= wGrass ? SurfaceMaterialTable.BuiltInDirt
                : SurfaceMaterialTable.BuiltInGrass;
            var blendOther = (byte)Math.Clamp(MathF.Round((1f - coverage) * 255f), 0f, 255f);
            return LevelChunk.PackSurface(SurfaceMaterialTable.BuiltInForestFloor, otherId, blendOther, 255);
        }

        // Otherwise pick the two strongest weights among Grass, Dirt, Stone.
        byte idA = SurfaceMaterialTable.BuiltInGrass, idB = SurfaceMaterialTable.BuiltInDirt;
        float valA = wGrass, valB = wSoil;
        if (wSoil > valA)
        {
            idA = SurfaceMaterialTable.BuiltInDirt; valA = wSoil;
            idB = SurfaceMaterialTable.BuiltInGrass; valB = wGrass;
        }
        if (wStone > valA)
        {
            idB = idA; valB = valA;
            idA = SurfaceMaterialTable.BuiltInStone; valA = wStone;
        }
        else if (wStone > valB)
        {
            idB = SurfaceMaterialTable.BuiltInStone; valB = wStone;
        }

        var sum = valA + valB;
        var blendB = sum > 1e-5f ? (byte)Math.Clamp(MathF.Round(valB / sum * 255f), 0f, 255f) : (byte)0;
        return LevelChunk.PackSurface(idA, idB, blendB, 255);
    }

    private static LevelDirtyRect ChunkDirtyRect(Vector2i coord, bool heightChanged, bool surfaceChanged, long rev)
    {
        var min = new Vector2(coord.X * LevelChunk.Side, coord.Y * LevelChunk.Side);
        var max = min + new Vector2(LevelChunk.Side, LevelChunk.Side);
        return new LevelDirtyRect(min, max, heightChanged, surfaceChanged, rev);
    }
}
