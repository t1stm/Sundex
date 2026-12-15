using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenTK.Mathematics;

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
    long Revision);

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

    private readonly ConcurrentDictionary<Vector2i, LevelChunk> _chunks = new();
    private readonly ConcurrentDictionary<Vector2i, long> _chunkRevisions = new();
    private readonly object _dirtyLock = new();
    private readonly List<LevelDirtyRect> _dirtyRects = [];
    private readonly HashSet<Vector2i> _gpuDirtyChunks = [];
    private bool _gpuNeedsFullRebuild = true;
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
    public LevelHeightRange HeightRange { get; set; } = new(MinSculptHeight, MaxSculptHeight);
    public LevelBounds? Bounds { get; set; }
    public WorldPartitionConfig? WorldPartition { get; set; }
    public LevelOutside Outside { get; set; } = LevelOutside.Base;
    public LevelGenerator Generator { get; set; } = LevelGenerator.Forest;
    public int Seed { get; set; } = 1337;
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
    public List<LevelPrefabInstance> PrefabInstances { get; } = [];
    public List<VegetationExclusion> VegetationExclusions { get; } = [];

    /// <summary>Current folder path if loaded from or saved to disk.</summary>
    public string? FolderPath { get; set; }

    /// <summary>Path to the packed <c>.snx.lvl</c> archive when loaded from a single-file level bundle.</summary>
    public string? ArchivePath { get; set; }

    public int ChunkCount => Volatile.Read(ref _chunkCount);
    public long Revision => Volatile.Read(ref _revision);
    public long GlobalRevision => Volatile.Read(ref _globalRevision);
    public long MaterialRevision => Volatile.Read(ref _materialRevision);
    public long TreeBarkRevision => Volatile.Read(ref _treeBarkRevision);
    public long StructureRevision => Volatile.Read(ref _structureRevision);
    public long ExclusionRevision => Volatile.Read(ref _exclusionRevision);
    public long WaterRevision => Volatile.Read(ref _waterRevision);
    public long WaterBoxRevision => Volatile.Read(ref _waterBoxRevision);

    /// <summary>GPU water surface primitives mirrored into <see cref="LevelGpu" /> for wet shores and vegetation suppression.</summary>
    public ReadOnlySpan<WaterGpuBox> ActiveWaterBoxes => GetWaterIndex().GpuBoxes;

    /// <summary>Rebuilds the spatial water index and marks GPU water/clipmap data dirty after editing <see cref="WaterBodies" /> or river splines.</summary>
    public void NotifyWaterBodiesChanged()
    {
        var wRev = Interlocked.Increment(ref _waterRevision);
        var built = WaterSpatialIndex.Build(this, wRev);
        Volatile.Write(ref _waterIndex, built);
        var before = _notifiedWater;
        _notifiedWater = built;

        var beforeBoxes = before?.GpuBoxes ?? [];
        var afterBoxes = built.GpuBoxes;
        var boxesEqual = before is not null && beforeBoxes.AsSpan().SequenceEqual(afterBoxes);
        if (boxesEqual && WaterPolygonsEqual(before!.SourceBodies, built.SourceBodies))
        {
            // Only water-rendering properties changed (color, clarity, waves, flow, name, etc.) — ground/clipmaps unaffected.
            return;
        }

        Interlocked.Increment(ref _waterBoxRevision);
        var rev = Interlocked.Increment(ref _revision);
        if (boxesEqual)
        {
            // A lake polygon's interior shape changed without altering its AABB; dirty the affected lake boxes.
            MarkChangedGround([], afterBoxes,
                box => new VegetationExclusion(box.CenterX, box.CenterZ, box.HalfExtentX, box.HalfExtentZ, box.CosYaw, box.SinYaw).WorldAabb(), rev);
            return;
        }
        MarkChangedGround(beforeBoxes, afterBoxes,
            box => new VegetationExclusion(box.CenterX, box.CenterZ, box.HalfExtentX, box.HalfExtentZ, box.CosYaw, box.SinYaw).WorldAabb(), rev);
    }

    private static bool WaterPolygonsEqual(LevelWaterBody[] a, LevelWaterBody[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            var pa = a[i].Polygon;
            var pb = b[i].Polygon;
            if (ReferenceEquals(pa, pb)) continue;
            if (pa.Count != pb.Count) return false;
            for (var j = 0; j < pa.Count; j++)
                if (pa[j] != pb[j])
                    return false;
        }
        return true;
    }

    internal WaterSpatialIndex GetWaterIndex()
    {
        var snap = Volatile.Read(ref _waterIndex);
        if (snap is not null && snap.Revision == Volatile.Read(ref _waterRevision) && snap.MatchesLevel(this))
            return snap;

        var wRev = Interlocked.Increment(ref _waterRevision);
        var built = WaterSpatialIndex.Build(this, wRev);
        Volatile.Write(ref _waterIndex, built);
        Interlocked.Increment(ref _waterBoxRevision);
        lock (_dirtyLock)
        {
            _gpuNeedsFullRebuild = true;
        }
        return built;
    }

    /// <summary>Combined explicit and per-object vegetation exclusion OBBs mirrored to the GPU.</summary>
    public ReadOnlySpan<VegetationExclusion> ActiveExclusions =>
        Volatile.Read(ref _exclusionSnapshot) is { } snap ? snap.Boxes : ReadOnlySpan<VegetationExclusion>.Empty;

    /// <summary>True when (x, z) falls inside any explicit or per-object vegetation exclusion rectangle.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsVegetationExcluded(float x, float z)
    {
        var snap = Volatile.Read(ref _exclusionSnapshot);
        if (snap is null) return false;
        if (x < snap.MinXZ.X || x > snap.MaxXZ.X || z < snap.MinXZ.Y || z > snap.MaxXZ.Y) return false;
        var boxes = snap.Boxes;
        for (var i = 0; i < boxes.Length; i++)
            if (boxes[i].ContainsXZ(x, z))
                return true;
        return false;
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
                _dirtyRects.Add(new LevelDirtyRect(min, max, HeightChanged: false, SurfaceChanged: true, rev));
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
        foreach (var chunk in _chunks.Values)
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
        foreach (var chunk in _chunks.Values.ToArray())
        {
            if (!chunk.HasSurfaceEdits) continue;
            var src = chunk.Surface;
            var touched = false;
            for (var i = 0; i < src.Length; i++)
            {
                var packed = src[i];
                if (packed == 0u) continue;
                var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(packed);
                if (cover > 0 && (matA == oldId || (blendB > 0 && matB == oldId)))
                {
                    touched = true;
                    break;
                }
            }
            if (!touched) continue;

            var (heights, surfaces) = chunk.CloneBuffers();
            for (var i = 0; i < surfaces.Length; i++)
                surfaces[i] = LevelChunk.RemapSurface(surfaces[i], oldId, newId);
            var updated = new LevelChunk(chunk.Coord, heights, surfaces, 0);
            if (TrySetChunk(chunk.Coord, updated, heightChanged: false, surfaceChanged: true))
                changes.Add((chunk.Coord, chunk, TryGetChunk(chunk.Coord)));
        }
        return changes;
    }

    public bool IsVoidOutside => Bounds.HasValue && Outside == LevelOutside.Void;

    public IEnumerable<LevelChunk> Chunks => _chunks.Values;

    public LevelChunk? TryGetChunk(Vector2i coord)
    {
        var eb = Volatile.Read(ref _editedBounds);
        if (eb is null || !eb.ContainsChunk(coord.X, coord.Y)) return null;
        return _chunks.TryGetValue(coord, out var chunk) ? chunk : null;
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
    ///     Publishes an immutable chunk (or removes it when <paramref name="chunk" /> is null / empty).
    ///     Returns false if adding a new chunk would exceed <see cref="MaxChunks" />.
    /// </summary>
    public bool TrySetChunk(Vector2i coord, LevelChunk? chunk, bool heightChanged = true, bool surfaceChanged = true)
    {
        if (!CanEditChunk(coord))
            return false;

        var empty = chunk is null || chunk.IsEmpty;
        if (!empty && !_chunks.ContainsKey(coord) && Volatile.Read(ref _chunkCount) >= MaxChunks)
            return false;

        var rev = Interlocked.Increment(ref _revision);
        if (empty)
        {
            lock (_dirtyLock)
            {
                var removed = _chunks.TryRemove(coord, out _);
                _chunkRevisions[coord] = rev;
                Volatile.Write(ref _hasChunkRevisions, 1);
                if (removed)
                {
                    var remaining = Interlocked.Decrement(ref _chunkCount);
                    if (remaining == 0)
                        Volatile.Write(ref _editedBounds, null);
                    _gpuNeedsFullRebuild = true;
                    _dirtyRects.Add(ChunkDirtyRect(coord, heightChanged, surfaceChanged, rev));
                }
            }
            return true;
        }

        // Ensure the published chunk carries the monotonic revision assigned here.
        var published = chunk!.Revision == rev
            ? chunk
            : new LevelChunk(coord, chunk.HeightDelta.ToArray(), chunk.Surface.ToArray(), rev);

        // Expand bounding box before publishing the chunk so concurrent readers never miss a newly added chunk.
        lock (_dirtyLock)
        {
            var eb = _editedBounds;
            Volatile.Write(ref _editedBounds, eb is null
                ? new EditedChunkBounds(coord.X, coord.Y, coord.X, coord.Y)
                : eb.Expand(coord));
            var isNew = !_chunks.ContainsKey(coord);
            _chunks[coord] = published;
            if (isNew) Interlocked.Increment(ref _chunkCount);
            _chunkRevisions[coord] = rev;
            Volatile.Write(ref _hasChunkRevisions, 1);
            _gpuDirtyChunks.Add(coord);
            if (isNew) _gpuNeedsFullRebuild = true;
            _dirtyRects.Add(ChunkDirtyRect(coord, heightChanged, surfaceChanged, rev));
        }
        return true;
    }

    /// <summary>Directly restores a chunk snapshot (e.g. from undo/redo) with a fresh monotonic revision.</summary>
    public bool TryRestoreChunk(Vector2i coord, LevelChunk? snapshot) =>
        TrySetChunk(coord, snapshot, heightChanged: true, surfaceChanged: true);

    /// <summary>Bulk-loads chunks (e.g. from disk or bake) and flags a full GPU upload.</summary>
    public void LoadChunks(IEnumerable<LevelChunk> chunks)
    {
        _chunks.Clear();
        _chunkRevisions.Clear();
        var rev = Interlocked.Increment(ref _revision);
        var count = 0;
        EditedChunkBounds? eb = null;
        foreach (var chunk in chunks)
        {
            if (count >= MaxChunks)
                throw new InvalidOperationException($"Level exceeds maximum of {MaxChunks} chunks.");
            if (!CanEditChunk(chunk.Coord))
                throw new InvalidOperationException($"Chunk {chunk.Coord} is outside fixed level bounds.");
            if (!chunk.IsEmpty)
            {
                if (_chunks.TryAdd(chunk.Coord, chunk))
                    count++;
                else
                    _chunks[chunk.Coord] = chunk;
                _chunkRevisions[chunk.Coord] = rev;
                eb = eb is null
                    ? new EditedChunkBounds(chunk.Coord.X, chunk.Coord.Y, chunk.Coord.X, chunk.Coord.Y)
                    : eb.Expand(chunk.Coord);
            }
        }
        Volatile.Write(ref _editedBounds, eb);
        Volatile.Write(ref _chunkCount, count);
        Volatile.Write(ref _hasChunkRevisions, count > 0 ? 1 : 0);
        Volatile.Write(ref _globalRevision, rev);
        Interlocked.Increment(ref _structureRevision);
        lock (_dirtyLock)
        {
            _gpuDirtyChunks.Clear();
            _dirtyRects.Clear();
            _gpuNeedsFullRebuild = true;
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
        lock (_dirtyLock)
        {
            _gpuDirtyChunks.Clear();
            _dirtyRects.Clear();
            _gpuNeedsFullRebuild = true;
        }
    }

    internal void DrainDirtyRects(List<LevelDirtyRect> target)
    {
        lock (_dirtyLock)
        {
            if (_dirtyRects.Count == 0) return;
            target.AddRange(_dirtyRects);
            _dirtyRects.Clear();
        }
    }

    internal bool DrainGpuDirty(HashSet<Vector2i> dirtyChunks)
    {
        lock (_dirtyLock)
        {
            var full = _gpuNeedsFullRebuild;
            _gpuNeedsFullRebuild = false;
            dirtyChunks.Clear();
            if (!full && _gpuDirtyChunks.Count > 0)
            {
                foreach (var c in _gpuDirtyChunks)
                    dirtyChunks.Add(c);
            }
            _gpuDirtyChunks.Clear();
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
        if (!_chunks.TryGetValue(new Vector2i(cx, cz), out var chunk) || !chunk.HasHeightEdits)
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
            if (!_chunks.TryGetValue(new Vector2i(cx, cz), out var chunk) || !chunk.HasHeightEdits)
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
        if (!_chunks.TryGetValue(new Vector2i(cx, cz), out var chunk) || !chunk.HasSurfaceEdits)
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
    ///     <see cref="Bounds" />, <see cref="Outside" /> and the chunks.
    /// </summary>
    public void CopyContentTo(Level target)
    {
        target.Id = Id;
        target.Name = Name;
        target.Author = Author;
        target.Description = Description;
        target.WorldPartition = WorldPartition;
        target.HeightRange = HeightRange;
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
        target.PrefabInstances.AddRange(PrefabInstances);
        target.VegetationExclusions.AddRange(VegetationExclusions);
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
        var heightRange = sourceWorld.Level?.HeightRange ?? new LevelHeightRange();
        var baked = new Level
        {
            Name = name,
            Bounds = bounds,
            Outside = outside,
            HeightRange = heightRange,
            Generator = LevelGenerator.Flat,
            Seed = sourceWorld.Seed,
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

        baked.LoadChunks(chunks);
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
