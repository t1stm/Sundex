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
    public Vector4 NormalAndSeed;   // xyz = terrain normal, as long as its grass is tall, w = uint seed bitcast to float
}

[StructLayout(LayoutKind.Sequential)]
internal struct GrassCullUniforms
{
    [InlineArray(6)]
    public struct FrustumPlanes
    {
        private Vector4 _first;
    }

    public FrustumPlanes Planes;
    public Vector4 CameraAndFarStart;
    public Vector4 LodEnds;
    public Vector4 Detail;
    public Vector4 Handoff;
    public Vector4 PatchSizes;
    public Matrix4 OcclusionViewProj;
    public Vector4 OcclusionInfo; // the depth pyramid's width, height and mip count; all 0 without one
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
    public uint BucketOrChunkCount;
    public uint Unused;
    public uint LodLevel;
    public VegetationFeatures Features;
    public Vector4 SeasonParams;
}

/// <summary>Visible distant chunk handed off from CPU grass culling to <see cref="ChunkProxySystem" />.</summary>
internal readonly record struct DistantChunkEntry(Vector2i Coord, float NearestDist, float ScreenFootprintPx);

/// <summary>Grass drawn a few frames ago, and the chunks behind it.</summary>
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
        public int PoolSlot = -1; // where _patchPool holds Patches, once they were first drawn
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly GpuTerrain _terrain;
    private readonly ShaderPool _shaders;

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
    private readonly Pipeline _lod0VisFallback;
    private readonly LitPipeline _lod0Forward;
    private readonly Pipeline _lod1Depth;
    private readonly Pipeline _lod1DepthOnly;
    private readonly Pipeline _lod1VisFallback;
    private readonly LitPipeline _lod1Forward;
    private readonly Pipeline _lod2Depth;
    private readonly Pipeline _lod2DepthOnly;
    private readonly Pipeline _lod2VisFallback;
    private readonly LitPipeline _lod2Forward;

    private const int Buckets = 4;
    private const int BucketCapacity = 65535; // GrassBucketCapacity in grass_common.slang
    private const int FarBucket = 3; // LOD 2 patches thinned to 8 blades, which share mesh groups in fours
    private const int FarPatchesPerGroup = 4;
    private const int DrawArgsBytes = 4 * sizeof(uint); // the group counts of a bucket's draw, then its patch count
    private const int MaxPatchesPerChunk = PatchesPerChunkSide * PatchesPerChunkSide;
    private const int PatchBytes = 32;

    // Every drawn chunk's patches, a slot for each. grass_cull sorts the visible ones into the buckets of _visiblePatches.
    private readonly GpuOnlyBuffer _patchPool;
    private readonly Stack<int> _freePoolSlots;
    private readonly GpuBuffer<GrassPatchGpu> _arrivedPatches = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly List<GrassPatchGpu> _arrivals = [];
    private readonly List<(int PoolSlot, int First, int Count)> _arrivedChunks = [];
    private readonly GpuBuffer<Vector2i> _visibleChunkBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly List<Vector2i> _visibleChunks = []; // each one's first patch in the pool, and how many
    private readonly GpuOnlyBuffer _visiblePatches = new(BufferUsage.Storage, Buckets * BucketCapacity * PatchBytes);
    private readonly GpuOnlyBuffer _drawArgs = new(BufferUsage.Storage | BufferUsage.Indirect, Buckets * DrawArgsBytes);
    private readonly ReadbackBuffer[] _drawArgsReadback =
        [new(Buckets * DrawArgsBytes), new(Buckets * DrawArgsBytes), new(Buckets * DrawArgsBytes)];
    private readonly ComputePipeline _cull;
    private readonly ComputePipeline _writeDrawArgs;

    // Without mesh shaders, grass_blades works the blades of each bucket out for the vertex shaders.
    private const int BladeBytes = 64;
    private const int CompactBladeBytes = 40;
    private const int VisBladeCapacity = 262_144; // GrassVisBladeCapacity in grass_common.slang
    private const int BladesPerGroup = 32;
    private readonly ComputePipeline? _bakeBlades;
    private readonly GpuOnlyBuffer? _blades;
    private readonly GpuOnlyBuffer? _bladeArgs;

    // Compact 40-byte blade pool and pipelines for the visibility buffer (allocated lazily only in VisBuffer frames).
    private ComputePipeline? _visBake, _visBakeArgs;
    private GpuOnlyBuffer? _visBlades, _visBladeArgs;
    private Pipeline[]? _visPipelines, _visDepthPipelines, _visDepthNrPipelines;
    private VisPipelines? _visCompute;

    /// <summary>Whether the visibility buffer shades grass in compute at 1x (default true).</summary>
    internal bool VisBuffer { get; set; } = true;

    /// <summary>
    ///     Whether the visibility buffer also shades grass in compute at 4x MSAA (default false: stays on ForwardFallback at
    ///     4x to avoid inflating edge pixels and edge-sample pool memory; enabled only for tests/timings).
    /// </summary>
    internal bool VisBufferMsaa { get; set; }

    private readonly List<DistantChunkEntry> _distantChunks = new(256);
    private readonly List<DistantChunkEntry> _stagedDistantChunks = new(256);

    internal GpuGrass(World world, WindField wind, GpuTerrain terrain, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _terrain = terrain;
        _shaders = shaders;
        // The cache may go over its limit by the builds that finish in one frame.
        var poolSlots = MaxCachedGrassChunks + MaxPendingBuilds;
        _patchPool = new GpuOnlyBuffer(BufferUsage.Storage, poolSlots * MaxPatchesPerChunk * PatchBytes);
        _freePoolSlots = new Stack<int>(poolSlots);
        for (var slot = poolSlots - 1; slot >= 0; slot--) _freePoolSlots.Push(slot);
        _cull = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/grass_cull"));
        _writeDrawArgs = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/grass_draw_args"));
        if (!terrain.Groups.HasMeshShaders)
        {
            _bakeBlades = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/grass_blades"));
            _blades = new GpuOnlyBuffer(BufferUsage.Storage, Buckets * BucketCapacity * BladeBytes);
            _bladeArgs = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, Buckets * DrawArgsBytes);
        }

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
        _lod0VisFallback = CreateDepthPipeline(shaders.GetOrLoad("Assets/Shaders/grass_lod0_vis_fallback"));
        _lod0Forward = CreateForwardPipeline(lod0ForwardShader);
        _lod1Depth = CreateDepthPipeline(lod1DepthShader);
        _lod1DepthOnly = CreateDepthPipeline(lod1DepthOnlyShader);
        _lod1VisFallback = CreateDepthPipeline(shaders.GetOrLoad("Assets/Shaders/grass_lod1_vis_fallback"));
        _lod1Forward = CreateForwardPipeline(lod1ForwardShader);
        _lod2Depth = CreateDepthPipeline(lod2DepthShader);
        _lod2DepthOnly = CreateDepthPipeline(lod2DepthOnlyShader);
        _lod2VisFallback = CreateDepthPipeline(shaders.GetOrLoad("Assets/Shaders/grass_lod2_vis_fallback"));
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
        foreach (var chunk in _chunkCache.Values) FreePoolSlot(chunk);
        _chunkCache.Clear();
        _buildQueued.Clear();
        _stagedRequest = null;
        _visibleChunks.Clear();
        _distantChunks.Clear();
        _stagedDistantChunks.Clear();
    }

    /// <summary>Visible mid-field chunks handed off to <see cref="ChunkProxySystem" />.</summary>
    internal IReadOnlyList<DistantChunkEntry> DistantChunks => _distantChunks;

    public GpuGrassStats LastStats { get; private set; }

    /// <summary>CPU time (ms) spent choosing the chunks to draw and uploading new ones last frame.</summary>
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

    public void WarmPipelines(in PipelineWarmer3D warmer)
    {
        if (warmer.VisBuffer && SupportsVisBufferFor(warmer.Multisampled ? 4 : 1))
        {
            (_visCompute ??= new VisPipelines(_shaders, "Assets/Shaders/grass_vis")).Warm(warmer);
            return;
        }
        warmer.Forward(_lod0Forward);
        warmer.Forward(_lod1Forward);
        warmer.Forward(_lod2Forward);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var t0 = Stopwatch.GetTimestamp();
        _frame++;
        _visibleChunks.Clear();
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
            if (_chunkCache.TryGetValue((ready.Coord, ready.Request.Features), out var replaced)) FreePoolSlot(replaced);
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
                {
                    bounds = _world.EstimateChunkHeightBounds(coord, out var isFinal);
                    if (isFinal) _heightBounds[coord] = bounds;
                }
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

        UploadArrivals(cmd);
        // Simple shading draws grass only in the forward pass, and culls it with the depth of everything else.
        if (!ctx.SimpleShading) CullPatches(cmd, ctx, null);
        LastCpuPrepareMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private void UploadArrivals(ICommandList cmd)
    {
        if (_arrivedChunks.Count == 0) return;
        _arrivedPatches.SetData(CollectionsMarshal.AsSpan(_arrivals));
        foreach (var (slot, first, count) in _arrivedChunks)
            cmd.CopyBuffer(_arrivedPatches, first * PatchBytes, _patchPool, slot * MaxPatchesPerChunk * PatchBytes, count * PatchBytes);
        _arrivals.Clear();
        _arrivedChunks.Clear();
    }

    public void PrepareForward(ICommandList cmd, in Render3DContext ctx)
    {
        if (ctx.SimpleShading) CullPatches(cmd, ctx, ctx.OcclusionFinalDepth);
    }

    private void CullPatches(ICommandList cmd, in Render3DContext ctx, GPUTexture? occlusion)
    {
        ReadStats();
        if (_visibleChunks.Count == 0) return;
        var camPos = ctx.Camera.Position;
        Span<Vector4> planes = stackalloc Vector4[6];
        ExtractFrustumPlanes(ctx.ViewProjection, planes);
        _visibleChunkBuffer.SetData(CollectionsMarshal.AsSpan(_visibleChunks));
        var uniforms = new GrassCullUniforms
        {
            // Past the far start, lod2BladeBudget in grass_common.slang gives every patch 8 blades.
            CameraAndFarStart = new Vector4(camPos, Lod2StartFade * Math.Clamp(ctx.ScreenProj.Y / 1440f, 0.52f, 1f) + 0.5f),
            LodEnds = new Vector4(Lod0End, Lod1End, Lod2Cutoff, 0f),
            Detail = new Vector4(DetailInnerEnd, DetailOuterEnd, _world.GrassDetailRanks, 0f),
            Handoff = HandoffParameters(ctx),
            PatchSizes = new Vector4(PatchCellSize, PatchRadius, SubCellSize, SubCellRadius),
            OcclusionViewProj = ctx.ViewProjectionNoJitter,
            OcclusionInfo = occlusion is null ? default : new Vector4(occlusion.Width, occlusion.Height, occlusion.MipLevels, 0f)
        };
        planes.CopyTo(uniforms.Planes);

        cmd.FillBuffer(_drawArgs, 0, Buckets * DrawArgsBytes, 0);
        cmd.SetComputePipeline(_cull);
        cmd.PushUniforms(1, in uniforms);
        cmd.SetStorageBuffer(11, _patchPool, writable: false);
        cmd.SetStorageBuffer(12, _visibleChunkBuffer, writable: false);
        cmd.SetStorageBuffer(10, _visiblePatches, writable: true);
        cmd.SetStorageBuffer(21, _drawArgs, writable: true);
        // Without a pyramid nothing samples it, but the binding needs a texture.
        cmd.SetTexture(22, occlusion ?? _wind.Cascade0Texture, occlusion is null ? Sampler.LinearClamp : Sampler.MinReduction);
        cmd.Dispatch((MaxPatchesPerChunk + 63) / 64, _visibleChunks.Count);

        cmd.SetComputePipeline(_writeDrawArgs);
        cmd.SetStorageBuffer(21, _drawArgs, writable: true);
        cmd.PushConstants(new Vector4i(1, 1, 1, FarPatchesPerGroup));
        cmd.Dispatch(1);
        if (ctx.VisBuffer && SupportsVisBufferFor(ctx.Samples)) BakeVisBlades(cmd, ctx);
        else BakeBlades(cmd, ctx);
        cmd.CopyToReadback(_drawArgs, 0, _drawArgsReadback[_frame % _drawArgsReadback.Length], Buckets * DrawArgsBytes);
    }

    private void BakeVisBlades(ICommandList cmd, in Render3DContext ctx)
    {
        _visBladeArgs ??= new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, Buckets * DrawArgsBytes);
        _visBakeArgs ??= new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/grass_vis_args"));
        _visBlades ??= new GpuOnlyBuffer(BufferUsage.Storage, Buckets * VisBladeCapacity * CompactBladeBytes);
        _visBake ??= new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/grass_vis_bake"));

        cmd.FillBuffer(_visBladeArgs, 0, Buckets * DrawArgsBytes, 0);
        cmd.SetComputePipeline(_visBake);
        cmd.SetStorageBuffer(23, _visBlades, writable: true);
        cmd.SetStorageBuffer(24, _visBladeArgs, writable: true);
        for (var bucket = 0; bucket < Buckets; bucket++)
        {
            BindBucket(cmd, ctx, bucket, _drawArgs, previousWind: true);
            cmd.DispatchIndirect(_drawArgs, bucket * DrawArgsBytes);
        }

        cmd.SetComputePipeline(_visBakeArgs);
        cmd.SetStorageBuffer(21, _visBladeArgs, writable: true);
        cmd.Dispatch(1);
        if (!_terrain.Groups.HasMeshShaders)
            for (var bucket = 0; bucket < Buckets; bucket++)
                _terrain.Groups.Grass[Math.Min(bucket, 2)].PrepareIndirect(cmd, _visBladeArgs, bucket * DrawArgsBytes, draw: bucket == FarBucket ? 1 : 0);
    }

    private void BakeBlades(ICommandList cmd, in Render3DContext ctx)
    {
        if (_bakeBlades is null) return;
        cmd.FillBuffer(_bladeArgs!, 0, Buckets * DrawArgsBytes, 0);
        cmd.SetComputePipeline(_bakeBlades);
        cmd.SetStorageBuffer(23, _blades!, writable: true);
        cmd.SetStorageBuffer(24, _bladeArgs!, writable: true);
        for (var bucket = 0; bucket < Buckets; bucket++)
        {
            BindBucket(cmd, ctx, bucket, _drawArgs, previousWind: true);
            cmd.DispatchIndirect(_drawArgs, bucket * DrawArgsBytes);
        }

        cmd.SetComputePipeline(_writeDrawArgs);
        cmd.SetStorageBuffer(21, _bladeArgs!, writable: true);
        cmd.PushConstants(new Vector4i(BladesPerGroup));
        cmd.Dispatch(1);
        for (var bucket = 0; bucket < Buckets; bucket++)
            _terrain.Groups.Grass[Math.Min(bucket, 2)].PrepareIndirect(cmd, _bladeArgs!, bucket * DrawArgsBytes, draw: bucket == FarBucket ? 1 : 0);
    }

    private void ReadStats()
    {
        Span<uint> args = stackalloc uint[Buckets * DrawArgsBytes / sizeof(uint)];
        args.Clear();
        // The slot that this frame writes holds the oldest counts.
        if (_visibleChunks.Count > 0
            && !_drawArgsReadback[_frame % _drawArgsReadback.Length].TryRead(MemoryMarshal.AsBytes(args), out _)) return;
        LastStats = new GpuGrassStats((int)args[3], (int)args[7], (int)(args[11] + args[15]),
            _distantChunks.Count, _chunkCache.Count, Volatile.Read(ref _pendingBuilds));
    }

    private void DrawChunk(ChunkGrassData chunk)
    {
        if (chunk.PoolSlot < 0)
        {
            chunk.PoolSlot = _freePoolSlots.Pop();
            _arrivedChunks.Add((chunk.PoolSlot, _arrivals.Count, chunk.Patches.Length));
            _arrivals.AddRange(chunk.Patches);
        }
        _visibleChunks.Add(new Vector2i(chunk.PoolSlot * MaxPatchesPerChunk, chunk.Patches.Length));
    }

    private void FreePoolSlot(ChunkGrassData chunk)
    {
        if (chunk.PoolSlot >= 0) _freePoolSlots.Push(chunk.PoolSlot);
        chunk.PoolSlot = -1;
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
            StartBuild(coord, request, levelGen);
        }
        return cached;
    }

    // Apart from GetOrQueue, which would otherwise allocate the closure for each chunk in every frame.
    private void StartBuild(Vector2i coord, PlacementRequest request, long levelGen) => _ = Streaming.Run(() =>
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

        if (drawGrass) DrawChunk(chunk);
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
                NormalAndSeed = new Vector4(normal * _world.GrassHeightAt(jwx, jwz), BitConverter.UInt32BitsToSingle(seed))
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
        {
            FreePoolSlot(list[i].Value);
            _chunkCache.Remove(list[i].Key);
        }
    }

    public void DrawDepth(ICommandList cmd, in Render3DContext ctx)
    {
        if (ctx.SimpleShading) return;
        var normals = ctx.WritesNormalRoughness;
        if (ctx.VisBuffer && SupportsVisBufferFor(ctx.Samples))
        {
            var pipelines = normals
                ? _visDepthNrPipelines ??=
                [
                    CreateDepthPipeline(_shaders.GetOrLoad("Assets/Shaders/grass_lod0_vis_depth_nr")),
                    CreateDepthPipeline(_shaders.GetOrLoad("Assets/Shaders/grass_lod1_vis_depth_nr")),
                    CreateDepthPipeline(_shaders.GetOrLoad("Assets/Shaders/grass_lod2_vis_depth_nr"))
                ]
                : _visDepthPipelines ??=
                [
                    CreateDepthPipeline(_shaders.GetOrLoad("Assets/Shaders/grass_lod0_vis_depth")),
                    CreateDepthPipeline(_shaders.GetOrLoad("Assets/Shaders/grass_lod1_vis_depth")),
                    CreateDepthPipeline(_shaders.GetOrLoad("Assets/Shaders/grass_lod2_vis_depth"))
                ];
            DrawVisPoolBuckets(cmd, ctx, pipelines);
            return;
        }
        DrawBucket(cmd, ctx, normals ? _lod0Depth : _lod0DepthOnly, 0);
        DrawBucket(cmd, ctx, normals ? _lod1Depth : _lod1DepthOnly, 1);
        DrawBucket(cmd, ctx, normals ? _lod2Depth : _lod2DepthOnly, 2);
        DrawBucket(cmd, ctx, normals ? _lod2Depth : _lod2DepthOnly, FarBucket);
    }

    public bool SupportsVisBuffer => VisBuffer;

    public bool SupportsVisBufferFor(int samples) => VisBuffer && (samples == 1 || VisBufferMsaa);

    public bool HasVisFallbackDepth => true;

    public void DrawVisFallbackDepth(ICommandList cmd, in Render3DContext ctx)
    {
        DrawBucket(cmd, ctx, _lod0VisFallback, 0);
        DrawBucket(cmd, ctx, _lod1VisFallback, 1);
        DrawBucket(cmd, ctx, _lod2VisFallback, 2);
        DrawBucket(cmd, ctx, _lod2VisFallback, FarBucket);
    }

    public void DrawVisBuffer(ICommandList cmd, in Render3DContext ctx)
    {
        if (!SupportsVisBufferFor(ctx.Samples)) return;
        var suffix = _terrain.Groups.HasMeshShaders ? "" : "_vertex";
        _visPipelines ??=
        [
            CreateDepthPipeline(_shaders.GetOrLoad($"Assets/Shaders/grass_lod0_vis{suffix}")),
            CreateDepthPipeline(_shaders.GetOrLoad($"Assets/Shaders/grass_lod1_vis{suffix}")),
            CreateDepthPipeline(_shaders.GetOrLoad($"Assets/Shaders/grass_lod2_vis{suffix}"))
        ];
        DrawVisPoolBuckets(cmd, ctx, _visPipelines);
    }

    private void DrawVisPoolBuckets(ICommandList cmd, in Render3DContext ctx, Pipeline[] pipelines)
    {
        if (_visibleChunks.Count == 0 || _visBlades is null || _visBladeArgs is null) return;
        for (var bucket = 0; bucket < Buckets; bucket++)
        {
            cmd.SetPipeline(pipelines[Math.Min(bucket, 2)]);
            BindBucket(cmd, ctx, bucket, _visBladeArgs, previousWind: false);
            cmd.SetStorageBuffer(23, _visBlades, writable: false);
            cmd.PushConstants(new DrawPush { FirstBatch = 0u, Cascade = NoCascade });
            _terrain.Groups.Grass[Math.Min(bucket, 2)].DrawIndirect(cmd, _visBladeArgs, bucket * DrawArgsBytes, draw: bucket == FarBucket ? 1 : 0);
        }
    }

    public void EmitVisNormals(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels) =>
        DispatchVis(cmd, ctx, pixels, emit: true);

    public void ShadeVisBuffer(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels) =>
        DispatchVis(cmd, ctx, pixels, emit: false);

    private void DispatchVis(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels, bool emit)
    {
        if (_visibleChunks.Count == 0 || !SupportsVisBufferFor(ctx.Samples) || _visBlades is null) return;
        var visCompute = _visCompute ??= new VisPipelines(_shaders, "Assets/Shaders/grass_vis");
        var multisampled = pixels.EdgeWorklist is not null;
        var handoff = HandoffParameters(ctx);
        var drawUniforms = new GrassDrawUniforms
        {
            VistaFeatures = _world.FrameFeatures,
            PatchPixelScale = handoff.W,
            MinPatchPixels = handoff.Z,
            TerrainSeed = _world.Seed,
            LodDistances = new Vector4(DetailInnerEnd, DetailOuterEnd, Lod2StartFade, Lod2Cutoff),
            BladeParams = new Vector4(BaseBladeHeight, BaseBladeWidth, BladeFlexibility, ctx.Time),
            BucketOrChunkCount = 0u,
            LodLevel = 0u,
            Features = _world.Vegetation,
            SeasonParams = new Vector4(_world.Season, ctx.Upscaling ? 1f : 0f, 1f, _world.SnowLine)
        };
        for (var edges = 0; edges < (multisampled ? 2 : 1); edges++)
        {
            cmd.SetComputePipeline(visCompute.Get(emit, multisampled, edges == 1, ctx.Scene.Probes.Count > 0));
            cmd.SetStorageBuffer(10, _visiblePatches, writable: false);
            cmd.PushUniforms(11, in drawUniforms);
            if (!emit)
            {
                cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
                cmd.SetTexture(19, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
            }
            cmd.SetStorageBuffer(23, _visBlades, writable: false);
            cmd.SetStorageTexture(24, (emit ? pixels.NormalRoughness : pixels.Color)!);
            cmd.SetStorageTexture(25, pixels.Velocity);
            cmd.SetTexture(28, pixels.Ids, Sampler.NearestClamp);
            cmd.SetStorageBuffer(29, edges == 1 ? pixels.EdgeWorklist! : pixels.Worklist, writable: false);
            cmd.SetStorageBuffer(30, pixels.Dispatches, writable: false);
            if (multisampled && emit) cmd.SetStorageTexture(31, pixels.DominantDepth!);
            else if (multisampled) cmd.SetStorageBuffer(31, pixels.EdgePool!, writable: true);
            cmd.PushConstants(ctx.ViewProjection);
            pixels.Dispatch(cmd, VisKind.Grass, edges == 1);
        }
    }

    public void DrawShadow(ICommandList cmd, in Render3DContext ctx, int cascade)
    {
        // Grass receives cascaded tree/terrain shadows cleanly without harsh thin-blade self-shadow acne.
    }

    public void DrawForward(ICommandList cmd, in Render3DContext ctx)
    {
        DrawBucket(cmd, ctx, _lod0Forward.For(ctx), 0, forward: true);
        DrawBucket(cmd, ctx, _lod1Forward.For(ctx), 1, forward: true);
        DrawBucket(cmd, ctx, _lod2Forward.For(ctx), 2, forward: true);
        DrawBucket(cmd, ctx, _lod2Forward.For(ctx), FarBucket, forward: true);
    }

    private void DrawBucket(ICommandList cmd, in Render3DContext ctx, Pipeline pipeline, int bucket, bool forward = false)
    {
        if (_visibleChunks.Count == 0) return;
        cmd.SetPipeline(pipeline);
        BindBucket(cmd, ctx, bucket, _bladeArgs ?? _drawArgs, previousWind: forward);
        if (_blades is not null) cmd.SetStorageBuffer(23, _blades, writable: false);
        cmd.PushConstants(new DrawPush { FirstBatch = 0u, Cascade = NoCascade });
        _terrain.Groups.Grass[Math.Min(bucket, 2)].DrawIndirect(cmd, _drawArgs, bucket * DrawArgsBytes, draw: bucket == FarBucket ? 1 : 0);
    }

    private void BindBucket(ICommandList cmd, in Render3DContext ctx, int bucket, GpuBuffer counters, bool previousWind)
    {
        var handoff = HandoffParameters(ctx);
        var drawUniforms = new GrassDrawUniforms
        {
            VistaFeatures = _world.FrameFeatures,
            PatchPixelScale = handoff.W,
            MinPatchPixels = handoff.Z,
            TerrainSeed = _world.Seed,
            LodDistances = new Vector4(DetailInnerEnd, DetailOuterEnd, Lod2StartFade, Lod2Cutoff),
            BladeParams = new Vector4(BaseBladeHeight, BaseBladeWidth, BladeFlexibility, ctx.Time),
            BucketOrChunkCount = (uint)bucket,
            LodLevel = (uint)Math.Min(bucket, 2),
            Features = _world.Vegetation,
            // y: the forward shaders evaluate last frame's wind only for an upscaler, as it costs a second wind sample.
            SeasonParams = new Vector4(_world.Season, previousWind && ctx.Upscaling ? 1f : 0f, bucket == FarBucket ? FarPatchesPerGroup : 1, _world.SnowLine)
        };
        var windParams = _wind.CurrentParams;
        cmd.SetStorageBuffer(10, _visiblePatches, writable: false);
        cmd.SetStorageBuffer(21, counters, writable: false);
        cmd.PushUniforms(11, in drawUniforms);
        cmd.PushUniforms(12, in windParams);
        cmd.SetTexture(13, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(14, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(15, _terrain.SplatAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(19, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        if (previousWind)
        {
            // Last frame's wind, for motion vectors.
            var prevWindParams = _wind.PreviousParams;
            cmd.PushUniforms(17, in prevWindParams);
            cmd.SetTexture(18, _wind.PreviousCascade0Texture, Sampler.LinearMipmapRepeat);
            cmd.SetTexture(20, _wind.PreviousCascade1Texture, Sampler.LinearMipmapRepeat);
        }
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

    private static LitPipeline CreateForwardPipeline(Shader shader) => new(new PipelineDescription(shader, [], BlendMode.Opaque)
    {
        Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
        Raster = new RasterState(CullMode.None)
    }, simpleDepth: new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual));

    public void Dispose()
    {
        _patchPool.Dispose();
        _arrivedPatches.Dispose();
        _visibleChunkBuffer.Dispose();
        _visiblePatches.Dispose();
        _drawArgs.Dispose();
        _blades?.Dispose();
        _bladeArgs?.Dispose();
        _visBlades?.Dispose();
        _visBladeArgs?.Dispose();
        foreach (var readback in _drawArgsReadback) readback.Dispose();
    }
}
