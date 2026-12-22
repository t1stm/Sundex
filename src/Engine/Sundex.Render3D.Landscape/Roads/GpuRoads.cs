using System.IO.Compression;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>
///     Draws the paved roads of <see cref="World.Roads" />. Only bridges cast shadows and are in the traced scene, which has the ground in
///     place of other roads.
/// </summary>
public sealed class GpuRoads : ICustomGeometry3D, IRtGeometryProvider, IDisposable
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
        public float Wear, Season, Wet, SnowLine;
        public TexturesGpu Road, Sidewalk, Curb, Gravel, Manhole, Drain;
        public Vector4 LevelBounds;
        public uint LevelFlags;
        public int Seed;
        public uint Features;
        public float MaxTerrainHeight;
        public float RailGauge, Pad0, Pad1, Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Push(uint FirstDetail, uint DetailCount);

    private sealed class RoadBuffers : IDisposable
    {
        public readonly GpuBuffer<RoadVertex> Vertices = new(BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };
        public readonly GpuBuffer<uint> Indices = new(BufferUsage.Index) { Placement = MemoryPlacement.DeviceMapped };
        public readonly GpuBuffer<DetailGpu> Details = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

        public BridgeShape? Bridges;

        public void Dispose()
        {
            Vertices.Dispose();
            Indices.Dispose();
            Details.Dispose();
            Bridges?.Dispose();
        }
    }

    // The chunks of a road with a bridge in them, as rays see them.
    private sealed class BridgeShape : IDisposable
    {
        private const BufferUsage Usage = BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        public readonly GpuBuffer<RtVertex> Vertices = new(BufferUsage.Vertex | Usage) { Placement = MemoryPlacement.DeviceMapped };
        public readonly GpuBuffer<uint> Indices = new(BufferUsage.Index | Usage) { Placement = MemoryPlacement.DeviceMapped };
        public readonly List<RoadChunk> Chunks = [];
        public GpuAccelerationStructure? Blas;

        public void Dispose()
        {
            Vertices.Dispose();
            Indices.Dispose();
            Blas?.Dispose();
        }
    }

    // A road that's drawn, and the one that takes its place once it's built.
    private sealed class Shown(Road road)
    {
        public Road Road = road;
        public RoadBuffers? Buffers;
        public Road? Next;

        public void Show(Road road)
        {
            Release();
            (Road, Next) = (road, null);
        }

        public void Release()
        {
            Buffers?.Dispose();
            Buffers = null;
            Road.ReleaseMesh();
        }
    }

    // From there on they're FarRoads.
    private const float Range = 1200f;
    private const int UploadsPerFrame = 8;
    private const float RtRange = 250f;

    private readonly World _world;
    private readonly IGraphicsDevice _device;
    private readonly FarRoads _far;
    private readonly Pipeline _depthPipeline;
    private readonly Pipeline _depthOnlyPipeline;
    private readonly Pipeline _shadowPipeline;
    private readonly LitPipeline _forwardPipeline;
    private readonly Dictionary<Guid, Shown> _shown = [];
    private readonly HashSet<Road> _near = [];
    private Vector2 _nearTo;
    private int _nearVersion = -1;
    private readonly List<(Road Road, RoadBuffers Buffers, RoadChunk Chunk)> _visible = [];
    private readonly List<(RoadBuffers Buffers, RoadChunk Chunk)> _casters = [];
    private long _bridgeGeneration;
    private readonly Dictionary<string, GPUTexture> _textures = [];
    private readonly Dictionary<SurfaceMaterial, (uint Albedo, uint Normal, uint Orm)> _materials = new(ReferenceEqualityComparer.Instance);

    internal GpuRoads(World world, IGraphicsDevice device, ShaderPool shaders)
    {
        _world = world;
        _device = device;
        _far = new FarRoads(world, shaders, LookOf);
        var layout = new VertexBufferLayout()
            .Push(VertexFormat.Float, 4)
            .Push(VertexFormat.Float, 4)
            .Push(VertexFormat.Float, 4)
            .Push(VertexFormat.Float, 2);
        _depthPipeline = Depth("road_depth");
        _depthOnlyPipeline = Depth("road_depth_only");
        _forwardPipeline = new LitPipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/road_forward"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.Back)
        });

        _shadowPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/road_shadow"), [layout], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true)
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
        _far.Clear();
        foreach (var shown in _shown.Values) shown.Release();
        _shown.Clear();
        _nearVersion = -1;
        _bridgeGeneration++;
    }

    public void Prepare(ICommandList commands, in Render3DContext context)
    {
        _far.Prepare(context);
        _visible.Clear();
        _casters.Clear();
        var roads = _world.Roads;
        var camera = context.Camera.Position.Xz;
        if (_nearVersion != roads.Version || (camera - _nearTo).LengthSquared > 16f * 16f)
        {
            (_nearVersion, _nearTo) = (roads.Version, camera);
            _near.Clear();
            roads.Near(camera, Range, _near);
            foreach (var (id, shown) in _shown)
                if (roads.Of(id) is not { } road || !_near.Contains(road))
                {
                    if (shown.Buffers?.Bridges is not null) _bridgeGeneration++;
                    shown.Release();
                    _shown.Remove(id);
                }
        }
        // The roads read the terrain's maps.
        if (_near.Count == 0 || _world.GpuTerrain is null) return;

        // The first ones are waited for, and those that come into range later appear as they get done.
        var first = _shown.Count == 0;
        if (first)
            foreach (var road in _near)
                _ = road.HasMesh;
        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(context.ViewProjection, planes);
        var uploads = 0;
        foreach (var road in _near)
        {
            if (!_shown.TryGetValue(road.Spline.Id, out var shown)) _shown[road.Spline.Id] = shown = new Shown(road);
            // While a road is being reshaped, the last mesh that got done is drawn until the next one is.
            if (shown.Road == road) shown.Next = null;
            else if (shown.Buffers is null || road.HasMesh) shown.Show(road);
            else if (shown.Next is null) shown.Next = road;
            else if (shown.Next.HasMesh)
            {
                shown.Show(shown.Next);
                shown.Next = road;
            }
            if (shown.Buffers is null)
            {
                if (!first && (uploads >= UploadsPerFrame || !shown.Road.HasMesh)) continue;
                shown.Buffers = Upload(shown.Road);
                uploads++;
                if (shown.Buffers.Bridges is not null) _bridgeGeneration++;
            }
            if (shown.Buffers.Bridges is { } bridges)
                foreach (var chunk in bridges.Chunks)
                    _casters.Add((shown.Buffers, chunk));
            foreach (var chunk in shown.Road.Mesh.Chunks)
                if (GpuDistantTrees.AabbInFrustum((chunk.Min + chunk.Max) * 0.5f, (chunk.Max - chunk.Min) * 0.5f, planes))
                    _visible.Add((shown.Road, shown.Buffers, chunk));
        }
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
        if (road.Path.Profile.Bridges.Count > 0) buffers.Bridges = ShapeOf(road);
        return buffers;
    }

    private static BridgeShape? ShapeOf(Road road)
    {
        var (vertices, indices) = (new List<RtVertex>(), new List<uint>());
        BridgeShape? shape = null;
        foreach (var chunk in road.Mesh.Chunks)
        {
            if (!chunk.IsBridge) continue;
            shape ??= new BridgeShape();
            shape.Chunks.Add(chunk);
            var by = vertices.Count - chunk.FirstVertex;
            foreach (ref readonly var vertex in road.Mesh.Vertices.Slice(chunk.FirstVertex, chunk.VertexCount))
                // As the traced ground: the root of the color, and how rough it is.
                vertices.Add(new RtVertex
                {
                    Position = vertex.Position, PackedOctNormal = RtVertex.PackOctNormal(vertex.Normal),
                    PackedTintAo = (RoadPart)vertex.Part is RoadPart.Roadway or RoadPart.YieldingRoadway
                        ? RtVertex.PackTintAo(70, 70, 70, 225) : RtVertex.PackTintAo(138, 136, 130, 225)
                });
            foreach (var index in road.Mesh.Indices.Slice(chunk.FirstIndex, chunk.IndexCount)) indices.Add((uint)(index + by));
        }
        shape?.Vertices.SetData(CollectionsMarshal.AsSpan(vertices));
        shape?.Indices.SetData(CollectionsMarshal.AsSpan(indices));
        return shape;
    }

    public void DrawShadow(ICommandList commands, in Render3DContext context, int cascade)
    {
        var project = context.CascadeViewProjections.Span[cascade];
        RoadBuffers? bound = null;
        foreach (var (buffers, chunk) in _casters)
        {
            if (!IsInCascade(chunk, project)) continue;
            if (bound is null)
            {
                commands.SetPipeline(_shadowPipeline);
                commands.PushConstants(cascade);
            }
            if (buffers != bound)
            {
                bound = buffers;
                commands.SetVertexBuffer(0, buffers.Vertices);
                commands.SetIndexBuffer(buffers.Indices);
            }
            commands.DrawIndexed(chunk.IndexCount, 1, chunk.FirstIndex, 0, 0);
        }

        // What's nearer to the sun than the cascade still shadows it.
        static bool IsInCascade(in RoadChunk chunk, in Matrix4 project)
        {
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector4((i & 1) == 0 ? chunk.Min.X : chunk.Max.X, (i & 2) == 0 ? chunk.Min.Y : chunk.Max.Y, (i & 4) == 0 ? chunk.Min.Z : chunk.Max.Z, 1f);
                var at = (corner * project).Xy;
                (min, max) = (Vector2.ComponentMin(min, at), Vector2.ComponentMax(max, at));
            }
            return min.X <= 1f && max.X >= -1f && min.Y <= 1f && max.Y >= -1f;
        }
    }

    // Also changes once the buffers of a bridge are on the GPU, which is when it can cast.
    public long LightShadowVersion
    {
        get
        {
            var ready = 0;
            foreach (var (buffers, _) in _casters)
                if (buffers.Vertices.DeviceAddress > 0) ready++;
            return _bridgeGeneration * 65536L + ready;
        }
    }

    public void CollectLightShadowCasters(Vector4 light, LightShadowCasters casters)
    {
        foreach (var (buffers, chunk) in _casters)
        {
            if (buffers.Vertices.DeviceAddress == 0) continue;
            casters.Add(new LightShadowCaster
            {
                Row0 = Vector4.UnitX, Row1 = Vector4.UnitY, Row2 = Vector4.UnitZ,
                Bounds = new Vector4((chunk.Min + chunk.Max) * 0.5f, (chunk.Max - chunk.Min).Length * 0.5f),
                Positions = buffers.Vertices.DeviceAddress, VertexStride = Marshal.SizeOf<RoadVertex>(),
                Indices = buffers.Indices, FirstIndex = chunk.FirstIndex, IndexCount = chunk.IndexCount
            });
        }
    }

    public void PrepareRtGeometry(ICommandList commands, in Render3DContext context, ref RtBuildBudget budget)
    {
        foreach (var shown in _shown.Values)
        {
            if (shown.Buffers?.Bridges is not { Blas: null } bridges || !IsNear(bridges, context.Camera.Position)) continue;
            var triangles = bridges.Indices.Capacity / 3;
            var scratch = Math.Max(64UL * 1024UL, (ulong)triangles * 256UL);
            if (!budget.CanBuild(scratch)) return;
            budget.RecordBuild(scratch);
            bridges.Blas = new GpuAccelerationStructure(topLevel: false);
            commands.BuildBlas(bridges.Blas, [new BlasTriangleGeometry(bridges.Vertices, 0UL, Marshal.SizeOf<RtVertex>(), bridges.Vertices.Capacity - 1,
                bridges.Indices, 0UL, triangles, Index16: false, Opaque: true)], AccelerationStructureFlags.PreferFastTrace);
        }
    }

    public void CollectRtInstances(in Render3DContext context, RtInstanceCollector collector)
    {
        foreach (var shown in _shown.Values)
        {
            if (shown.Buffers?.Bridges is not { Blas.DeviceAddress: > 0 } bridges || !IsNear(bridges, context.Camera.Position)) continue;
            collector.AddInstance(new TlasInstanceData
            {
                Row0 = Vector4.UnitX, Row1 = Vector4.UnitY, Row2 = Vector4.UnitZ,
                CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, RtRayMask.Terrain),
                SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.None),
                BlasDeviceAddress = bridges.Blas.DeviceAddress
            }, new RtGeometryRecord
            {
                PositionAddr = bridges.Vertices.DeviceAddress, IndexAddr = bridges.Indices.DeviceAddress,
                KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.Terrain)
            });
        }
    }

    private static bool IsNear(BridgeShape bridges, Vector3 camera)
    {
        foreach (var chunk in bridges.Chunks)
            if ((Vector3.Clamp(camera, chunk.Min, chunk.Max) - camera).LengthSquared < RtRange * RtRange) return true;
        return false;
    }

    public void DrawDepth(ICommandList commands, in Render3DContext context)
    {
        Draw(commands, context.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline, null);
        _far.DrawDepth(commands, context);
    }

    public void DrawForward(ICommandList commands, in Render3DContext context)
    {
        if (_visible.Count > 0) Draw(commands, _forwardPipeline.For(context.Scene), _world.GpuTerrain);
        _far.DrawForward(commands, context);
    }

    // What's painted along a spline that isn't a road looks like that material on average.
    private FarRoads.Look LookOf(LevelSpline spline)
    {
        var material = _world.Level?.Materials[spline.MaterialId];
        var surface = spline.Road?.Surface ?? new RoadSurface(RoadTexture.Asphalt) { MaterialId = spline.MaterialId };
        if (spline.Road is null && material is not { AlbedoTexture.Length: > 0 })
            return material is null ? default : new FarRoads.Look(0, (material.Low + material.High) * 0.5f, material.Roughness);
        var textures = Textures(surface);
        return new FarRoads.Look(textures.Color, textures.Tint, textures.Roughness);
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
            SnowLine = _world.SnowLine,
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
            MaxTerrainHeight = MathF.Max(332f, _world.TerrainHeightRange.Max + 22f),
            RailGauge = profile.RailGauge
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
        _far.Dispose();
        foreach (var shown in _shown.Values) shown.Release();
        foreach (var texture in _textures.Values) texture.Dispose();
        _shown.Clear();
        _textures.Clear();
    }
}
