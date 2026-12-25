using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Buildings;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>
///     The stamped roads and tracks too far away for a mesh of their own or for the ground to be painted: flat strips on the
///     ground, in one mesh for each square kilometre or so.
/// </summary>
// ponytail: they don't follow later sculpting until a spline near them changes, and roads that aren't stamped end with their mesh.
internal sealed class FarRoads : IDisposable
{
    private const int TileChunks = Level.SplineTileChunks;
    private const float TileSize = TileChunks * LevelChunk.Side;

    // Closer than this the road's own mesh is there, or the painted ground.
    private const float From = 1100f;
    private const float Range = 4500f;
    private const float WideRange = 9000f;
    private const float Wide = 7f;
    private const float RowSpacing = 12f;
    private const int UploadsPerFrame = 4;
    private const int StartsPerFrame = 4;

    /// <summary>How a road looks from far away.</summary>
    internal readonly record struct Look(uint Texture, Vector3 Tint, float Roughness);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Vertex
    {
        public Vector3 Position;
        public float Texture;
        public Vector3 Tint;
        public float Roughness;
    }

    /// <summary>What shades plain things far away, buildings too.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct UniformsGpu
    {
        public Vector4 LevelBounds;
        public uint LevelFlags;
        public int Seed;
        public uint Features;
        public float MaxTerrainHeight, Season, Wet, SnowLine, Pad;

        public static UniformsGpu Of(World world)
        {
            var (rain, intensity) = world.ResolveWeather();
            return new UniformsGpu
            {
                LevelBounds = world.LevelWorldBounds,
                LevelFlags = world.LevelFlags,
                Seed = world.Seed,
                Features = (uint)world.FrameFeatures,
                MaxTerrainHeight = MathF.Max(332f, world.TerrainHeightRange.Max + 22f),
                Season = world.Season,
                Wet = rain ? Math.Clamp(intensity * world.PrecipitationAmount * 1.4f, 0f, 1f) : 0f,
                SnowLine = world.SnowLine
            };
        }
    }

    // The wide ones' indices come first.
    internal sealed record Mesh(Vertex[] Vertices, uint[] Indices, int WideIndices, Vector3 Min, Vector3 Max);

    private sealed class Tile
    {
        public long Revision;
        public Task<Mesh>? Building;
        public Mesh? Shown;
        public GpuBuffer<Vertex>? Vertices;
        public GpuBuffer<uint>? Indices;

        public void Release()
        {
            Vertices?.Dispose();
            Indices?.Dispose();
            (Vertices, Indices, Shown) = (null, null, null);
        }
    }

    private readonly World _world;
    private readonly Func<LevelSpline, Look> _lookOf;
    private readonly Pipeline _depthPipeline;
    private readonly Pipeline _depthOnlyPipeline;
    private readonly LitPipeline _forwardPipeline;
    private readonly Dictionary<Vector2i, Tile> _tiles = [];
    private readonly List<(Tile Tile, int IndexCount)> _visible = [];
    private bool _isCutEverywhere;
    private float _from = From;
    private static readonly Vector2i[] NearestTiles = GpuBuildings.Around((int)(WideRange / TileSize) + 1);

    public FarRoads(World world, ShaderPool shaders, Func<LevelSpline, Look> lookOf)
    {
        _world = world;
        _lookOf = lookOf;
        var layout = new VertexBufferLayout().Push(VertexFormat.Float, 4).Push(VertexFormat.Float, 4);
        _depthPipeline = Depth("road_far_depth");
        _depthOnlyPipeline = Depth("road_far_depth_only");
        _forwardPipeline = new LitPipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/road_far_forward"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.None)
        });

        Pipeline Depth(string shader) => new(new PipelineDescription(shaders.GetOrLoad($"Assets/Shaders/{shader}"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
    }

    /// <param name="nearReach">How far around the camera what's nearer is there. These take the place of what isn't.</param>
    public void Prepare(in Render3DContext context, float nearReach)
    {
        _from = Math.Clamp(nearReach, 0f, From);
        _visible.Clear();
        if (_world.Level is not { Stamps.Count: > 0 } level || _world.GpuTerrain is null)
        {
            if (_tiles.Count > 0) Clear();
            return;
        }
        if (level.IsCutEverywhere != _isCutEverywhere)
        {
            Clear();
            _isCutEverywhere = level.IsCutEverywhere;
        }

        var camera = context.Camera.Position.Xz;
        foreach (var (at, tile) in _tiles)
            if (Distance(at) > WideRange + TileSize)
            {
                tile.Release();
                _tiles.Remove(at);
            }
        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(context.ViewProjection, planes);
        var (uploads, starts) = (0, 0);
        var middle = new Vector2i((int)MathF.Floor(camera.X / TileSize), (int)MathF.Floor(camera.Y / TileSize));
        foreach (var offset in NearestTiles)
        {
            var at = middle + offset;
            var distance = Distance(at);
            if (distance > WideRange) continue;
            var corner = new Vector2(at.X, at.Y) * TileSize;
            if (((corner - camera).LengthSquared < _from * _from) && ((corner + new Vector2(TileSize) - camera).LengthSquared < _from * _from) &&
                ((corner + new Vector2(TileSize, 0f) - camera).LengthSquared < _from * _from) &&
                ((corner + new Vector2(0f, TileSize) - camera).LengthSquared < _from * _from)) continue;
            var revision = level.SplineTileRevision(at);
            if (revision == 0) continue;

            if (!_tiles.TryGetValue(at, out var tile)) _tiles[at] = tile = new Tile { Revision = -1 };
            if (tile.Building is { IsCompleted: true } done && uploads < UploadsPerFrame)
            {
                tile.Release();
                tile.Shown = done.GetAwaiter().GetResult();
                tile.Building = null;
                if (tile.Shown.Indices.Length > 0)
                {
                    tile.Vertices = new GpuBuffer<Vertex>(BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };
                    tile.Indices = new GpuBuffer<uint>(BufferUsage.Index) { Placement = MemoryPlacement.DeviceMapped };
                    tile.Vertices.SetData(tile.Shown.Vertices);
                    tile.Indices.SetData(tile.Shown.Indices);
                    uploads++;
                }
            }
            if (tile.Building is null && tile.Revision != revision && starts < StartsPerFrame)
            {
                starts++;
                tile.Revision = revision;
                tile.Building = Start(SplinesIn(level, at), corner);
            }
            if (tile is not { Shown: { } mesh, Vertices: not null }) continue;
            var count = distance > Range ? mesh.WideIndices : mesh.Indices.Length;
            if (count > 0 && GpuDistantTrees.AabbInFrustum((mesh.Min + mesh.Max) * 0.5f, (mesh.Max - mesh.Min) * 0.5f, planes))
                _visible.Add((tile, count));
        }

        float Distance(Vector2i at)
        {
            var min = new Vector2(at.X, at.Y) * TileSize;
            return (Vector2.Clamp(camera, min, min + new Vector2(TileSize)) - camera).Length;
        }
    }

    // Apart from Prepare, which would otherwise allocate the closure for each tile in every frame.
    private Task<Mesh> Start(List<(LevelSpline Spline, Look Look)> splines, Vector2 corner)
    {
        var ground = _isCutEverywhere ? null : _world;
        return Streaming.Run(() => Build(splines, corner, ground));
    }

    private List<(LevelSpline Spline, Look Look)> SplinesIn(Level level, Vector2i tile)
    {
        var found = new HashSet<LevelSpline>();
        var min = new Vector2(tile.X, tile.Y) * TileSize;
        level.Stamps.Near(min, min + new Vector2(TileSize - 1f), found);
        var splines = new List<(LevelSpline Spline, Look Look)>();
        foreach (var spline in found)
            // Where the ground is cut everywhere it's painted everywhere too.
            // Most rails lie in a street.
            if (spline.Kind != SplineKind.River && spline.Road is not { HasRails: true } && (spline.Road is not null || !_isCutEverywhere && spline.MaterialId != 0))
                splines.Add((spline, _lookOf(spline)));
        splines.Sort((a, b) => b.Spline.Width.CompareTo(a.Spline.Width));
        return splines;
    }

    /// <summary>Builds the strips of a tile.</summary>
    /// <param name="ground">Lies under them where it isn't cut for the splines.</param>
    internal static Mesh Build(List<(LevelSpline Spline, Look Look)> splines, Vector2 corner, World? ground)
    {
        List<Vertex> vertices = [];
        List<uint> indices = [];
        var wide = 0;
        foreach (var (spline, look) in splines)
        {
            var samples = LevelSplineMath.SampleBySpacing(spline, RowSpacing, stepsPerSegment: 4);
            // The last sample may stop short of the end.
            if (LevelSplineMath.SamplePolyline(spline, 4) is [.., var end] && (end.Position - samples[^1].Position).LengthSquared > 1e-4f) samples.Add(end);
            var isJoined = false;
            for (var i = 0; i < samples.Count - 1; i++)
            {
                var middle = (samples[i].Position.Xz + samples[i + 1].Position.Xz) * 0.5f - corner;
                if (middle.X < 0f || middle.Y < 0f || middle.X >= TileSize || middle.Y >= TileSize)
                {
                    isJoined = false;
                    continue;
                }
                if (!isJoined) AddRow(samples[i], spline, look);
                AddRow(samples[i + 1], spline, look);
                isJoined = true;
                var next = (uint)vertices.Count - 2;
                indices.AddRange([next, next - 2, next + 1, next + 1, next - 2, next - 1]);
            }
            if (spline.Width >= Wide) wide = indices.Count;
        }
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (ref readonly var vertex in CollectionsMarshal.AsSpan(vertices))
            (min, max) = (Vector3.ComponentMin(min, vertex.Position), Vector3.ComponentMax(max, vertex.Position));
        return new Mesh([.. vertices], [.. indices], wide, min, max);

        void AddRow(in SplineSample sample, LevelSpline spline, in Look look)
        {
            var along = sample.Tangent.Xz;
            along = along.LengthSquared > 1e-8f ? Vector2.Normalize(along) : Vector2.UnitY;
            var side = new Vector2(-along.Y, along.X) * (spline.Width * 0.5f);
            var height = LevelSplineMath.EvaluateGradedHeight(spline, sample.SegmentIndex, sample.SegmentT);
            var isBridge = RoadPath.IsBridge(spline, sample.SegmentIndex + sample.SegmentT);
            for (var i = -1; i <= 1; i += 2)
            {
                var at = sample.Position.Xz + side * i;
                var y = ground?.HeightWithoutSplines(at.X, at.Y) ?? sample.Position.Y;
                if (isBridge) y = MathF.Max(y, height);
                vertices.Add(new Vertex
                {
                    Position = new Vector3(at.X, y + 0.1f, at.Y), Texture = look.Texture, Tint = look.Tint, Roughness = look.Roughness
                });
            }
        }
    }

    public void DrawDepth(ICommandList commands, in Render3DContext context) =>
        Draw(commands, context.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline, null);

    public void DrawForward(ICommandList commands, in Render3DContext context) =>
        Draw(commands, _forwardPipeline.For(context), _world.GpuTerrain);

    private void Draw(ICommandList commands, Pipeline pipeline, GpuTerrain? shadeWith)
    {
        if (_visible.Count == 0) return;
        commands.SetPipeline(pipeline);
        commands.PushConstants(_from);
        if (shadeWith is not null)
        {
            commands.SetTexture(16, shadeWith.HeightAtlas, Sampler.LinearMipmapRepeat);
            commands.SetTexture(19, shadeWith.VistaAtlas, Sampler.LinearMipmapRepeat);
            var uniforms = UniformsGpu.Of(_world);
            commands.PushUniforms(11, in uniforms);
        }
        foreach (var (tile, count) in _visible)
        {
            commands.SetVertexBuffer(0, tile.Vertices!);
            commands.SetIndexBuffer(tile.Indices!);
            commands.DrawIndexed(count);
        }
    }

    public void Clear()
    {
        foreach (var tile in _tiles.Values) tile.Release();
        _tiles.Clear();
        _visible.Clear();
    }

    public void Dispose() => Clear();
}
