using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>16-byte aligned AoS grass patch descriptor (32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GrassPatchGpu
{
    public Vector4 CenterAndRadius; // xyz = patch center, w = patch radius
    public Vector4 NormalAndSeed;   // xyz = terrain normal, w = uint seed bitcast to float
}

[StructLayout(LayoutKind.Sequential)]
internal struct GrassDrawUniforms
{
    public VistaFeatures VistaFeatures;
    public float PatchPixelScale;
    public float MinPatchPixels;
    public int TerrainSeed;
    public Vector4 LodDistances;
    public Vector4 BladeParams;
    public uint PatchCount;
    public uint GroupStrideX;
    public uint LodLevel;
    public VegetationFeatures Features;
    public Vector4 SeasonParams;
}

/// <summary>Visible distant chunk handed off from CPU grass culling to <see cref="ChunkProxySystem" />.</summary>
internal readonly record struct DistantChunkEntry(Vector2i Coord, float NearestDist, float ScreenFootprintPx);

/// <summary>Live CPU-culled grass statistics for the debug overlay.</summary>
public readonly record struct GpuGrassStats(
    int Lod0Patches,
    int Lod1Patches,
    int Lod2Patches,
    int DistantProxyChunks,
    int CachedGrassChunks,
    int PendingBuilds);

/// <summary>
///     Rolling-window AMD GPUOpen mesh-shader procedural grass for an infinite streaming world.
///     Maintains a bounded LRU cache of splat-culled 32 m grass chunks around the camera,
///     streams new chunks asynchronously on background threads, and hands off mid-field chunks
///     to <see cref="ChunkProxySystem" /> as distant blades fade.
/// </summary>
public sealed class GpuGrass : ICustomGeometry3D, IDisposable
{
    private const uint NoCascade = uint.MaxValue;
    private const int PatchesPerChunkSide = 25; // 1.45 m base cells -> ~240 blades/m² dense foreground with all 16 sub-cells
    private const float PatchCellSize = World.ChunkSize / PatchesPerChunkSide;
    private const float PatchRadius = PatchCellSize * 0.72f;
    private const float SubCellSize = PatchCellSize * 0.25f;
    private const float SubCellRadius = SubCellSize * 0.92f;
    private const int MaxGroupsPerDim = 65535;
    private const int GrassChunkRadius = (int)(MaxLod2Cutoff / World.ChunkSize) + 1;
    private const int ProxyChunkRadius = (int)(ProxyCutoff / World.ChunkSize) + 1;
    private const int SpawnWarmRadius = 5;
    private const int MaxCachedGrassChunks = 2 * (GrassChunkRadius * 2 + 1) * (GrassChunkRadius * 2 + 1);

    public const float DetailInnerEnd = 16f;
    public const float DetailOuterEnd = 36f;
    public const float Lod0End = 26f;
    public const float Lod1End = 58f;
    // The grass cache and chunk radius are sized for this; the draw distance setting only goes below it.
    public const float MaxLod2Cutoff = 255f;
    // ponytail: static so ChunkProxySystem and GpuTerrain keep reading it as before; one grass system per process.
    public static float Lod2Cutoff { get; set; } = MaxLod2Cutoff;
    // Stays above Lod1End, where LOD 2 starts.
    public static float Lod2StartFade => Lod2Cutoff - 45f;
    public const float ProxyFadeStart = 320f;
    public const float ProxyFadeEnd = 400f;
    public const float ProxyCutoff = ProxyFadeEnd + 5f;
    public const float MinPatchFootprintPx = 5.5f;

    private const float BaseBladeHeight = 0.74f;
    private const float BaseBladeWidth = 0.027f;
    private const float BladeFlexibility = 0.44f;

    // All 16 spatially interleaved 4x4 Bayer sub-cells (zero missing corners -> zero repeating corridors!).
    private static readonly (int X, int Z, uint Rank)[] DetailSubCells =
    [
        (0, 0, 1), (2, 2, 2), (0, 2, 3), (2, 0, 4),
        (1, 1, 5), (3, 3, 6), (1, 3, 7), (3, 1, 8),
        (0, 1, 9), (2, 3, 10), (2, 1, 11), (0, 3, 12),
        (1, 0, 13), (3, 2, 14), (3, 0, 15), (1, 2, 16)
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public uint FirstBatch;
        public uint Cascade;
    }

    private sealed class ChunkGrassData
    {
        public required Vector2i Coord;
        public required Vector3 BoundsCenter;
        public required float BoundsRadius;
        public required GrassPatchGpu[] Patches;
        public required bool HasAnyGrass;
        public long Revision;
        public long LevelGeneration;
        public long LastUsedFrame;
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly GpuTerrain _terrain;

    private static readonly int MaxPendingBuilds = Math.Max(4, Environment.ProcessorCount / 2);

    // Height bounds of the chunks past the blades, for the level and revision they were worked out for.
    private readonly Dictionary<Vector2i, (float Min, float Max)> _heightBounds = new(MaxCachedHeightBounds);
    private const int MaxCachedHeightBounds = 4096;
    private (long Generation, long Revision) _heightBoundsFor;
    private readonly Dictionary<(Vector2i Coord, VistaFeatures Features), ChunkGrassData> _chunkCache = new(MaxCachedGrassChunks);
    private readonly HashSet<(Vector2i Coord, long Generation, long LevelGeneration)> _buildQueued = [];
    private readonly ConcurrentQueue<(Vector2i Coord, PlacementRequest Request, long LevelGeneration, ChunkGrassData? Data)> _completedBuilds = new();
    private PlacementRequest? _stagedRequest;
    private Vector2i _stagedCenter;
    private int _pendingBuilds;
    private long _frame;

    private readonly Pipeline _lod0Depth;
    private readonly Pipeline _lod0DepthOnly;
    private readonly Pipeline _lod0Forward;
    private readonly Pipeline _lod1Depth;
    private readonly Pipeline _lod1DepthOnly;
    private readonly Pipeline _lod1Forward;
    private readonly Pipeline _lod2Depth;
    private readonly Pipeline _lod2DepthOnly;
    private readonly Pipeline _lod2Forward;

    private readonly GpuBuffer<GrassPatchGpu> _lod0Buffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuBuffer<GrassPatchGpu> _lod1Buffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuBuffer<GrassPatchGpu> _lod2Buffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    private GrassPatchGpu[] _lod0Staging = new GrassPatchGpu[2048];
    private GrassPatchGpu[] _lod1Staging = new GrassPatchGpu[4096];
    private GrassPatchGpu[] _lod2Staging = new GrassPatchGpu[8192];
    private int _lod0Count;
    private int _lod1Count;
    private int _lod2Count;

    // LOD2 patches thinned to 8 blades, which share mesh groups in fours.
    private const int FarPatchesPerGroup = 4;
    private readonly GpuBuffer<GrassPatchGpu> _lod2FarBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private GrassPatchGpu[] _lod2FarStaging = new GrassPatchGpu[8192];
    private int _lod2FarCount;
    private float _lod2FarStart;

    private readonly List<DistantChunkEntry> _distantChunks = new(256);
    private readonly List<DistantChunkEntry> _stagedDistantChunks = new(256);

    internal GpuGrass(World world, WindField wind, GpuTerrain terrain, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _terrain = terrain;

        var lod0DepthShader = shaders.GetOrLoad("Assets/Shaders/grass_lod0_depth");
        var lod0DepthOnlyShader = shaders.GetOrLoad("Assets/Shaders/grass_lod0_depth_only");
        var lod0ForwardShader = shaders.GetOrLoad("Assets/Shaders/grass_lod0_forward");
        var lod1DepthShader = shaders.GetOrLoad("Assets/Shaders/grass_lod1_depth");
        var lod1DepthOnlyShader = shaders.GetOrLoad("Assets/Shaders/grass_lod1_depth_only");
        var lod1ForwardShader = shaders.GetOrLoad("Assets/Shaders/grass_lod1_forward");
        var lod2DepthShader = shaders.GetOrLoad("Assets/Shaders/grass_lod2_depth");
        var lod2DepthOnlyShader = shaders.GetOrLoad("Assets/Shaders/grass_lod2_depth_only");
        var lod2ForwardShader = shaders.GetOrLoad("Assets/Shaders/grass_lod2_forward");

        _lod0Depth = CreateDepthPipeline(lod0DepthShader);
        _lod0DepthOnly = CreateDepthPipeline(lod0DepthOnlyShader);
        _lod0Forward = CreateForwardPipeline(lod0ForwardShader);
        _lod1Depth = CreateDepthPipeline(lod1DepthShader);
        _lod1DepthOnly = CreateDepthPipeline(lod1DepthOnlyShader);
        _lod1Forward = CreateForwardPipeline(lod1ForwardShader);
        _lod2Depth = CreateDepthPipeline(lod2DepthShader);
        _lod2DepthOnly = CreateDepthPipeline(lod2DepthOnlyShader);
        _lod2Forward = CreateForwardPipeline(lod2ForwardShader);

        // Pre-warm the immediate spawn ring in parallel (<15 ms) so Frame 1 already renders lush grass.
        var spawnCx = (int)MathF.Floor(world.SpawnPosition.X / World.ChunkSize);
        var spawnCz = (int)MathF.Floor(world.SpawnPosition.Y / World.ChunkSize);
        var initCoords = new List<Vector2i>((SpawnWarmRadius * 2 + 1) * (SpawnWarmRadius * 2 + 1));
        for (var dz = -SpawnWarmRadius; dz <= SpawnWarmRadius; dz++)
        for (var dx = -SpawnWarmRadius; dx <= SpawnWarmRadius; dx++)
            initCoords.Add(new Vector2i(spawnCx + dx, spawnCz + dz));

        var placement = world.ActivePlacement;
        var levelGen = world.LevelGeneration;
        var built = new ChunkGrassData?[initCoords.Count];
        Parallel.For(0, initCoords.Count, i => built[i] = BuildChunkGrass(initCoords[i], placement, levelGen));
        foreach (var data in built)
            if (data is not null)
                _chunkCache[(data.Coord, placement.Features)] = data;
    }

    internal void ResetForLevelSwitch()
    {
        _chunkCache.Clear();
        _buildQueued.Clear();
        _stagedRequest = null;
        _lod0Count = _lod1Count = _lod2Count = _lod2FarCount = 0;
        _distantChunks.Clear();
        _stagedDistantChunks.Clear();
    }

    /// <summary>Visible mid-field chunks handed off to <see cref="ChunkProxySystem" />.</summary>
    internal IReadOnlyList<DistantChunkEntry> DistantChunks => _distantChunks;

    /// <summary>Live CPU-culled grass statistics.</summary>
    public GpuGrassStats LastStats { get; private set; }

    /// <summary>CPU time (ms) spent culling, sub-splitting near rings, and uploading LOD0/1/2 patch buffers last frame.</summary>
    public double LastCpuPrepareMs { get; private set; }

    internal IReadOnlyList<DistantChunkEntry> StagedDistantChunks => _stagedDistantChunks;

    private static Vector2i CameraChunk(Vector3 camera) => new(
        (int)MathF.Floor(camera.X / World.ChunkSize), (int)MathF.Floor(camera.Z / World.ChunkSize));

    internal bool PlacementReady(PlacementRequest request, Vector3 camera) =>
        _stagedRequest == request && _stagedCenter == CameraChunk(camera);

    public static Vector4 HandoffParameters(in Render3DContext ctx, bool grassEnabled = true)
    {
        var patchScale = PatchCellSize * (ctx.ScreenProj.Y * ctx.ScreenProj.W * 0.5f);
        // Keep the 1.4× footprint feather beyond the blade range at any render resolution or FOV.
        var minPixels = Math.Min(MinPatchFootprintPx, patchScale / ((Lod2Cutoff + 4.5f) * 1.4f));
        return new Vector4(Lod2StartFade, Lod2Cutoff, minPixels, grassEnabled ? patchScale : 0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var t0 = Stopwatch.GetTimestamp();
        _frame++;
        _lod0Count = 0;
        _lod1Count = 0;
        _lod2Count = 0;
        _lod2FarCount = 0;
        // Past this, lod2BladeBudget in grass_common.slang gives every patch 8 blades.
        _lod2FarStart = Lod2StartFade * Math.Clamp(ctx.ScreenProj.Y / 1440f, 0.52f, 1f) + 0.5f;
        _distantChunks.Clear();
        _stagedDistantChunks.Clear();

        var levelGen = _world.LevelGeneration;
        while (_completedBuilds.TryDequeue(out var ready))
        {
            _buildQueued.Remove((ready.Coord, ready.Request.Generation, ready.LevelGeneration));
            Interlocked.Decrement(ref _pendingBuilds);
            if (!_world.Accepts(ready.Request) || ready.Data is not { } data) continue;
            if (ready.LevelGeneration != levelGen || data.Revision != _world.GetNeighborhoodRevision(ready.Coord)) continue;
            data.LastUsedFrame = _frame;
            _chunkCache[(ready.Coord, ready.Request.Features)] = data;
        }

        Span<Vector4> planes = stackalloc Vector4[6];
        ExtractFrustumPlanes(ctx.ViewProjection, planes);

        var camPos = ctx.Camera.Position;
        var handoff = HandoffParameters(ctx);
        var camChunk = CameraChunk(camPos);
        var active = _world.ActivePlacement;
        var pending = _world.PendingPlacement;
        var stagedReady = pending is not null;
        var feather = (_world.FrameFeatures & VistaFeatures.L2Feathering) != 0;

        var boundsFor = (levelGen, _world.Level?.Revision ?? 0L);
        if (_heightBoundsFor != boundsFor || _heightBounds.Count >= MaxCachedHeightBounds)
        {
            _heightBounds.Clear();
            _heightBoundsFor = boundsFor;
        }

        // 2. Iterate the camera-centered streaming window.
        for (var dz = -ProxyChunkRadius; dz <= ProxyChunkRadius; dz++)
        for (var dx = -ProxyChunkRadius; dx <= ProxyChunkRadius; dx++)
        {
            var coord = camChunk + new Vector2i(dx, dz);
            if (_world.IsChunkOutsideVoid(coord)) continue;
            var originX = coord.X * World.ChunkSize;
            var originZ = coord.Y * World.ChunkSize;
            var horizDist = MathF.Sqrt((originX + 16f - camPos.X) * (originX + 16f - camPos.X)
                                     + (originZ + 16f - camPos.Z) * (originZ + 16f - camPos.Z));
            if (horizDist > ProxyCutoff + 32f) continue;

            // A whole chunk can use the inexpensive proxy path outside the blade band.
            if (horizDist < Lod2Cutoff + 32f && Math.Abs(dx) <= GrassChunkRadius && Math.Abs(dz) <= GrassChunkRadius)
            {
                if (GetOrQueue(coord, active) is { } chunk)
                    CollectNear(chunk, camPos, planes, handoff, feather, _distantChunks, drawGrass: true);

                if (pending is not null)
                {
                    if (GetOrQueue(coord, pending) is { } candidate)
                        CollectNear(candidate, camPos, planes, handoff, feather, _stagedDistantChunks, drawGrass: false);
                    else
                        stagedReady = false;
                }
            }
            else
            {
                // Mid-field chunks only need coarse bounds for the proxy handoff.
                if (!_heightBounds.TryGetValue(coord, out var bounds))
                    _heightBounds[coord] = bounds = _world.EstimateChunkHeightBounds(coord);
                var (minH, maxH) = bounds;
                var minY = minH - 0.5f;
                var maxY = maxH + 1.2f;
                var center = new Vector3(originX + World.ChunkSize * 0.5f, (minY + maxY) * 0.5f, originZ + World.ChunkSize * 0.5f);
                var half = new Vector3(World.ChunkSize * 0.5f, (maxY - minY) * 0.5f, World.ChunkSize * 0.5f);
                var radius = half.Length;
                if (!SphereInFrustum(center, radius, planes)) continue;

                var chunkDist = (center - camPos).Length;
                var nearestDist = MathF.Max(chunkDist - radius, 0.5f);
                if (nearestDist >= ProxyCutoff) continue;
                var entry = new DistantChunkEntry(coord, nearestDist, handoff.W / nearestDist);
                _distantChunks.Add(entry);
                if (pending is not null) _stagedDistantChunks.Add(entry);
            }
        }

        _stagedRequest = stagedReady ? pending : null;
        _stagedCenter = camChunk;

        // Fill the proxy atlas nearest-first so its slots cover the blade fade before the far fade.
        _distantChunks.Sort(static (a, b) => a.NearestDist.CompareTo(b.NearestDist));

        // 3. Keep grass chunk LRU cache O(1) as the player travels infinitely.
        if (_chunkCache.Count > MaxCachedGrassChunks)
            PruneOldGrassChunks();

        if (_lod0Count > 0) _lod0Buffer.SetData(_lod0Staging.AsSpan(0, _lod0Count));
        if (_lod1Count > 0) _lod1Buffer.SetData(_lod1Staging.AsSpan(0, _lod1Count));
        if (_lod2Count > 0) _lod2Buffer.SetData(_lod2Staging.AsSpan(0, _lod2Count));
        if (_lod2FarCount > 0) _lod2FarBuffer.SetData(_lod2FarStaging.AsSpan(0, _lod2FarCount));

        LastCpuPrepareMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        LastStats = new GpuGrassStats(
            _lod0Count, _lod1Count, _lod2Count + _lod2FarCount,
            _distantChunks.Count, _chunkCache.Count, Volatile.Read(ref _pendingBuilds));
    }

    private ChunkGrassData? GetOrQueue(Vector2i coord, PlacementRequest request)
    {
        var wantedRev = _world.GetNeighborhoodRevision(coord);
        var levelGen = _world.LevelGeneration;
        ChunkGrassData? cached = null;
        if (_chunkCache.TryGetValue((coord, request.Features), out var chunk))
        {
            chunk.LastUsedFrame = _frame;
            if (chunk.Revision == wantedRev && chunk.LevelGeneration == levelGen)
                return chunk;
            // Keep drawing the old chunk while rebuilding the edited one (no flicker).
            cached = chunk;
        }

        if (Volatile.Read(ref _pendingBuilds) < MaxPendingBuilds
            && _buildQueued.Add((coord, request.Generation, levelGen)))
        {
            Interlocked.Increment(ref _pendingBuilds);
            _ = Task.Run(() =>
            {
                ChunkGrassData? built = null;
                try
                {
                    built = BuildChunkGrass(coord, request, levelGen);
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
                {
                }
                finally
                {
                    _completedBuilds.Enqueue((coord, request, levelGen, built));
                }
            });
        }
        return cached;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void CollectNear(ChunkGrassData chunk, Vector3 camPos, ReadOnlySpan<Vector4> planes,
        Vector4 handoff, bool feather, List<DistantChunkEntry> distant, bool drawGrass)
    {
        if (!chunk.HasAnyGrass || !SphereInFrustum(chunk.BoundsCenter, chunk.BoundsRadius, planes)) return;

        var chunkDist = (chunk.BoundsCenter - camPos).Length;
        var nearest = MathF.Max(chunkDist - chunk.BoundsRadius, 0.5f);
        var farthest = chunkDist + chunk.BoundsRadius;
        var footprint = handoff.W / nearest;
        var proxy = new DistantChunkEntry(chunk.Coord, nearest, footprint);

        if (nearest >= Lod2Cutoff || footprint < handoff.Z)
        {
            if (nearest < ProxyCutoff) distant.Add(proxy);
            return;
        }

        if (farthest > Lod2StartFade - 4f || feather && handoff.W / farthest < handoff.Z * 1.4f)
            distant.Add(proxy);

        if (!drawGrass) return;
        foreach (ref readonly var patch in chunk.Patches.AsSpan())
        {
            var pCenter = patch.CenterAndRadius.Xyz;
            if (!SphereInFrustum(pCenter, PatchRadius + 0.9f, planes)) continue;

            var d = (pCenter - camPos).Length;
            if (d >= Lod2Cutoff + 4.5f) continue;
            if (handoff.W / MathF.Max(d, 0.5f) < handoff.Z) continue;

            if (d < Lod0End)
                Append(ref _lod0Staging, ref _lod0Count, patch);
            else if (d < Lod1End)
                Append(ref _lod1Staging, ref _lod1Count, patch);
            else if (d < _lod2FarStart)
                Append(ref _lod2Staging, ref _lod2Count, patch);
            else
                Append(ref _lod2FarStaging, ref _lod2FarCount, patch);

            if (d < DetailOuterEnd + 3.5f)
                EmitNestedDetailPatches(in patch, camPos, planes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ChunkGrassData? BuildChunkGrass(Vector2i coord, PlacementRequest request, long levelGen)
    {
        request.Token.ThrowIfCancellationRequested();
        var revBefore = _world.GetNeighborhoodRevision(coord);
        if (_world.IsChunkOutsideVoid(coord))
        {
            return new ChunkGrassData
            {
                Coord = coord,
                BoundsCenter = Vector3.Zero,
                BoundsRadius = 0f,
                Patches = [],
                HasAnyGrass = false,
                Revision = revBefore,
                LevelGeneration = levelGen
            };
        }
        var chunk = _world.GetChunk(coord, request.Features);
        var origin = chunk.Origin;
        var patches = new List<GrassPatchGpu>(PatchesPerChunkSide * PatchesPerChunkSide);

        for (var pz = 0; pz < PatchesPerChunkSide; pz++)
        for (var px = 0; px < PatchesPerChunkSide; px++)
        {
            var wx = origin.X + (px + 0.5f) * PatchCellSize;
            var wz = origin.Z + (pz + 0.5f) * PatchCellSize;

            if (px == 0) request.Token.ThrowIfCancellationRequested();
            // The GPU does the final per-blade test. Keep border patches with any grass around their centers.
            var eligibilityRadius = request.Features == VistaFeatures.None ? PatchRadius : PatchRadius * 1.6f;
            if (!CanGrow(wx, wz, center: true) &&
                !CanGrow(wx - eligibilityRadius, wz) && !CanGrow(wx + eligibilityRadius, wz) &&
                !CanGrow(wx, wz - eligibilityRadius) && !CanGrow(wx, wz + eligibilityRadius))
                continue;

            var normal = _world.NormalAt(wx, wz);
            var seed = unchecked(((uint)(coord.X * PatchesPerChunkSide + px) * 374761393u
                                + (uint)(coord.Y * PatchesPerChunkSide + pz) * 668265263u + 0x51C39B21u) & 0x07FFFFFFu);
            var jx = (((seed * 747796405u) >> 24) * (1f / 255f) - 0.5f) * (PatchCellSize * 0.45f);
            var jz = ((((seed ^ 0x6C8E9CF5u) * 277803737u) >> 24) * (1f / 255f) - 0.5f) * (PatchCellSize * 0.45f);
            var jwx = wx + jx;
            var jwz = wz + jz;

            patches.Add(new GrassPatchGpu
            {
                CenterAndRadius = new Vector4(jwx, _world.HeightAt(jwx, jwz), jwz, PatchRadius),
                NormalAndSeed = new Vector4(normal, BitConverter.UInt32BitsToSingle(seed))
            });
        }

        var minY = chunk.MinHeight - 0.5f;
        var maxY = chunk.MaxHeight + 1.2f;
        var center = new Vector3(origin.X + World.ChunkSize * 0.5f, (minY + maxY) * 0.5f, origin.Z + World.ChunkSize * 0.5f);
        var half = new Vector3(World.ChunkSize * 0.5f, (maxY - minY) * 0.5f, World.ChunkSize * 0.5f);

        if (_world.GetNeighborhoodRevision(coord) != revBefore || _world.LevelGeneration != levelGen)
            return null;

        return new ChunkGrassData
        {
            Coord = coord,
            BoundsCenter = center,
            BoundsRadius = half.Length,
            Patches = [.. patches],
            HasAnyGrass = patches.Count > 0,
            Revision = revBefore,
            LevelGeneration = levelGen
        };

        bool CanGrow(float x, float z, bool center = false) =>
            center || request.Features != VistaFeatures.None
                ? _world.GrassDensityAt(x, z, request.Features) >= 0.04f
                : _world.SurfaceAt(x, z) is SurfaceType.Grass or SurfaceType.Tree;
    }

    private void PruneOldGrassChunks()
    {
        var list = _chunkCache.ToArray();
        Array.Sort(list, static (a, b) => a.Value.LastUsedFrame.CompareTo(b.Value.LastUsedFrame));
        var removeCount = list.Length - (MaxCachedGrassChunks * 3 / 4);
        for (var i = 0; i < removeCount && list[i].Value.LastUsedFrame != _frame; i++)
            _chunkCache.Remove(list[i].Key);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EmitNestedDetailPatches(in GrassPatchGpu parent, Vector3 camPos, ReadOnlySpan<Vector4> planes)
    {
        var baseX = parent.CenterAndRadius.X - PatchCellSize * 0.5f;
        var baseZ = parent.CenterAndRadius.Z - PatchCellSize * 0.5f;
        var parentY = parent.CenterAndRadius.Y;
        var parentSeed = BitConverter.SingleToUInt32Bits(parent.NormalAndSeed.W) & 0x07FFFFFFu;
        var normal = parent.NormalAndSeed.Xyz;
        var cellNearDist = (parent.CenterAndRadius.Xyz - camPos).Length - PatchRadius;

        foreach (var (sx, sz, rank) in DetailSubCells)
        {
            if (rank > _world.GrassDetailRanks) break;
            var tRank = (rank - 1u) * (1f / 15f);
            var fadeEnd = float.Lerp(DetailOuterEnd, DetailInnerEnd, tRank);
            if (cellNearDist > fadeEnd + 2.8f) break;

            var subSeed = (parentSeed ^ (uint)((sz * 4 + sx + 1) * 0x9E3779B9u + 0x3C6EF372u)) & 0x07FFFFFFu;
            var jx = (((subSeed * 747796405u) >> 24) * (1f / 255f) - 0.5f) * (SubCellSize * 0.55f);
            var jz = ((((subSeed ^ 0x51C39B21u) * 277803737u) >> 24) * (1f / 255f) - 0.5f) * (SubCellSize * 0.55f);
            var wx = baseX + (sx + 0.5f) * SubCellSize + jx;
            var wz = baseZ + (sz + 0.5f) * SubCellSize + jz;
            var center = new Vector3(wx, parentY, wz);
            var subDist = (center - camPos).Length;
            if (subDist > fadeEnd + 2.8f) continue;

            if (!SphereInFrustum(center, SubCellRadius + 0.85f, planes)) continue;

            var packed = (rank << 27) | subSeed;
            var subPatch = new GrassPatchGpu
            {
                CenterAndRadius = new Vector4(wx, parentY, wz, SubCellRadius),
                NormalAndSeed = new Vector4(normal, BitConverter.UInt32BitsToSingle(packed))
            };

            if (subDist < Lod0End)
                Append(ref _lod0Staging, ref _lod0Count, subPatch);
            else
                Append(ref _lod1Staging, ref _lod1Count, subPatch);
        }
    }

    public void DrawDepth(ICommandList cmd, in Render3DContext ctx)
    {
        DrawBucket(cmd, ctx, ctx.WritesNormalRoughness ? _lod0Depth : _lod0DepthOnly, _lod0Buffer, _lod0Count, 0u, NoCascade);
        DrawBucket(cmd, ctx, ctx.WritesNormalRoughness ? _lod1Depth : _lod1DepthOnly, _lod1Buffer, _lod1Count, 1u, NoCascade);
        DrawBucket(cmd, ctx, ctx.WritesNormalRoughness ? _lod2Depth : _lod2DepthOnly, _lod2Buffer, _lod2Count, 2u, NoCascade);
        DrawBucket(cmd, ctx, ctx.WritesNormalRoughness ? _lod2Depth : _lod2DepthOnly, _lod2FarBuffer, _lod2FarCount, 2u, NoCascade,
            patchesPerGroup: FarPatchesPerGroup);
    }

    public void DrawShadow(ICommandList cmd, in Render3DContext ctx, int cascade)
    {
        // Grass receives cascaded tree/terrain shadows cleanly without harsh thin-blade self-shadow acne.
    }

    public void DrawForward(ICommandList cmd, in Render3DContext ctx)
    {
        DrawBucket(cmd, ctx, _lod0Forward, _lod0Buffer, _lod0Count, 0u, NoCascade, forward: true);
        DrawBucket(cmd, ctx, _lod1Forward, _lod1Buffer, _lod1Count, 1u, NoCascade, forward: true);
        DrawBucket(cmd, ctx, _lod2Forward, _lod2Buffer, _lod2Count, 2u, NoCascade, forward: true);
        DrawBucket(cmd, ctx, _lod2Forward, _lod2FarBuffer, _lod2FarCount, 2u, NoCascade, forward: true,
            patchesPerGroup: FarPatchesPerGroup);
    }

    private void DrawBucket(
        ICommandList cmd,
        in Render3DContext ctx,
        Pipeline pipeline,
        GpuBuffer<GrassPatchGpu> patchBuffer,
        int patchCount,
        uint lodLevel,
        uint cascade,
        bool forward = false,
        int patchesPerGroup = 1)
    {
        if (patchCount <= 0) return;

        var groups = (patchCount + patchesPerGroup - 1) / patchesPerGroup;
        var groupsX = Math.Min(groups, MaxGroupsPerDim);
        var groupsY = (groups + MaxGroupsPerDim - 1) / MaxGroupsPerDim;

        var handoff = HandoffParameters(ctx);
        var drawUniforms = new GrassDrawUniforms
        {
            VistaFeatures = _world.FrameFeatures,
            PatchPixelScale = handoff.W,
            MinPatchPixels = handoff.Z,
            TerrainSeed = _world.Seed,
            LodDistances = new Vector4(DetailInnerEnd, DetailOuterEnd, Lod2StartFade, Lod2Cutoff),
            BladeParams = new Vector4(BaseBladeHeight, BaseBladeWidth, BladeFlexibility, ctx.Time),
            PatchCount = (uint)patchCount,
            GroupStrideX = MaxGroupsPerDim,
            LodLevel = lodLevel,
            Features = _world.Vegetation,
            // y: the forward shaders evaluate last frame's wind only for an upscaler, as it costs a second wind sample.
            SeasonParams = new Vector4(_world.Season, forward && ctx.Upscaling ? 1f : 0f, patchesPerGroup, 0f)
        };
        var windParams = _wind.CurrentParams;
        var push = new DrawPush { FirstBatch = 0u, Cascade = cascade };

        cmd.SetPipeline(pipeline);
        cmd.SetStorageBuffer(10, patchBuffer, writable: false);
        cmd.PushUniforms(11, in drawUniforms);
        cmd.PushUniforms(12, in windParams);
        cmd.SetTexture(13, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(14, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(15, _terrain.SplatAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(19, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        if (forward)
        {
            // Last frame's wind, for motion vectors.
            var prevWindParams = _wind.PreviousParams;
            cmd.PushUniforms(17, in prevWindParams);
            cmd.SetTexture(18, _wind.PreviousCascade0Texture, Sampler.LinearMipmapRepeat);
            cmd.SetTexture(20, _wind.PreviousCascade1Texture, Sampler.LinearMipmapRepeat);
        }
        cmd.PushConstants(in push);
        cmd.DrawMeshTasks(groupsX, groupsY, 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Append(ref GrassPatchGpu[] arr, ref int count, in GrassPatchGpu item)
    {
        if (count >= arr.Length) Array.Resize(ref arr, arr.Length * 2);
        arr[count++] = item;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ExtractFrustumPlanes(in Matrix4 vp, Span<Vector4> planes)
    {
        var c0 = vp.Column0;
        var c1 = vp.Column1;
        var c2 = vp.Column2;
        var c3 = vp.Column3;
        planes[0] = NormalizePlane(c3 + c0);
        planes[1] = NormalizePlane(c3 - c0);
        planes[2] = NormalizePlane(c3 + c1);
        planes[3] = NormalizePlane(c3 - c1);
        planes[4] = NormalizePlane(c2);      // reversed-Z far
        planes[5] = NormalizePlane(c3 - c2); // reversed-Z near
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector4 NormalizePlane(Vector4 p)
    {
        var len = p.Xyz.Length;
        return len > 1e-6f ? p / len : p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool SphereInFrustum(Vector3 center, float radius, ReadOnlySpan<Vector4> planes)
    {
        for (var i = 0; i < planes.Length; i++)
        {
            var pl = planes[i];
            if (Vector3.Dot(pl.Xyz, center) + pl.W < -radius) return false;
        }
        return true;
    }

    private static Pipeline CreateDepthPipeline(Shader shader) => new(new PipelineDescription(shader, [], BlendMode.Opaque)
    {
        Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
        Raster = new RasterState(CullMode.None)
    });

    private static Pipeline CreateForwardPipeline(Shader shader) => new(new PipelineDescription(shader, [], BlendMode.Opaque)
    {
        Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
        Raster = new RasterState(CullMode.None)
    });

    public void Dispose()
    {
        _lod0Buffer.Dispose();
        _lod1Buffer.Dispose();
        _lod2Buffer.Dispose();
        _lod2FarBuffer.Dispose();
    }
}
