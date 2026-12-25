using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Buildings;

/// <summary>
///     Draws the buildings on a level's <see cref="LevelPlots" />: with their own walls nearby, which cast shadows and are in the
///     traced scene, and as a box each further away.
/// </summary>
public sealed class GpuBuildings : ICustomGeometry3D, IRtGeometryProvider, IDisposable
{
    // Nearby buildings share a mesh for each tile, and boxes a buffer for each block of tiles.
    private const int TileCells = 4;
    private const int BlockTiles = 4;
    private const float TileSize = TileCells * LevelPlots.CellSize;
    private const float BlockSize = BlockTiles * TileSize;

    private const float NearRange = 1200f;
    private const float FarRange = 23_200f; // the corners of the ground that's drawn
    private const float RtRange = 250f;
    private const int UploadsPerFrame = 4;
    private const int MostAtOnce = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct BoxGpu
    {
        public float X, Bottom, Z, Top;
        public float HalfX, HalfZ, Angle;
        public uint Tints; // the wall's, and the roof's from bit 8
    }

    // What casts shadows on its own.
    private readonly record struct Part(int FirstIndex, int IndexCount, Vector3 Min, Vector3 Max);

    private sealed record NearMesh(RtVertex[] Vertices, uint[] Indices, Part[] Parts, Vector3 Min, Vector3 Max);

    // The boxes go tile by tile.
    internal sealed record FarBoxes(BoxGpu[] Boxes, (int First, int Count)[] Tiles, Vector3 Min, Vector3 Max);

    private sealed class Tile
    {
        private const BufferUsage Usage = BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        public Task<NearMesh>? Building;
        public NearMesh? Mesh;
        public GpuBuffer<RtVertex>? Vertices;
        public GpuBuffer<uint>? Indices;
        public GpuAccelerationStructure? Blas;

        public void Upload(NearMesh mesh)
        {
            (Mesh, Building) = (mesh, null);
            if (mesh.Indices.Length == 0) return;
            Vertices = new GpuBuffer<RtVertex>(BufferUsage.Vertex | Usage) { Placement = MemoryPlacement.DeviceMapped };
            Indices = new GpuBuffer<uint>(BufferUsage.Index | Usage) { Placement = MemoryPlacement.DeviceMapped };
            Vertices.SetData(mesh.Vertices);
            Indices.SetData(mesh.Indices);
        }

        public void Release()
        {
            Vertices?.Dispose();
            Indices?.Dispose();
            Blas?.Dispose();
        }
    }

    private sealed class Block
    {
        public Task<FarBoxes>? Building;
        public FarBoxes? Shown;
        public GpuBuffer<BoxGpu>? Boxes;
    }

    private readonly World _world;
    private readonly Pipeline _depthPipeline, _depthOnlyPipeline, _shadowPipeline;
    private readonly Pipeline _farDepthPipeline, _farDepthOnlyPipeline;
    private readonly LitPipeline _forwardPipeline, _farForwardPipeline;
    private readonly Dictionary<Vector2i, Tile> _tiles = [];
    private readonly Dictionary<Vector2i, Block> _blocks = [];
    private readonly List<Tile> _visible = [];
    private readonly List<(Block Block, int First, int Count)> _visibleBoxes = [];
    private static readonly Vector2i[] NearestTiles = Around((int)(NearRange / TileSize) + 1);
    private static readonly Vector2i[] NearestBlocks = Around((int)(FarRange / BlockSize) + 1);
    private LevelPlots? _plots;
    private long _generation;

    internal GpuBuildings(World world, ShaderPool shaders)
    {
        _world = world;
        // As RtVertex.
        var layout = new VertexBufferLayout().Push(VertexFormat.Float, 3).Push(VertexFormat.UInt, 3);
        _depthPipeline = Depth("building_depth", [layout]);
        _depthOnlyPipeline = Depth("building_depth_only", [layout]);
        _farDepthPipeline = Depth("building_far_depth", []);
        _farDepthOnlyPipeline = Depth("building_far_depth_only", []);
        _forwardPipeline = Forward("building_forward", [layout]);
        _farForwardPipeline = Forward("building_far_forward", []);
        _shadowPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/building_shadow"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true)
        });

        Pipeline Depth(string shader, VertexBufferLayout[] layouts) =>
            new(new PipelineDescription(shaders.GetOrLoad($"Assets/Shaders/{shader}"), layouts, BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(CullMode.Back)
            });

        LitPipeline Forward(string shader, VertexBufferLayout[] layouts) =>
            new(new PipelineDescription(shaders.GetOrLoad($"Assets/Shaders/{shader}"), layouts, BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
                Raster = new RasterState(CullMode.Back)
            });
    }

    internal void ResetForLevelSwitch() => Clear();

    private void Clear()
    {
        foreach (var tile in _tiles.Values) tile.Release();
        foreach (var block in _blocks.Values) block.Boxes?.Dispose();
        _tiles.Clear();
        _blocks.Clear();
        _visible.Clear();
        _visibleBoxes.Clear();
        _generation++;
    }

    public void Prepare(ICommandList commands, in Render3DContext context)
    {
        _visible.Clear();
        _visibleBoxes.Clear();
        var plots = _world.Level?.Plots;
        if (!ReferenceEquals(plots, _plots)) Clear();
        _plots = plots;
        // Their shading reads the terrain's maps.
        if (plots is not { HasBuildings: true } || _world.GpuTerrain is null) return;

        var camera = context.Camera.Position.Xz;
        foreach (var (at, tile) in _tiles)
            if (Distance(at, TileSize) > NearRange + TileSize)
            {
                tile.Release();
                _tiles.Remove(at);
                _generation++;
            }
        foreach (var (at, block) in _blocks)
            if (Distance(at, BlockSize) > FarRange + BlockSize)
            {
                block.Boxes?.Dispose();
                _blocks.Remove(at);
            }

        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(context.ViewProjection, planes);
        var (uploads, building) = (0, 0);
        var middle = new Vector2i((int)MathF.Floor(camera.X / TileSize), (int)MathF.Floor(camera.Y / TileSize));
        foreach (var offset in NearestTiles)
        {
            var at = middle + offset;
            if (Distance(at, TileSize) > NearRange) continue;
            if (!_tiles.TryGetValue(at, out var tile)) _tiles[at] = tile = new Tile();
            if (tile.Building is { IsCompleted: true } done && uploads < UploadsPerFrame)
            {
                tile.Upload(done.GetAwaiter().GetResult());
                if (tile.Vertices is not null) uploads++;
                _generation++;
            }
            if (tile.Mesh is null && tile.Building is null && building < MostAtOnce)
                tile.Building = StartTile(plots, at);
            if (tile.Building is not null) building++;
            if (tile is { Mesh: not null, Vertices: not null } && IsInView(tile.Mesh.Min, tile.Mesh.Max, planes)) _visible.Add(tile);
        }

        // A tile keeps its mesh for a while past the range, and its boxes stay hidden for as long.
        foreach (var (at, tile) in _tiles)
            if (Distance(at, TileSize) > NearRange && tile is { Mesh: not null, Vertices: not null } && IsInView(tile.Mesh.Min, tile.Mesh.Max, planes))
                _visible.Add(tile);

        middle = new Vector2i((int)MathF.Floor(camera.X / BlockSize), (int)MathF.Floor(camera.Y / BlockSize));
        foreach (var offset in NearestBlocks)
        {
            var at = middle + offset;
            if (Distance(at, BlockSize) > FarRange) continue;
            if (!_blocks.TryGetValue(at, out var block)) _blocks[at] = block = new Block();
            if (block.Building is { IsCompleted: true } done && uploads < UploadsPerFrame)
            {
                (block.Shown, block.Building) = (done.GetAwaiter().GetResult(), null);
                if (block.Shown.Boxes.Length > 0)
                {
                    block.Boxes = new GpuBuffer<BoxGpu>(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
                    block.Boxes.SetData(block.Shown.Boxes);
                    uploads++;
                }
            }
            if (block.Shown is null && block.Building is null && building < MostAtOnce)
                block.Building = StartBlock(plots, at);
            if (block.Building is not null) building++;
            if (block is { Shown: not null, Boxes: not null } && IsInView(block.Shown.Min, block.Shown.Max, planes)) ShowBoxes(at, block, block.Shown.Tiles);
        }

        // The tiles that don't have their own mesh, in as few draws as they allow.
        void ShowBoxes(Vector2i at, Block block, (int First, int Count)[] tiles)
        {
            var (first, count) = (0, 0);
            for (var i = 0; i < tiles.Length; i++)
            {
                if (tiles[i].Count == 0) continue;
                if (_tiles.TryGetValue(at * BlockTiles + new Vector2i(i % BlockTiles, i / BlockTiles), out var tile) && tile.Mesh is not null)
                {
                    if (count > 0) _visibleBoxes.Add((block, first, count));
                    count = 0;
                    continue;
                }
                if (count == 0) first = tiles[i].First;
                count += tiles[i].Count;
            }
            if (count > 0) _visibleBoxes.Add((block, first, count));
        }

        float Distance(Vector2i at, float size)
        {
            var min = new Vector2(at.X, at.Y) * size;
            return (Vector2.Clamp(camera, min, min + new Vector2(size)) - camera).Length;
        }
    }

    // Apart from Prepare, which would otherwise allocate the closures for each tile in every frame.
    private Task<NearMesh> StartTile(LevelPlots plots, Vector2i at) => Streaming.Run(() => Shape(_world, plots, at));
    private Task<FarBoxes> StartBlock(LevelPlots plots, Vector2i at) => Streaming.Run(() => ShapeBoxes(_world, plots, at));

    private static bool IsInView(Vector3 min, Vector3 max, ReadOnlySpan<Vector4> planes) =>
        GpuDistantTrees.AabbInFrustum((min + max) * 0.5f, (max - min) * 0.5f, planes);

    // The squares up to so many away, nearest first.
    internal static Vector2i[] Around(int reach)
    {
        var offsets = new List<Vector2i>();
        for (var z = -reach; z <= reach; z++)
        for (var x = -reach; x <= reach; x++) offsets.Add(new Vector2i(x, z));
        offsets.Sort((a, b) => (a.X * a.X + a.Y * a.Y).CompareTo(b.X * b.X + b.Y * b.Y));
        return [.. offsets];
    }

    private static NearMesh Shape(World world, LevelPlots plots, Vector2i tile)
    {
        var (vertices, indices, parts) = (new List<RtVertex>(), new List<uint>(), new List<Part>());
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var i = 0; i < TileCells * TileCells; i++)
        {
            if (!plots.TryGetCell(tile * TileCells + new Vector2i(i % TileCells, i / TileCells), out var cell)) continue;
            var (firstVertex, firstIndex) = (vertices.Count, indices.Count);
            foreach (var index in cell.Buildings) BuildingMesh.Add(world, plots.All[index], vertices, indices);
            var (from, to) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
            foreach (ref readonly var vertex in CollectionsMarshal.AsSpan(vertices)[firstVertex..])
                (from, to) = (Vector3.ComponentMin(from, vertex.Position), Vector3.ComponentMax(to, vertex.Position));
            parts.Add(new Part(firstIndex, indices.Count - firstIndex, from, to));
            (min, max) = (Vector3.ComponentMin(min, from), Vector3.ComponentMax(max, to));
        }
        return new NearMesh([.. vertices], [.. indices], [.. parts], min, max);
    }

    internal static FarBoxes ShapeBoxes(World world, LevelPlots plots, Vector2i block)
    {
        var boxes = new List<BoxGpu>();
        var tiles = new (int First, int Count)[BlockTiles * BlockTiles];
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var tile = 0; tile < tiles.Length; tile++)
        {
            var first = boxes.Count;
            var corner = (block * BlockTiles + new Vector2i(tile % BlockTiles, tile / BlockTiles)) * TileCells;
            for (var i = 0; i < TileCells * TileCells; i++)
            {
                if (!plots.TryGetCell(corner + new Vector2i(i % TileCells, i / TileCells), out var cell)) continue;
                foreach (var index in cell.Buildings)
                {
                    ref readonly var plot = ref plots.All[index];
                    var (bottom, top) = BuildingMesh.Stand(world, plot);
                    var (middle, half, angle) = BuildingMesh.BoxOf(plot.Outline.Span);
                    var (wall, roof) = BuildingMesh.TintsOf(plot);
                    boxes.Add(new BoxGpu
                    {
                        X = middle.X, Bottom = bottom, Z = middle.Y, Top = top, HalfX = half.X, HalfZ = half.Y, Angle = angle,
                        Tints = wall | (uint)roof << 8
                    });
                    var reach = new Vector2(half.Length);
                    min = Vector3.ComponentMin(min, new Vector3(middle.X - reach.X, bottom, middle.Y - reach.Y));
                    max = Vector3.ComponentMax(max, new Vector3(middle.X + reach.X, top, middle.Y + reach.Y));
                }
            }
            tiles[tile] = (first, boxes.Count - first);
        }
        return new FarBoxes([.. boxes], tiles, min, max);
    }

    public void DrawShadow(ICommandList commands, in Render3DContext context, int cascade)
    {
        var project = context.CascadeViewProjections.Span[cascade];
        var isSet = false;
        foreach (var tile in _tiles.Values)
        {
            if (tile is not { Mesh: { } mesh, Vertices: not null } || !GpuRoads.IsInCascade(mesh.Min, mesh.Max, project)) continue;
            if (!isSet)
            {
                commands.SetPipeline(_shadowPipeline);
                commands.PushConstants(cascade);
                isSet = true;
            }
            commands.SetVertexBuffer(0, tile.Vertices);
            commands.SetIndexBuffer(tile.Indices!);
            foreach (var part in mesh.Parts)
                if (GpuRoads.IsInCascade(part.Min, part.Max, project)) commands.DrawIndexed(part.IndexCount, 1, part.FirstIndex);
        }
    }

    // Also changes once the buffers of a tile are on the GPU, which is when it can cast.
    public long LightShadowVersion
    {
        get
        {
            var ready = 0;
            foreach (var tile in _tiles.Values)
                if (tile.Vertices is { DeviceAddress: > 0 }) ready++;
            return _generation * 65536L + ready;
        }
    }

    public void CollectLightShadowCasters(Vector4 light, LightShadowCasters casters)
    {
        foreach (var tile in _tiles.Values)
        {
            if (tile is not { Mesh: { } mesh, Vertices: { DeviceAddress: > 0 } vertices } || !Reaches(mesh.Min, mesh.Max)) continue;
            foreach (var part in mesh.Parts)
            {
                if (!Reaches(part.Min, part.Max)) continue;
                casters.Add(new LightShadowCaster
                {
                    Row0 = Vector4.UnitX, Row1 = Vector4.UnitY, Row2 = Vector4.UnitZ,
                    Bounds = new Vector4((part.Min + part.Max) * 0.5f, (part.Max - part.Min).Length * 0.5f),
                    Positions = vertices.DeviceAddress, VertexStride = Marshal.SizeOf<RtVertex>(),
                    Indices = tile.Indices!, FirstIndex = part.FirstIndex, IndexCount = part.IndexCount
                });
            }
        }

        bool Reaches(Vector3 min, Vector3 max) => (Vector3.Clamp(light.Xyz, min, max) - light.Xyz).LengthSquared < light.W * light.W;
    }

    public void PrepareRtGeometry(ICommandList commands, in Render3DContext context, ref RtBuildBudget budget)
    {
        foreach (var tile in _tiles.Values)
        {
            if (tile is not { Mesh: { } mesh, Vertices: { } vertices, Indices: { } indices, Blas: null } || !IsTraced(mesh, context.Camera.Position)) continue;
            var triangles = mesh.Indices.Length / 3;
            var scratch = Math.Max(64UL * 1024UL, (ulong)triangles * 256UL);
            if (!budget.CanBuild(scratch)) return;
            budget.RecordBuild(scratch);
            tile.Blas = new GpuAccelerationStructure(topLevel: false);
            commands.BuildBlas(tile.Blas, [new BlasTriangleGeometry(vertices, 0UL, Marshal.SizeOf<RtVertex>(), mesh.Vertices.Length - 1,
                indices, 0UL, triangles, Index16: false, Opaque: true)], AccelerationStructureFlags.PreferFastTrace);
        }
    }

    public void CollectRtInstances(in Render3DContext context, RtInstanceCollector collector)
    {
        foreach (var tile in _tiles.Values)
        {
            if (tile is not { Mesh: { } mesh, Blas.DeviceAddress: > 0 } || !IsTraced(mesh, context.Camera.Position)) continue;
            collector.AddInstance(new TlasInstanceData
            {
                Row0 = Vector4.UnitX, Row1 = Vector4.UnitY, Row2 = Vector4.UnitZ,
                CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, RtRayMask.Terrain),
                SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.None),
                BlasDeviceAddress = tile.Blas.DeviceAddress
            }, new RtGeometryRecord
            {
                PositionAddr = tile.Vertices!.DeviceAddress, IndexAddr = tile.Indices!.DeviceAddress,
                KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.Terrain)
            });
        }
    }

    private static bool IsTraced(NearMesh mesh, Vector3 camera) =>
        (Vector3.Clamp(camera, mesh.Min, mesh.Max) - camera).LengthSquared < RtRange * RtRange;

    public void DrawDepth(ICommandList commands, in Render3DContext context)
    {
        var withNormals = context.WritesNormalRoughness;
        Draw(commands, withNormals ? _depthPipeline : _depthOnlyPipeline, null);
        DrawBoxes(commands, withNormals ? _farDepthPipeline : _farDepthOnlyPipeline, null);
    }

    public void DrawForward(ICommandList commands, in Render3DContext context)
    {
        if (_visible.Count > 0) Draw(commands, _forwardPipeline.For(context), _world.GpuTerrain);
        if (_visibleBoxes.Count > 0) DrawBoxes(commands, _farForwardPipeline.For(context), _world.GpuTerrain);
    }

    private void Draw(ICommandList commands, Pipeline pipeline, GpuTerrain? shadeWith)
    {
        if (_visible.Count == 0) return;
        commands.SetPipeline(pipeline);
        SetShading(commands, shadeWith);
        foreach (var tile in _visible)
        {
            commands.SetVertexBuffer(0, tile.Vertices!);
            commands.SetIndexBuffer(tile.Indices!);
            commands.DrawIndexed(tile.Mesh!.Indices.Length);
        }
    }

    private void DrawBoxes(ICommandList commands, Pipeline pipeline, GpuTerrain? shadeWith)
    {
        if (_visibleBoxes.Count == 0) return;
        commands.SetPipeline(pipeline);
        SetShading(commands, shadeWith);
        Block? bound = null;
        foreach (var (block, first, count) in _visibleBoxes)
        {
            if (block != bound) commands.SetStorageBuffer(10, block.Boxes!, writable: false);
            bound = block;
            commands.PushConstants(first);
            commands.Draw(count * 30);
        }
    }

    private void SetShading(ICommandList commands, GpuTerrain? terrain)
    {
        if (terrain is null) return;
        commands.SetTexture(16, terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        commands.SetTexture(19, terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        var uniforms = FarRoads.UniformsGpu.Of(_world);
        commands.PushUniforms(11, in uniforms);
    }

    public void Dispose() => Clear();
}
