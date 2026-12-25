using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>Hardware-tier selectable representation for on-device distant chunk aggregate proxies.</summary>
public enum ProxyTier
{
    Macro2D,
    Macro2DAndVoxelCanopy
}

/// <summary>Live streaming &amp; baking diagnostics for <see cref="ChunkProxySystem" />.</summary>
public readonly record struct ChunkProxyStats(
    ProxyTier Tier,
    int VisibleDrawn,
    int ResidentVramSlots,
    int VramCapacity,
    int TotalBaked,
    int PendingJobs,
    int Evictions);

/// <summary>
///     Infinite-world streaming mid-distance chunk aggregate proxy baker &amp; LRU VRAM streamer.
///     Bakes 64×64 macro grass albedo/density tiles on background CPU threads for any chunk coordinate
///     (positive or negative), streams tiles through a fixed 8 MiB VRAM <see cref="TextureDimension.Texture2DArray" />
///     pool, and fades smoothly into <see cref="GpuTerrain" />.
/// </summary>
public sealed class ChunkProxySystem : ICustomGeometry3D, IDisposable
{
    public const int TileSize = 64;
    public const int VramSlotCapacity = 512; // 512 × 64×64 RGBA8 = 8.0 MiB VRAM pool (LRU streamed)
    private const int MaxCpuBakedCache = 1024;
    private const int CanopyVoxelXZ = 16;
    private const int CanopyVoxelY = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct ChunkProxyDrawGpu
    {
        public Vector4 OriginAndLayer; // xy = chunk origin XZ, z = chunkSize, w = VRAM layer index
        public Vector4 Params;         // x = lod2StartFade, y = lod2Cutoff, z = canopyOccupancy, w = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public uint FirstBatch;
        public uint Cascade;
    }

    private readonly record struct ProxyKey(Vector2i Coord, VistaFeatures Features);

    private sealed class BakedChunkProxy
    {
        public required byte[] MacroTileRgba;
        public byte[]? CanopyVoxels;
        public float CanopyOccupancy;
        public long Revision;
        public long LevelGeneration;
        public long LastUsedFrame;
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly GpuGrass _grass;
    private readonly GpuTerrain _terrain;
    private readonly ProxyTier _tier;

    private readonly Pipeline _depthPipeline;
    private readonly Pipeline _depthOnlyPipeline;
    private readonly Pipeline _forwardPipeline;

    // Fixed-size LRU VRAM Texture2DArray pool keyed by unbounded Vector2i chunk coordinate.
    private readonly GPUTexture _proxyAtlas;
    private readonly ProxyKey?[] _slotOwnerChunk = new ProxyKey?[VramSlotCapacity];
    private readonly long[] _slotLastUsedFrame = new long[VramSlotCapacity];
    private readonly long[] _slotRevision = new long[VramSlotCapacity];
    private readonly Dictionary<ProxyKey, int> _chunkToSlot = new(VramSlotCapacity);

    private static readonly int MaxPendingJobs = Math.Max(4, Environment.ProcessorCount / 2);

    // Bounded CPU cache of on-device-baked chunk proxies + background worker queue.
    private readonly Dictionary<ProxyKey, BakedChunkProxy> _baked = new(MaxCpuBakedCache);
    private readonly HashSet<(Vector2i Coord, long Generation, long LevelGeneration)> _bakeQueued = [];
    private readonly ConcurrentQueue<(Vector2i Coord, PlacementRequest Request, long LevelGeneration, BakedChunkProxy? Proxy)> _completedBakes = new();
    private PlacementRequest? _stagedRequest;

    private readonly GpuBuffer<ChunkProxyDrawGpu> _drawBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private ChunkProxyDrawGpu[] _drawStaging = new ChunkProxyDrawGpu[VramSlotCapacity];

    private int _drawCount;
    private int _residentCount;
    private int _totalBaked;
    private int _pendingJobs;
    private int _evictions;
    private long _frame;

    internal ChunkProxySystem(World world, WindField wind, GpuGrass grass, GpuTerrain terrain, bool highEndGpu, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _grass = grass;
        _terrain = terrain;
        _tier = highEndGpu ? ProxyTier.Macro2DAndVoxelCanopy : ProxyTier.Macro2D;

        _proxyAtlas = new GPUTexture
        {
            Width = TileSize,
            Height = TileSize,
            Dimension = TextureDimension.Texture2DArray,
            DepthOrLayers = VramSlotCapacity,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        _depthPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/chunk_proxy_depth"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _depthOnlyPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/chunk_proxy_depth_only"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _forwardPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/chunk_proxy_forward"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.Back)
        });
    }

    public ChunkProxyStats LastStats { get; private set; }

    internal void ResetForLevelSwitch()
    {
        _baked.Clear();
        _bakeQueued.Clear();
        _chunkToSlot.Clear();
        Array.Clear(_slotOwnerChunk);
        Array.Clear(_slotRevision);
        _residentCount = 0;
        _drawCount = 0;
        _stagedRequest = null;
    }

    internal bool PlacementReady(PlacementRequest request) => _stagedRequest == request;

    public void WarmPipelines(in PipelineWarmer3D warmer) => warmer.Forward(_forwardPipeline);

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        _frame++;

        // 1. Harvest finished background CPU proxy bakes.
        var levelGen = _world.LevelGeneration;
        while (_completedBakes.TryDequeue(out var done))
        {
            _bakeQueued.Remove((done.Coord, done.Request.Generation, done.LevelGeneration));
            Interlocked.Decrement(ref _pendingJobs);
            if (!_world.Accepts(done.Request) || done.Proxy is not { } proxy) continue;
            if (done.LevelGeneration != levelGen || proxy.Revision != _world.GetNeighborhoodRevision(done.Coord)) continue;
            proxy.LastUsedFrame = _frame;
            _baked[new ProxyKey(done.Coord, done.Request.Features)] = proxy;
            _totalBaked++;
        }

        // 2. Stream visible mid-field chunks into our fixed VRAM texture array.
        _drawCount = 0;
        var active = _world.ActivePlacement;
        foreach (var entry in _grass.DistantChunks)
        {
            if (GetOrQueue(entry.Coord, active) is not { } baked) continue;
            var slot = EnsureResidentInVram(new ProxyKey(entry.Coord, active.Features), baked);
            if (slot < 0) continue;
            _slotLastUsedFrame[slot] = _frame;

            if (_drawCount >= _drawStaging.Length) Array.Resize(ref _drawStaging, _drawStaging.Length * 2);
            _drawStaging[_drawCount++] = new ChunkProxyDrawGpu
            {
                OriginAndLayer = new Vector4(
                    entry.Coord.X * World.ChunkSize,
                    entry.Coord.Y * World.ChunkSize,
                    World.ChunkSize,
                    slot),
                Params = new Vector4(GpuGrass.Lod2StartFade, GpuGrass.Lod2Cutoff, baked.CanopyOccupancy, 0f)
            };
        }

        var pending = _world.PendingPlacement;
        var ready = pending is not null;
        if (pending is not null)
        {
            foreach (var entry in _grass.StagedDistantChunks)
                ready &= GetOrQueue(entry.Coord, pending) is not null;
        }
        _stagedRequest = ready ? pending : null;

        if (_baked.Count > MaxCpuBakedCache)
            PruneCpuCache();

        if (_drawCount > 0)
            _drawBuffer.SetData(_drawStaging.AsSpan(0, _drawCount));

        LastStats = new ChunkProxyStats(
            _tier, _drawCount, _residentCount, VramSlotCapacity, _totalBaked, Volatile.Read(ref _pendingJobs), _evictions);
    }

    private BakedChunkProxy? GetOrQueue(Vector2i coord, PlacementRequest request)
    {
        var wantedRev = _world.GetNeighborhoodRevision(coord);
        var levelGen = _world.LevelGeneration;
        BakedChunkProxy? cached = null;
        if (_baked.TryGetValue(new ProxyKey(coord, request.Features), out var proxy))
        {
            proxy.LastUsedFrame = _frame;
            if (proxy.Revision == wantedRev && proxy.LevelGeneration == levelGen)
                return proxy;
            // Keep drawing the old VRAM tile while rebaking the edited chunk (no flicker).
            cached = proxy;
        }

        if (Volatile.Read(ref _pendingJobs) >= MaxPendingJobs
            || !_bakeQueued.Add((coord, request.Generation, levelGen)))
            return cached;

        Interlocked.Increment(ref _pendingJobs);
        StartBake(coord, request, levelGen);
        return cached;
    }

    // Apart from GetOrQueue, which would otherwise allocate the closure for each chunk in every frame.
    private void StartBake(Vector2i coord, PlacementRequest request, long levelGen) => _ = Streaming.Run(() =>
    {
        BakedChunkProxy? baked = null;
        try
        {
            baked = BakeChunkProxy(coord, request, levelGen);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        finally
        {
            _completedBakes.Enqueue((coord, request, levelGen, baked));
        }
    });

    public void DrawDepth(ICommandList cmd, in Render3DContext ctx)
    {
        if (_drawCount == 0 || ctx.SimpleShading) return;
        BindAndDraw(cmd, ctx, ctx.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline, bindWind: false);
    }

    public void DrawForward(ICommandList cmd, in Render3DContext ctx)
    {
        // The ground has the same colour, so simple shading leaves the shells of far grass out.
        if (_drawCount == 0 || ctx.SimpleShading) return;
        BindAndDraw(cmd, ctx, _forwardPipeline, bindWind: true);
    }

    private void BindAndDraw(ICommandList cmd, in Render3DContext ctx, Pipeline pipeline, bool bindWind)
    {
        var handoff = GpuGrass.HandoffParameters(ctx);
        var drawInfo = new GrassDrawUniforms
        {
            VistaFeatures = _world.FrameFeatures,
            PatchPixelScale = handoff.W,
            MinPatchPixels = handoff.Z,
            TerrainSeed = _world.Seed,
            LodDistances = new Vector4(GpuGrass.Lod0End, GpuGrass.Lod1End, GpuGrass.Lod2StartFade, GpuGrass.Lod2Cutoff),
            BladeParams = new Vector4(GpuGrass.ProxyFadeStart, GpuGrass.ProxyFadeEnd, 0f, ctx.Time),
            BucketOrChunkCount = (uint)_drawCount,
            SeasonParams = new Vector4(_world.Season, 0f, 0f, _world.SnowLine)
        };
        var push = new DrawPush { FirstBatch = 0u, Cascade = uint.MaxValue };

        cmd.SetPipeline(pipeline);
        cmd.SetStorageBuffer(10, _drawBuffer, writable: false);
        cmd.PushUniforms(11, in drawInfo);
        if (bindWind)
        {
            var windParams = _wind.CurrentParams;
            cmd.PushUniforms(12, in windParams);
            cmd.SetTexture(13, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
            cmd.SetTexture(14, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        }
        cmd.SetTexture(15, _terrain.SplatAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(17, _proxyAtlas, Sampler.LinearClamp);
        cmd.SetTexture(19, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        cmd.PushConstants(in push);
        _terrain.Groups.GroundTile.Draw(cmd, _drawCount * 16);
    }

    private int EnsureResidentInVram(ProxyKey key, BakedChunkProxy baked)
    {
        if (_chunkToSlot.TryGetValue(key, out var existing))
        {
            if (_slotRevision[existing] != baked.Revision)
            {
                _proxyAtlas.QueueUpload(0, existing, baked.MacroTileRgba);
                _slotRevision[existing] = baked.Revision;
            }
            return existing;
        }

        var chosen = -1;
        var oldestFrame = long.MaxValue;
        for (var s = 0; s < VramSlotCapacity; s++)
        {
            if (_slotOwnerChunk[s] is null)
            {
                chosen = s;
                break;
            }

            if (_slotLastUsedFrame[s] >= oldestFrame || _slotLastUsedFrame[s] == _frame) continue;
            
            oldestFrame = _slotLastUsedFrame[s];
            chosen = s;
        }

        if (chosen < 0) return -1;

        if (_slotOwnerChunk[chosen] is { } evictedCoord)
        {
            _chunkToSlot.Remove(evictedCoord);
            _evictions++;
        }
        else
        {
            _residentCount++;
        }

        _slotOwnerChunk[chosen] = key;
        _slotRevision[chosen] = baked.Revision;
        _chunkToSlot[key] = chosen;
        _proxyAtlas.QueueUpload(0, chosen, baked.MacroTileRgba);
        return chosen;
    }

    private void PruneCpuCache()
    {
        var entries = _baked.ToArray();
        Array.Sort(entries, static (a, b) => a.Value.LastUsedFrame.CompareTo(b.Value.LastUsedFrame));
        var removeCount = entries.Length - (MaxCpuBakedCache * 3 / 4);
        foreach (var entry in entries)
        {
            if (removeCount <= 0 || entry.Value.LastUsedFrame == _frame) break;
            if (!_chunkToSlot.ContainsKey(entry.Key) && _baked.Remove(entry.Key))
                removeCount--;
        }
    }

    private BakedChunkProxy? BakeChunkProxy(Vector2i coord, PlacementRequest request, long levelGen)
    {
        request.Token.ThrowIfCancellationRequested();
        var revBefore = _world.GetNeighborhoodRevision(coord);
        var chunk = _world.GetChunk(coord, request.Features);
        var origin = chunk.Origin;
        var rgba = new byte[TileSize * TileSize * 4];
        const float step = World.ChunkSize / TileSize;

        for (var z = 0; z < TileSize; z++)
        {
            request.Token.ThrowIfCancellationRequested();
            var wz = origin.Z + (z + 0.5f) * step;
            var row = z * TileSize;
            for (var x = 0; x < TileSize; x++)
            {
                var wx = origin.X + (x + 0.5f) * step;
                var (density, heightFactor, lush, biome) = _world.GrassSplatAt(wx, wz, request.Features);

                var openW = Math.Clamp((biome - 0.35f) / 0.55f, 0f, 1f);
                var meadowRoot = Vector3.Lerp(new Vector3(0.048f, 0.072f, 0.019f), new Vector3(0.068f, 0.082f, 0.024f), lush);
                var meadowMid = Vector3.Lerp(new Vector3(0.088f, 0.158f, 0.033f), new Vector3(0.132f, 0.175f, 0.040f), lush);
                var meadowTip = Vector3.Lerp(new Vector3(0.155f, 0.228f, 0.050f), new Vector3(0.230f, 0.242f, 0.064f), lush);
                var rootCol = Vector3.Lerp(new Vector3(0.032f, 0.048f, 0.015f), meadowRoot, openW);
                var midCol = Vector3.Lerp(new Vector3(0.058f, 0.105f, 0.026f), meadowMid, openW);
                var tipCol = Vector3.Lerp(new Vector3(0.102f, 0.158f, 0.038f), meadowTip, openW);

                var strawAvg = new Vector3(0.185f, 0.150f, 0.058f);
                var greenIntegrated = rootCol * 0.30f + midCol * 0.48f + tipCol * 0.22f;
                var integrated = Vector3.Lerp(greenIntegrated, strawAvg, 0.15f + MathF.Max(0f, lush - 0.48f) * 0.14f);
                integrated *= (0.58f + 0.14f * heightFactor);

                var o = (row + x) * 4;
                rgba[o] = (byte)Math.Clamp(MathF.Sqrt(MathF.Max(integrated.X, 0f)) * 255f, 0f, 255f);
                rgba[o + 1] = (byte)Math.Clamp(MathF.Sqrt(MathF.Max(integrated.Y, 0f)) * 255f, 0f, 255f);
                rgba[o + 2] = (byte)Math.Clamp(MathF.Sqrt(MathF.Max(integrated.Z, 0f)) * 255f, 0f, 255f);
                rgba[o + 3] = (byte)Math.Clamp(density * 255f, 0f, 255f);
            }
        }

        byte[]? canopyVoxels = null;
        var canopyOccupancy = 0f;
        if (_tier == ProxyTier.Macro2DAndVoxelCanopy && chunk.Trees.Count > 0)
            (canopyVoxels, canopyOccupancy) = BakeCanopy(chunk, origin);

        if (_world.GetNeighborhoodRevision(coord) != revBefore || _world.LevelGeneration != levelGen)
            return null;

        // GetOrQueue rebakes any proxy whose revision or generation doesn't match, so both must be set.
        return new BakedChunkProxy
        {
            MacroTileRgba = rgba,
            CanopyVoxels = canopyVoxels,
            CanopyOccupancy = canopyOccupancy,
            Revision = revBefore,
            LevelGeneration = levelGen
        };
    }

    private static (byte[] Voxels, float Occupancy) BakeCanopy(Chunk chunk, Vector3 origin)
    {
        var canopyVoxels = new byte[CanopyVoxelXZ * CanopyVoxelY * CanopyVoxelXZ];
        const float voxXZ = World.ChunkSize / CanopyVoxelXZ;
        const float maxCanopyH = 24f;
        const float voxY = maxCanopyH / CanopyVoxelY;
        var filled = 0;

        foreach (var tree in chunk.Trees)
        {
            if (tree.IsSnag) continue;
            var h = tree.Species.Height * tree.Scale;
            var crownBase = h * tree.Species.BaseSize;
            var crownR = h * 0.34f;
            var lx = tree.Position.X - origin.X;
            var lz = tree.Position.Z - origin.Z;

            var x0 = Math.Clamp((int)MathF.Floor((lx - crownR) / voxXZ), 0, CanopyVoxelXZ - 1);
            var x1 = Math.Clamp((int)MathF.Floor((lx + crownR) / voxXZ), 0, CanopyVoxelXZ - 1);
            var z0 = Math.Clamp((int)MathF.Floor((lz - crownR) / voxXZ), 0, CanopyVoxelXZ - 1);
            var z1 = Math.Clamp((int)MathF.Floor((lz + crownR) / voxXZ), 0, CanopyVoxelXZ - 1);
            var y0 = Math.Clamp((int)MathF.Floor(crownBase / voxY), 0, CanopyVoxelY - 1);
            var y1 = Math.Clamp((int)MathF.Floor(h / voxY), 0, CanopyVoxelY - 1);

            for (var vy = y0; vy <= y1; vy++)
            for (var vz = z0; vz <= z1; vz++)
            for (var vx = x0; vx <= x1; vx++)
            {
                var idx = (vy * CanopyVoxelXZ + vz) * CanopyVoxelXZ + vx;
                if (canopyVoxels[idx] == 0) filled++;
                canopyVoxels[idx] = (byte)Math.Min(255, canopyVoxels[idx] + 85);
            }
        }
        return (canopyVoxels, filled / (float)canopyVoxels.Length);
    }

    public void Dispose()
    {
        _proxyAtlas.Dispose();
        _drawBuffer.Dispose();
    }
}
