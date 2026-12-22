using System.IO.Compression;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>
///     Draws the paved roads of <see cref="World.Roads" />. They cast no shadows and ray tracing sees the ground under them.
/// </summary>
// ponytail: a curb is too low for either to show. Add them to the shadow cascades and the traced scene once bridges exist.
public sealed class GpuRoads : ICustomGeometry3D, IDisposable
{
    private const uint FlagEdgeLines = 1;
    private const uint FlagYellowCentre = 2;
    private const uint FlagCracks = 4;
    private const uint FlagTurnRoad = 8;
    private const uint FlagTurnSidewalk = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct DetailGpu
    {
        public float Along, Side, Size, Depth;
        public float Cos, Sin, Stretch, Seed;
        public uint Kind, Pad0, Pad1, Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TexturesGpu
    {
        public uint Color, Normal, Orm;
        public float Tile;
        public Vector3 Tint;
        public float Roughness;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UniformsGpu
    {
        public float HalfWidth, Lanes;
        public uint CentreLine, Flags;
        public float Wear, Season, Wet, Pad0;
        public TexturesGpu Road, Sidewalk, Curb, Gravel, Manhole, Drain;
        public Vector4 LevelBounds;
        public uint LevelFlags;
        public int Seed;
        public uint Features;
        public float MaxTerrainHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Push(uint FirstDetail, uint DetailCount);

    private sealed class RoadBuffers : IDisposable
    {
        public readonly GpuBuffer<RoadVertex> Vertices = new(BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };
        public readonly GpuBuffer<uint> Indices = new(BufferUsage.Index) { Placement = MemoryPlacement.DeviceMapped };
        public readonly GpuBuffer<DetailGpu> Details = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

        public void Dispose()
        {
            Vertices.Dispose();
            Indices.Dispose();
            Details.Dispose();
        }
    }

    private readonly World _world;
    private readonly IGraphicsDevice _device;
    private readonly Pipeline _depthPipeline;
    private readonly Pipeline _depthOnlyPipeline;
    private readonly LitPipeline _forwardPipeline;
    private readonly Dictionary<Road, RoadBuffers> _buffers = [];
    private readonly List<Road> _gone = [];
    private readonly List<Road> _shown = [];
    private readonly List<Road> _next = []; // being built, to be shown once they are
    private readonly List<(Road Road, RoadBuffers Buffers, RoadChunk Chunk)> _visible = [];
    private readonly Dictionary<string, GPUTexture> _textures = [];
    private readonly Dictionary<SurfaceMaterial, (uint Albedo, uint Normal, uint Orm)> _materials = new(ReferenceEqualityComparer.Instance);

    internal GpuRoads(World world, IGraphicsDevice device, ShaderPool shaders)
    {
        _world = world;
        _device = device;
        var layout = new VertexBufferLayout()
            .Push(VertexFormat.Float, 4)
            .Push(VertexFormat.Float, 4)
            .Push(VertexFormat.Float, 4);
        _depthPipeline = Depth("road_depth");
        _depthOnlyPipeline = Depth("road_depth_only");
        _forwardPipeline = new LitPipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/road_forward"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.Back)
        });

        Pipeline Depth(string shader) => new(new PipelineDescription(shaders.GetOrLoad($"Assets/Shaders/{shader}"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
    }

    /// <summary>Loads the textures of a level's material and gives their bindless indices plus one.</summary>
    internal Func<SurfaceMaterial, (uint Albedo, uint Normal, uint Orm)>? MaterialTextureResolver { get; set; }

    /// <summary>Pieces of road drawn in the last frame.</summary>
    public int VisibleChunks => _visible.Count;

    internal void ResetForLevelSwitch()
    {
        _materials.Clear();
        _shown.Clear();
        _next.Clear();
    }

    public void Prepare(ICommandList commands, in Render3DContext context)
    {
        _visible.Clear();
        var roads = _world.Roads.Roads;
        for (var i = _shown.Count - 1; i >= 0; i--)
            if (!IsThere(roads, _shown[i].Spline.Id))
                _shown.RemoveAt(i);
        foreach (var road in roads) Show(road);
        foreach (var road in _buffers.Keys)
            if (!_shown.Contains(road))
                _gone.Add(road);
        foreach (var road in _gone)
            if (_buffers.Remove(road, out var buffers))
                buffers.Dispose();
        _gone.Clear();
        // The roads read the terrain's maps.
        if (roads.Count == 0 || _world.GpuTerrain is null) return;

        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(context.ViewProjection, planes);
        foreach (var road in _shown)
        {
            if (!_buffers.TryGetValue(road, out var buffers)) _buffers[road] = buffers = Upload(road);
            foreach (var chunk in road.Mesh.Chunks)
                if (GpuDistantTrees.AabbInFrustum((chunk.Min + chunk.Max) * 0.5f, (chunk.Max - chunk.Min) * 0.5f, planes))
                    _visible.Add((road, buffers, chunk));
        }
    }

    // While a road is being reshaped, the last mesh that got done is drawn until the next one is.
    private void Show(Road road)
    {
        var shown = _shown.FindIndex(r => r.Spline.Id == road.Spline.Id);
        if (shown >= 0 && _shown[shown] == road) return;
        if (shown < 0) _shown.Add(road);
        else if (road.HasMesh) _shown[shown] = road;
        else
        {
            var next = _next.FindIndex(r => r.Spline.Id == road.Spline.Id);
            if (next < 0) _next.Add(road);
            else if (_next[next].HasMesh) (_shown[shown], _next[next]) = (_next[next], road);
            return;
        }
        _next.RemoveAll(r => r.Spline.Id == road.Spline.Id);
    }

    private static bool IsThere(IReadOnlyList<Road> roads, Guid splineId)
    {
        foreach (var road in roads)
            if (road.Spline.Id == splineId)
                return true;
        return false;
    }

    private static RoadBuffers Upload(Road road)
    {
        var buffers = new RoadBuffers();
        buffers.Vertices.SetData(road.Mesh.Vertices);
        buffers.Indices.SetData(MemoryMarshal.Cast<int, uint>(road.Mesh.Indices));
        var details = new DetailGpu[Math.Max(1, road.Mesh.Details.Length)];
        for (var i = 0; i < road.Mesh.Details.Length; i++)
        {
            var detail = road.Mesh.Details[i];
            var (sin, cos) = MathF.SinCos(MathHelper.DegreesToRadians(detail.Rotation));
            details[i] = new DetailGpu
            {
                Along = detail.Along, Side = detail.Side, Size = MathF.Max(0.01f, detail.Size), Depth = detail.Depth,
                Cos = cos, Sin = sin, Stretch = detail.Stretch, Seed = RoadPath.SeedOf(detail.Id), Kind = (uint)detail.Kind
            };
        }
        buffers.Details.SetData(details);
        return buffers;
    }

    public void DrawDepth(ICommandList commands, in Render3DContext context) =>
        Draw(commands, context.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline, null);

    public void DrawForward(ICommandList commands, in Render3DContext context)
    {
        if (_visible.Count > 0) Draw(commands, _forwardPipeline.For(context.Scene), _world.GpuTerrain);
    }

    private void Draw(ICommandList commands, Pipeline pipeline, GpuTerrain? shadeWith)
    {
        if (_visible.Count == 0) return;
        commands.SetPipeline(pipeline);
        if (shadeWith is not null)
        {
            commands.SetTexture(16, shadeWith.HeightAtlas, Sampler.LinearMipmapRepeat);
            commands.SetTexture(19, shadeWith.VistaAtlas, Sampler.LinearMipmapRepeat);
        }
        RoadBuffers? bound = null;
        foreach (var (road, buffers, chunk) in _visible)
        {
            if (buffers != bound)
            {
                bound = buffers;
                commands.SetVertexBuffer(0, buffers.Vertices);
                commands.SetIndexBuffer(buffers.Indices);
                if (shadeWith is not null)
                {
                    commands.SetStorageBuffer(10, buffers.Details, writable: false);
                    var uniforms = Uniforms(road);
                    commands.PushUniforms(11, in uniforms);
                }
            }
            if (shadeWith is not null) commands.PushConstants(new Push((uint)chunk.FirstDetail, (uint)chunk.DetailCount));
            commands.DrawIndexed(chunk.IndexCount, 1, chunk.FirstIndex, 0, 0);
        }
    }

    private UniformsGpu Uniforms(Road road)
    {
        var profile = road.Path.Profile;
        var (rain, intensity) = _world.ResolveWeather();
        var flags = 0u;
        if (profile.EdgeLines) flags |= FlagEdgeLines;
        if (profile.YellowCentreLine) flags |= FlagYellowCentre;
        if (profile.Surface is { MaterialId: null, Texture: RoadTexture.Asphalt }) flags |= FlagCracks;
        if (HasNoDirection(profile.Surface)) flags |= FlagTurnRoad;
        if (HasNoDirection(profile.SidewalkSurface)) flags |= FlagTurnSidewalk;
        var hasManhole = false;
        var hasDrain = false;
        foreach (var detail in profile.Details)
        {
            hasManhole |= detail.Kind == RoadDetailKind.Manhole;
            hasDrain |= detail.Kind == RoadDetailKind.Drain;
        }
        return new UniformsGpu
        {
            HalfWidth = road.Path.HalfWidth,
            Lanes = Math.Max(1, profile.Lanes),
            CentreLine = (uint)profile.CentreLine,
            Flags = flags,
            Wear = Math.Clamp(profile.Wear, 0f, 1f),
            Season = _world.Season,
            Wet = rain ? Math.Clamp(intensity * _world.PrecipitationAmount * 1.4f, 0f, 1f) : 0f,
            Road = Textures(profile.Surface),
            Sidewalk = Textures(profile.SidewalkSurface),
            Curb = Textures(profile.CurbSurface),
            Gravel = Textures(new RoadSurface(RoadTexture.Gravel)),
            Manhole = hasManhole ? BuiltIn("manhole", 1f, 1.5f, 0.55f) : default,
            Drain = hasDrain ? BuiltIn("drain", 1f, 0.9f, 0.6f) : default,
            LevelBounds = _world.LevelWorldBounds,
            LevelFlags = _world.LevelFlags,
            Seed = _world.Seed,
            Features = (uint)_world.FrameFeatures,
            MaxTerrainHeight = MathF.Max(332f, _world.TerrainHeightRange.Max + 22f)
        };
    }

    private static bool HasNoDirection(RoadSurface surface) =>
        surface is { MaterialId: null, Texture: RoadTexture.Asphalt or RoadTexture.Concrete or RoadTexture.Gravel };

    private TexturesGpu Textures(RoadSurface surface)
    {
        if (surface.MaterialId is { } id && _world.Level?.Materials[id] is { } material)
        {
            if (!_materials.TryGetValue(material, out var own))
                _materials[material] = own = MaterialTextureResolver?.Invoke(material) ?? default;
            if (own.Albedo != 0)
                return new TexturesGpu
                {
                    Color = own.Albedo, Normal = own.Normal, Orm = own.Orm, Tile = MathF.Max(0.05f, material.TileMeters),
                    Tint = Vector3.One, Roughness = material.Roughness
                };
        }
        // The tile sizes are those of the photographed ground.
        return surface.Texture switch
        {
            RoadTexture.Concrete => BuiltIn("concrete", 2f, 3f, 0.86f),
            RoadTexture.Cobblestone => BuiltIn("cobblestone", 2.4f, 0.75f, 0.72f),
            RoadTexture.Slabs => BuiltIn("slabs", 2f, 1.5f, 0.86f),
            RoadTexture.Bricks => BuiltIn("bricks", 1.8f, 1.2f, 0.88f),
            RoadTexture.Gravel => BuiltIn("gravel", 1.6f, 0.95f, 0.93f),
            _ => BuiltIn("asphalt", 4f, 1.15f, 0.88f)
        };
    }

    private TexturesGpu BuiltIn(string name, float tile, float brightness, float roughness) => new()
    {
        Color = Load($"{name}_color", srgb: true), Normal = Load($"{name}_normal", srgb: false), Tile = tile,
        Tint = new Vector3(brightness), Roughness = roughness
    };

    // Loaded when the first road needs it, so levels without roads pay nothing.
    private uint Load(string name, bool srgb)
    {
        if (_textures.TryGetValue(name, out var loaded)) return MaterialRecord.Texture(loaded);
        using var packed = typeof(GpuRoads).Assembly.GetManifestResourceStream($"Sundex.Render3D.Landscape.Assets.Textures.Roads.{name}.ktx2.gz")
                           ?? throw new InvalidOperationException($"The road texture {name} isn't embedded.");
        using var unpacked = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionMode.Decompress)) gzip.CopyTo(unpacked);
        unpacked.Position = 0;
        var image = Ktx2Image.Read(unpacked);
        var texture = image.CreateTexture(format: image.ResolveColorSpace(srgb));
        _device.RegisterBindless(texture);
        _textures[name] = texture;
        return MaterialRecord.Texture(texture);
    }

    public void Dispose()
    {
        foreach (var buffers in _buffers.Values) buffers.Dispose();
        foreach (var texture in _textures.Values) texture.Dispose();
        _buffers.Clear();
        _textures.Clear();
    }
}
