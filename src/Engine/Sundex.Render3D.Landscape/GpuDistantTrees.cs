using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>Live diagnostics for the GPU procedural distant tree impostor rings.</summary>
public readonly record struct GpuDistantTreeStats(int VisibleTiles, int RingATiles, int RingBTiles);

/// <summary>
///     GPU procedural distant forest impostor system extending out to 3,800 m in 360°.
///     Two concentric camera-following mesh-shader scatter rings sample <see cref="GpuTerrain" />'s
///     toroidal height &amp; splat clipmaps directly on the GPU — zero CPU tree streaming or texture memory.
/// </summary>
public sealed class GpuDistantTrees : ICustomGeometry3D, IDisposable
{
    private const int CellsPerTileSide = 8; // 64 candidate trees / mesh workgroup
    private const float RingACellSize = 9f;
    private const float RingBCellSize = 20f;
    // Include the complete ranges of the distance fades and jitter in distant_tree_scatter.slang.
    private const float RingAOuterRadius = 1640f;
    private const float RingBInnerRadius = 1340f;
    private const float RingBOuterJitter = 160f; // Past World.ForestHorizon, where the outer fade can reach.
    private const int MaxSurvivors = 131_072;
    private const int SurvivorBytes = 48;
    private const int IndirectBytes = 16; // [groupCountX, groupCountY, groupCountZ, survivorCount]

    [StructLayout(LayoutKind.Sequential)]
    private struct DistantTreeTileGpu
    {
        public Vector4 OriginCellRing; // xy = tile origin XZ, z = cellSize, w = ringIndex (0 or 1)
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DistantTreeUniforms
    {
        public uint TileCount;
        public int Seed;
        public VistaFeatures Features;
        public uint Samples;
        public GpuTrees.TreeHandoffUniforms Handoff;
        public Vector4 SeasonParams;
        public Vector4 CameraPos;
        public uint MaxSurvivors;
        public uint BarkId0;
        public uint BarkId1;
        public uint BarkId2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public uint FirstBatch;
        public uint Cascade;
    }

    // What decides where trees grow.
    private readonly record struct PlacementKey(int Seed, VistaFeatures Features, long LevelRevision, long LevelGeneration);

    private readonly record struct ScatterKey(
        Matrix4 ViewProjection,
        Vector3 CameraPos,
        int Seed,
        VistaFeatures Features,
        Vector4 ResidentCoverage,
        Vector2i FirstChunk,
        uint ActiveSide,
        float Horizon,
        long LevelRevision,
        long LevelGeneration);

    private readonly World _world;
    private readonly GpuTerrain _terrain;
    private readonly GpuTrees _nearTrees;
    private readonly ComputePipeline _placePipeline;
    private readonly ComputePipeline _scatterPipeline;
    private readonly Pipeline _depthPipeline;
    private readonly Pipeline _depthOnlyPipeline;
    private readonly LitPipeline _forwardPipeline;

    private readonly GpuBuffer<DistantTreeTileGpu> _tileBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuOnlyBuffer _survivorBuffer = new(BufferUsage.Storage, MaxSurvivors * SurvivorBytes);
    private readonly GpuOnlyBuffer _indirectBuffer = new(BufferUsage.Storage | BufferUsage.Indirect, IndirectBytes);
    private DistantTreeTileGpu[] _tileStaging = new DistantTreeTileGpu[2048];
    private int _tileCount;
    // The tiles whose trees were looked up, by their position modulo PlacedTiles in each ring.
    private const int PlacedTiles = 64;
    private readonly GpuOnlyBuffer _placedBuffer = new(BufferUsage.Storage, 2 * PlacedTiles * PlacedTiles * 64 * sizeof(uint));
    private readonly (Vector2i Tile, bool Valid)[] _placed = new (Vector2i, bool)[2 * PlacedTiles * PlacedTiles];
    private readonly List<DistantTreeTileGpu> _unplaced = [];
    private PlacementKey _placedKey;
    private bool _keepsPlaced;
    private GpuTrees.TreeHandoffUniforms _handoff;
    private Vector3 _lastCamPos;
    private bool _hasScattered;
    private ScatterKey _lastScatterKey;

    internal GpuDistantTrees(World world, GpuTerrain terrain, GpuTrees nearTrees, ShaderPool shaders)
    {
        _world = world;
        _terrain = terrain;
        _nearTrees = nearTrees;

        var scatter = shaders.GetOrLoad("Assets/Shaders/distant_trees_scatter_cs");
        _placePipeline = new ComputePipeline(scatter);
        _scatterPipeline = new ComputePipeline(scatter, default(ShaderConstants).With("ReadPlaced", true));
        _depthPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/distant_trees_depth"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _depthOnlyPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/distant_trees_depth_only"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _forwardPipeline = new LitPipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/distant_trees_forward"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.None)
        });
    }

    public GpuDistantTreeStats LastStats { get; private set; }

    internal void ResetForLevelSwitch() => _hasScattered = false;

    public void WarmPipelines(in PipelineWarmer3D warmer)
    {
        warmer.Compute(_placePipeline);
        warmer.Compute(_scatterPipeline);
        warmer.Forward(_forwardPipeline);
    }

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var handoff = _nearTrees.Handoff;
        var camPos = ctx.Camera.Position;
        var key = new ScatterKey(
            ctx.ViewProjectionNoJitter,
            camPos,
            _world.Seed,
            _world.FrameFeatures,
            handoff.ResidentCoverage,
            handoff.FirstChunk,
            handoff.ActiveSide,
            _world.ForestHorizon,
            _world.LevelRevision,
            _world.LevelGeneration);

        if (_hasScattered && handoff.ActiveSide == 0u && key == _lastScatterKey)
            return;

        _hasScattered = true;
        _lastScatterKey = key;
        _handoff = handoff;
        _lastCamPos = camPos;

        Span<Vector4> planes = stackalloc Vector4[6];
        ExtractFrustumPlanes(ctx.ViewProjectionNoJitter, planes);

        var camXZ = camPos.Xz;
        _tileCount = 0;
        _unplaced.Clear();
        var placement = new PlacementKey(key.Seed, key.Features, key.LevelRevision, key.LevelGeneration);
        _keepsPlaced = (key.Features & VistaFeatures.ForestEdges) != 0;
        if (placement != _placedKey) Array.Clear(_placed);
        _placedKey = placement;

        var ringACount = CollectRing(camXZ, RingACellSize, GpuTrees.FullDetailRadius,
            MathF.Min(RingAOuterRadius, _world.ForestHorizon + 60f), 0u, planes);
        var ringBCount = CollectRing(camXZ, RingBCellSize, RingBInnerRadius, _world.ForestHorizon + RingBOuterJitter, 1u, planes);
        var placedCount = _tileCount;
        foreach (var tile in _unplaced) AddTile(tile);

        LastStats = new GpuDistantTreeStats(_tileCount, ringACount, ringBCount);
        if (_tileCount <= 0) return;

        _tileBuffer.SetData(_tileStaging.AsSpan(0, _tileCount));

        var uniforms = new DistantTreeUniforms
        {
            TileCount = (uint)_tileCount,
            Seed = _world.Seed,
            Features = _world.FrameFeatures,
            Samples = (uint)ctx.Samples,
            Handoff = _handoff,
            SeasonParams = new Vector4(_world.Season, _world.ForestHorizon, _world.TerrainHeightRange.Max + 10f, 0f),
            CameraPos = new Vector4(camPos, 0f),
            MaxSurvivors = MaxSurvivors
        };

        // One group in each dimension and no survivors: a zero-group indirect dispatch can hang RADV, and the mesh
        // shader's survivor check leaves the spare group empty.
        cmd.FillBuffer(_indirectBuffer, 0, 3 * sizeof(uint), 1);
        cmd.FillBuffer(_indirectBuffer, 3 * sizeof(uint), sizeof(uint), 0);
        if (_unplaced.Count > 0) Scatter(cmd, _placePipeline, in uniforms, placedCount, _unplaced.Count);
        if (placedCount > 0) Scatter(cmd, _scatterPipeline, in uniforms, 0, placedCount);
        _terrain.Groups.DistantTrees.PrepareIndirect(cmd, _indirectBuffer, 0);
    }

    private void Scatter(ICommandList cmd, ComputePipeline pipeline, in DistantTreeUniforms uniforms, int first, int count)
    {
        cmd.SetComputePipeline(pipeline);
        _terrain.LevelGpu.Bind(cmd);
        cmd.SetStorageBuffer(10, _tileBuffer, writable: false);
        cmd.PushUniforms(11, in uniforms);
        cmd.SetStorageBuffer(12, _survivorBuffer, writable: true);
        cmd.SetStorageBuffer(13, _indirectBuffer, writable: true);
        cmd.SetStorageBuffer(14, _placedBuffer, writable: true);
        cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(17, _terrain.SplatAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetStorageBuffer(18, _nearTrees.TreeArrivals, writable: false);
        cmd.PushConstants((uint)first);
        cmd.Dispatch(count, 1, 1);
    }

    public void DrawDepth(ICommandList cmd, in Render3DContext ctx)
    {
        if (_tileCount <= 0) return;
        BindAndDraw(cmd, ctx.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline, (uint)ctx.Samples, bindHeightAtlas: false);
    }

    public void DrawForward(ICommandList cmd, in Render3DContext ctx)
    {
        if (_tileCount <= 0) return;
        BindAndDraw(cmd, _forwardPipeline.For(ctx), (uint)ctx.Samples, bindHeightAtlas: true);
    }

    private void BindAndDraw(ICommandList cmd, Pipeline pipeline, uint samples, bool bindHeightAtlas)
    {
        var bark = _world.Level?.TreeBark;
        var uniforms = new DistantTreeUniforms
        {
            TileCount = (uint)_tileCount,
            Seed = _world.Seed,
            Features = _world.FrameFeatures,
            Samples = samples,
            Handoff = _handoff,
            SeasonParams = new Vector4(_world.Season, _world.ForestHorizon, _world.TerrainHeightRange.Max + 10f, 0f),
            CameraPos = new Vector4(_lastCamPos, 0f),
            MaxSurvivors = MaxSurvivors,
            BarkId0 = bark is not null ? bark[0] : SurfaceMaterialTable.BuiltInOakBark,
            BarkId1 = bark is not null ? bark[1] : SurfaceMaterialTable.BuiltInBirchBark,
            BarkId2 = bark is not null ? bark[2] : SurfaceMaterialTable.BuiltInSpruceBark
        };
        var push = new DrawPush { FirstBatch = 0u, Cascade = uint.MaxValue };

        cmd.SetPipeline(pipeline);
        cmd.SetStorageBuffer(10, _survivorBuffer, writable: false);
        cmd.PushUniforms(11, in uniforms);
        if (bindHeightAtlas)
            cmd.SetStorageBuffer(LevelGpu.MaterialTableBinding, _terrain.LevelGpu.MaterialBuffer, writable: false);
        cmd.SetStorageBuffer(12, _indirectBuffer, writable: false);
        if (bindHeightAtlas)
            cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.PushConstants(in push);
        _terrain.Groups.DistantTrees.DrawIndirect(cmd, _indirectBuffer, 0);
    }

    private int CollectRing(
        Vector2 camXZ,
        float cellSize,
        float innerRadius,
        float outerRadius,
        uint ring,
        ReadOnlySpan<Vector4> planes)
    {
        var found = _tileCount + _unplaced.Count;
        var tileSize = CellsPerTileSide * cellSize;
        var halfTile = tileSize * 0.5f;
        var outerHalf = (int)MathF.Ceiling(outerRadius / tileSize) + 1;
        var keepsPlaced = _keepsPlaced && outerHalf * 2 <= PlacedTiles;
        var center = new Vector2i((int)MathF.Floor(camXZ.X / tileSize), (int)MathF.Floor(camXZ.Y / tileSize));
        var originX = center.X * tileSize;
        var originZ = center.Y * tileSize;

        // Sculpted ground can rise up to Level.HeightRange.Max + ~30 m crown height.
        var heightRange = _world.TerrainHeightRange;
        var minY = heightRange.Min;
        var maxY = heightRange.Max + 30f;
        var midY = (minY + maxY) * 0.5f;
        var halfY = (maxY - minY) * 0.5f;
        var halfXZ = halfTile + 12f;
        var ext = new Vector3(halfXZ, halfY, halfXZ);
        var voidLevel = _world.Level is { IsVoidOutside: true, Bounds: not null };
        var voidMin = voidLevel ? _world.Level!.Bounds!.Value.MinWorld : default;
        var voidMax = voidLevel ? _world.Level!.Bounds!.Value.MaxWorld : default;

        var maxRadiusSq = outerRadius * outerRadius;
        var minRadiusSq = innerRadius * innerRadius;
        var resident = _handoff.ResidentCoverage;
        var fullResidentRadius = MathF.Max(0f, resident.Z - resident.W);
        var fullResidentRadiusSq = fullResidentRadius * fullResidentRadius;

        for (var tz = -outerHalf; tz < outerHalf; tz++)
        for (var tx = -outerHalf; tx < outerHalf; tx++)
        {
            var ox = originX + tx * tileSize;
            var oz = originZ + tz * tileSize;
            if (voidLevel && (ox + tileSize < voidMin.X || ox > voidMax.X || oz + tileSize < voidMin.Y || oz > voidMax.Y))
                continue;
            var cx = ox + halfTile;
            var cz = oz + halfTile;
            var dx = MathF.Abs(cx - camXZ.X);
            var dz = MathF.Abs(cz - camXZ.Y);
            var minX = MathF.Max(0f, dx - halfTile);
            var minZ = MathF.Max(0f, dz - halfTile);
            if (minX * minX + minZ * minZ >= maxRadiusSq) continue;

            // Drop a whole tile only if every candidate lies outside the shader's visible band.
            if (FarthestCornerSquared(dx, dz, halfTile) <= minRadiusSq
                && (ring == 1u || (_handoff.ActiveSide == 0u
                    && FarthestCornerSquared(MathF.Abs(cx - resident.X), MathF.Abs(cz - resident.Y), halfTile)
                    <= fullResidentRadiusSq)))
                continue;

            if (!AabbInFrustum(new Vector3(cx, midY, cz), ext, planes)) continue;

            var gpuTile = new DistantTreeTileGpu { OriginCellRing = new Vector4(ox, oz, cellSize, ring) };
            var tile = center + new Vector2i(tx, tz);
            ref var placed = ref _placed[((int)ring * PlacedTiles + (tile.Y & (PlacedTiles - 1))) * PlacedTiles + (tile.X & (PlacedTiles - 1))];
            if (keepsPlaced && placed == (tile, true))
            {
                AddTile(gpuTile);
                continue;
            }
            placed = (tile, keepsPlaced);
            _unplaced.Add(gpuTile);
        }
        return _tileCount + _unplaced.Count - found;
    }

    private void AddTile(DistantTreeTileGpu tile)
    {
        if (_tileCount >= _tileStaging.Length) Array.Resize(ref _tileStaging, _tileStaging.Length * 2);
        _tileStaging[_tileCount++] = tile;
    }

    private static float FarthestCornerSquared(float dx, float dz, float halfTile)
    {
        var x = dx + halfTile;
        var z = dz + halfTile;
        return x * x + z * z;
    }

    internal static void ExtractFrustumPlanes(in Matrix4 vp, Span<Vector4> planes)
    {
        var c0 = vp.Column0;
        var c1 = vp.Column1;
        var c2 = vp.Column2;
        var c3 = vp.Column3;
        planes[0] = NormalizePlane(c3 + c0);
        planes[1] = NormalizePlane(c3 - c0);
        planes[2] = NormalizePlane(c3 + c1);
        planes[3] = NormalizePlane(c3 - c1);
        planes[4] = NormalizePlane(c2);
        planes[5] = NormalizePlane(c3 - c2);
    }

    private static Vector4 NormalizePlane(Vector4 p)
    {
        var len = p.Xyz.Length;
        return len > 1e-6f ? p / len : p;
    }

    internal static bool AabbInFrustum(Vector3 center, Vector3 ext, ReadOnlySpan<Vector4> planes)
    {
        for (var i = 0; i < planes.Length; i++)
        {
            var pl = planes[i];
            var r = ext.X * MathF.Abs(pl.X) + ext.Y * MathF.Abs(pl.Y) + ext.Z * MathF.Abs(pl.Z);
            if (Vector3.Dot(pl.Xyz, center) + pl.W < -r) return false;
        }
        return true;
    }

    public void Dispose()
    {
        _tileBuffer.Dispose();
        _survivorBuffer.Dispose();
        _placedBuffer.Dispose();
        _indirectBuffer.Dispose();
    }
}
