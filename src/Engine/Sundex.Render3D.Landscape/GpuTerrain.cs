using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>Live diagnostics for the nested GPU terrain clipmap.</summary>
public readonly record struct GpuTerrainStats(
    int CameraTiles,
    int ShadowTiles,
    int ClipmapStripDispatches,
    float HorizonRadiusMeters);

/// <summary>
///     Infinite camera-centered GPU nested geometry clipmap terrain (8 concentric LOD rings covering
///     0 m to 14.3 km in 360° = 28.6 km diameter) backed by an 8-layer 512×512 toroidal R32Float height
///     atlas + RGBA8Unorm splat/biome atlas updated incrementally on the GPU as the camera moves.
/// </summary>
public sealed class GpuTerrain : ICustomGeometry3D, IRtGeometryProvider, IDisposable
{
    public const int NumLevels = 8;
    public const int TexSize = 512;
    private const int VistaTexSize = 256;
    private const int TileQuads = 8;
    private const int HalfTiles = 14; // 28x28 outer ring, 14x14 inner hole -> Level 0 = ±112 m, Level 7 = ±14,336 m
    private const int ShadowLevels = 3; // Levels 0..2 (±448 m) cover all 4 shadow cascades (max split 130 m)
    private const uint NoCascade = uint.MaxValue;

    // Phase 3A: 9x9 LRU cache of 32x32 m world-aligned terrain BLAS chunks (±144 m around camera).
    private const int RtGridRadius = 4;
    private const int RtGridSide = RtGridRadius * 2 + 1; // 9
    private const int RtSlotCount = RtGridSide * RtGridSide; // 81
    private const int RtChunkQuads = 32;
    private const int RtVertsPerSide = RtChunkQuads + 1; // 33
    private const int RtVerticesPerChunk = RtVertsPerSide * RtVertsPerSide; // 1,089
    private const int RtTrianglesPerChunk = RtChunkQuads * RtChunkQuads * 2; // 2,048
    private const int RtVertexStride = 24;
    private const int MaxTerrainBlasBuildsPerFrame = 2;
    private const int MaxTerrainSeasonReemitsPerFrame = 8;
    private const ulong EstimatedTerrainScratchBytes = 256UL * 1024UL;

    [StructLayout(LayoutKind.Sequential)]
    private struct TerrainRtEmitPush
    {
        public Vector2 ChunkOriginXZ;
        public int Seed;
        public uint Features;
        public float Season;
        public float ReliefDepth;
    }

    private sealed class RtTerrainSlot : IDisposable
    {
        public readonly GpuOnlyBuffer VertexBuffer = new(
            BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput,
            RtVerticesPerChunk * RtVertexStride);
        public readonly GpuAccelerationStructure Blas = new(topLevel: false);
        public Vector2i Coord;
        public long LastUsedStamp;
        public float BakedSeason = float.NaN;
        public bool Valid;
        public bool NeedsBlasRebuild;
        public bool NeedsVertexReemit;

        public void Dispose()
        {
            Blas.Dispose();
            VertexBuffer.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClipmapPush
    {
        public Vector2i StartTexel;
        public uint CountX;
        public uint CountY;
        public uint Level;
        public int Seed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VistaClipmapPush
    {
        public ClipmapPush Strip;
        public VistaFeatures Features;
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct TerrainTileGpu
    {
        public Vector4 OriginStepLevel;  // xy = tile origin XZ, z = meshStep, w = float(level)
        public Vector4 RingOriginExtent; // xy = ringOrigin_L, z = halfExtent_L, w = place of its baked vertices + 1, or 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TerrainDrawUniforms
    {
        public uint TileCount;
        public int Seed;
        public VistaFeatures Features;
        public float Season;
        public Vector4 GrassHandoff;
        public Vector4 LevelBounds;
        public Vector4 BrushParams;
        public Vector4 BrushParams2; // x = innerHardnessRadius, y = contourIntervalMeters (<=0 off), z = maxTerrainHeight, w = brushColorMode
        public Vector4 RampLine;     // xy = start XZ, zw = end XZ (active when BrushParams.w bit 2 set)
        public uint LevelFlags;
        public float SnowLine;
        private readonly Vector2 _padding; // the shader starts its relief struct at a multiple of 16 bytes
        public float ReliefDepth;
        public float ReliefViewHeight;
        private readonly Vector2 _end;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public uint FirstBatch;
        public uint Cascade;
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly bool _rtSupported;
    private readonly ShaderPool _shaders;
    private readonly ComputePipeline _clipmapPipeline;
    private readonly ComputePipeline _vistaClipmapPipeline;
    private readonly ComputePipeline _macroShadowPipeline;
    private const int MacroShadowRows = 512;
    private const int MacroShadowSteps = 1024;
    private const float MacroShadowStep = 7f;
    // A map is made over several frames, with the values it was started with, while the finished one is in use.
    private const int MacroShadowRowsPerFrame = 64;
    private const float MacroShadowJump = 50f;
    private GPUTexture _macroShadow = CreateMacroShadow();
    private GPUTexture _nextMacroShadow = CreateMacroShadow();
    private MacroShadowPush _macroPush, _nextMacroPush;
    private bool _macroShadowValid;
    private int _macroRow;

    private static GPUTexture CreateMacroShadow() => new()
    {
        Width = MacroShadowSteps, Height = MacroShadowRows,
        Format = TextureFormat.Rgba16Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1
    };

    [StructLayout(LayoutKind.Sequential)]
    private record struct MacroShadowPush
    {
        public Vector2 Origin, Right, Forward, CameraXZ;
        public float Step, Slope, Season, TreeHandoff;
        public int Seed;
        public uint Features;
        public uint LevelFlags;
        public float TreeLine;
        public Vector4 LevelBounds;
        public uint FirstRow;
    }

    // With SimpleShading the vertices of the camera's tiles are kept, since what they need of the maps costs more than drawing
    // them. Each tile has its place by where it is in the world. A few are made again each frame for the season and the distance.
    private const int BakedTilesPerLevel = HalfTiles * 2 * HalfTiles * 2;
    private const int TileVertices = (TileQuads + 1) * (TileQuads + 1);
    private const int BakedVertexBytes = 32;
    private const int RefreshedTilesPerFrame = 32;
    private readonly ComputePipeline _bakeVertices;
    private GpuOnlyBuffer _bakedVertices = new(BufferUsage.Storage, BakedVertexBytes);
    private TerrainTileGpu[] _bakedTiles = [];
    private readonly GpuBuffer<TerrainTileGpu> _tilesToBake = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private TerrainTileGpu[] _bakeStaging = new TerrainTileGpu[1024];
    private int _refreshFrame;

    private readonly Pipeline _depthPipeline;
    private readonly Pipeline _depthOnlyPipeline;
    private readonly Pipeline _shadowPipeline;
    private readonly LitPipeline _forwardPipeline;
    private readonly Pipeline _visPipeline;
    private readonly VisPipelines _visCompute;
    private readonly GroundMaps _ground;

    // Lazy-initialized RT terrain BLAS LRU state (zero allocation when RT unsupported or disabled).
    private bool _rtInitialized;
    private readonly ComputePipeline? _rtEmitPipeline;
    private GpuBuffer<ushort>? _rtIndexBuffer;
    private RtTerrainSlot[]? _rtSlots;
    private readonly Dictionary<Vector2i, int> _rtCoordToSlot = new(RtSlotCount);
    private readonly List<(Vector2i Coord, int DistSq)> _rtMissing = new(RtSlotCount);
    private readonly List<LevelDirtyRect> _dirtyRects = [];
    private long _lastArrivedGeneration = -1;
    private long _rtFrameStamp;
    private long _lastGlobalRev = -1;
    private long _lastMaterialRev = -1;

    private readonly Vector2i[] _clipOrigin = new Vector2i[NumLevels];
    private readonly bool[] _clipInitialized = new bool[NumLevels];
    private readonly Vector2i[] _vistaOrigin = new Vector2i[NumLevels];
    private readonly bool[] _vistaInitialized = new bool[NumLevels];
    private VistaFeatures _vistaClipmapFeatures;
    private readonly Vector2[] _ringOrigin = new Vector2[NumLevels];

    private readonly GpuBuffer<TerrainTileGpu> _cameraTileBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuBuffer<TerrainTileGpu> _shadowTileBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    private TerrainTileGpu[] _cameraStaging = new TerrainTileGpu[4096];
    private TerrainTileGpu[] _shadowStaging = new TerrainTileGpu[2048];
    private int _cameraTileCount;
    private readonly int[] _shadowCascadeStart = new int[ShadowCascades.CascadeCount];
    private readonly int[] _shadowCascadeCount = new int[ShadowCascades.CascadeCount];

    /// <summary>How the mesh groups of the landscape are drawn, for all of its parts.</summary>
    internal GroupShape.Set Groups { get; }

    internal GpuTerrain(World world, WindField wind, IGraphicsDevice device, ShaderPool shaders)
    {
        _shaders = shaders;
        _world = world;
        _wind = wind;
        _ground = new GroundMaps(shaders);
        Groups = new GroupShape.Set(device.Capabilities.SupportsMeshShaders, shaders);
        _rtSupported = device.Capabilities.SupportsRayQuery && device.Capabilities.SupportsAccelerationStructure;

        HeightAtlas = new GPUTexture
        {
            Width = TexSize,
            Height = TexSize,
            Dimension = TextureDimension.Texture2DArray,
            DepthOrLayers = NumLevels,
            Format = TextureFormat.R32Float,
            Usage = TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        SplatAtlas = new GPUTexture
        {
            Width = TexSize,
            Height = TexSize,
            Dimension = TextureDimension.Texture2DArray,
            DepthOrLayers = NumLevels,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        VistaAtlas = new GPUTexture
        {
            Width = VistaTexSize,
            Height = VistaTexSize,
            Dimension = TextureDimension.Texture2DArray,
            DepthOrLayers = NumLevels,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        MaterialAtlas = new GPUTexture
        {
            Width = VistaTexSize,
            Height = VistaTexSize,
            Dimension = TextureDimension.Texture2DArray,
            DepthOrLayers = NumLevels,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        _macroShadowPipeline = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/macro_shadow_height"));
        _vistaClipmapPipeline = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/vista_clipmap"));
        _clipmapPipeline = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/terrain_clipmap"));
        _bakeVertices = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/terrain_vertices"));
        if (_rtSupported) _rtEmitPipeline = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/terrain_rt_emit"));
        var depthShader = _shaders.GetOrLoad("Assets/Shaders/terrain_depth");
        var depthOnlyShader = _shaders.GetOrLoad("Assets/Shaders/terrain_depth_only");
        var forwardShader = _shaders.GetOrLoad("Assets/Shaders/terrain_forward");

        _visCompute = new VisPipelines(_shaders, "Assets/Shaders/terrain_vis");

        _depthPipeline = new Pipeline(new PipelineDescription(depthShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _depthOnlyPipeline = new Pipeline(new PipelineDescription(depthOnlyShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        var visShader = _shaders.GetOrLoad(Groups.HasMeshShaders ? "Assets/Shaders/terrain_vis_mesh" : "Assets/Shaders/terrain_vis_vertex");
        _visPipeline = new Pipeline(new PipelineDescription(visShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _shadowPipeline = new Pipeline(new PipelineDescription(depthOnlyShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true)
        });
        _forwardPipeline = new LitPipeline(new PipelineDescription(forwardShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.Back)
        });
    }

    /// <summary>8-layer 512×512 toroidal R32Float height atlas (texelSize = 0.5 * 2^L).</summary>
    public GPUTexture HeightAtlas { get; }

    /// <summary>8-layer 512×512 toroidal RGBA8Unorm grass splat &amp; surface tag atlas.</summary>
    public GPUTexture SplatAtlas { get; }

    public GPUTexture VistaAtlas { get; }

    /// <summary>8-layer 256×256 toroidal RGBA8Unorm packed painted-material atlas (1 m texels at level 0).</summary>
    public GPUTexture MaterialAtlas { get; }

    // The deepest relief that a ground material has, which is what the ground that casts shadows and is ray traced lies below
    // the level's; 0 without any. Then how high the camera is over the ground.
    private float _reliefDepth, _reliefViewHeight;
    private (Level? Level, long Revision, bool Shown) _reliefOf;

    /// <summary>GPU storage buffer for level chunk edits (binding 21) and material table (binding 22).</summary>
    public LevelGpu LevelGpu { get; } = new();

    /// <summary>Editor brush cursor ring: xy = world XZ, z = outer radius (&lt;= 0 hides ring), w = mode flags.</summary>
    public Vector4 BrushParams { get; set; }

    /// <summary>Secondary brush &amp; overlay parameters: x = inner hardness radius, y = contour interval (m, &lt;= 0 off), z = unused (filled with max terrain height), w = color mode (0=sculpt, 1=paint, 2=reset, 3=scatter).</summary>
    public Vector4 BrushParams2 { get; set; }

    /// <summary>Ramp preview corridor endpoints in world XZ: xy = start, zw = end.</summary>
    public Vector4 RampLine { get; set; }

    public SurfaceMaterialSettings GroundMaterial { get; set; } = new(
        scale: 4.6f, noiseOctaves: 4, warpStrength: 0.43f, displacementHeight: 0.045f, normalIntensity: 0.043f);

    internal void ResetForLevelSwitch()
    {
        Array.Clear(_clipInitialized);
        Array.Clear(_vistaInitialized);
        _dirtyRects.Clear();
        _lastGlobalRev = -1;
        _lastMaterialRev = -1;
        if (_rtSlots is not null)
        {
            foreach (var slot in _rtSlots)
            {
                slot.Valid = false;
                slot.NeedsBlasRebuild = false;
                slot.NeedsVertexReemit = false;
            }
        }
        _rtCoordToSlot.Clear();
    }

    /// <summary>Outer radius of the coarsest terrain clipmap ring in metres (14,336 m).</summary>
    public static float HorizonRadiusMeters => HalfTiles * TileQuads * (1 << (NumLevels - 1));

    /// <summary>Live terrain diagnostics for the debug overlay.</summary>
    public GpuTerrainStats LastStats { get; private set; }
    public bool ColdClipmapFill { get; private set; }
    public int RtResidentChunks => _rtCoordToSlot.Count;

    public ulong RtBlasBytes
    {
        get
        {
            if (_rtSlots is null) return 0UL;
            ulong total = 0UL;
            for (var i = 0; i < _rtSlots.Length; i++)
            {
                if (!_rtSlots[i].Valid) continue;
                var b = _rtSlots[i].Blas;
                total += b.CompactedSizeBytes > 0 ? b.CompactedSizeBytes : b.SizeBytes;
            }
            return total;
        }
    }

    public void PrepareRtGeometry(ICommandList commands, in Render3DContext context, ref RtBuildBudget budget)
    {
        if (!_rtSupported) return;
        EnsureRtInitialized();

        _rtFrameStamp++;
        var camXZ = context.Camera.Position.Xz;
        var center = new Vector2i(
            (int)MathF.Floor(camXZ.X / World.ChunkSize),
            (int)MathF.Floor(camXZ.Y / World.ChunkSize));

        _rtMissing.Clear();
        for (var dz = -RtGridRadius; dz <= RtGridRadius; dz++)
        for (var dx = -RtGridRadius; dx <= RtGridRadius; dx++)
        {
            var coord = new Vector2i(center.X + dx, center.Y + dz);
            if (_world.IsChunkOutsideVoid(coord))
            {
                if (_rtCoordToSlot.Remove(coord, out var outsideSlot))
                {
                    _rtSlots![outsideSlot].Valid = false;
                    _rtSlots[outsideSlot].NeedsBlasRebuild = false;
                    _rtSlots[outsideSlot].NeedsVertexReemit = false;
                }
                continue;
            }
            if (_rtCoordToSlot.TryGetValue(coord, out var slotIdx))
            {
                var existing = _rtSlots![slotIdx];
                existing.LastUsedStamp = _rtFrameStamp;
                if (existing.NeedsBlasRebuild)
                    _rtMissing.Add((coord, dx * dx + dz * dz));
            }
            else
            {
                _rtMissing.Add((coord, dx * dx + dz * dz));
            }
        }

        var season = _world.Season;
        if (_rtMissing.Count > 0)
        {
            _rtMissing.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));

            var built = 0;
            Span<int> builtSlots = stackalloc int[MaxTerrainBlasBuildsPerFrame];
            for (var i = 0; i < _rtMissing.Count && built < MaxTerrainBlasBuildsPerFrame; i++)
            {
                if (!budget.CanBuild(EstimatedTerrainScratchBytes)) break;

                var coord = _rtMissing[i].Coord;
                int slotIdx;
                if (!_rtCoordToSlot.TryGetValue(coord, out slotIdx))
                {
                    slotIdx = SelectLruSlot();
                    var prev = _rtSlots![slotIdx];
                    if (prev.Valid)
                        _rtCoordToSlot.Remove(prev.Coord);
                }

                var slot = _rtSlots![slotIdx];
                slot.Coord = coord;
                slot.LastUsedStamp = _rtFrameStamp;
                slot.BakedSeason = season;
                slot.Valid = true;
                slot.NeedsBlasRebuild = false;
                slot.NeedsVertexReemit = false;
                _rtCoordToSlot[coord] = slotIdx;

                if (built == 0)
                {
                    commands.SetComputePipeline(_rtEmitPipeline!);
                    LevelGpu.Bind(commands);
                }

                commands.SetStorageBuffer(0, slot.VertexBuffer, writable: true);
                commands.PushConstants(new TerrainRtEmitPush
                {
                    ChunkOriginXZ = new Vector2(coord.X * World.ChunkSize, coord.Y * World.ChunkSize),
                    Seed = _world.Seed,
                    Features = (uint)_world.FrameFeatures,
                    Season = season,
                    ReliefDepth = _reliefDepth
                });
                commands.Dispatch((RtVertsPerSide + 7) / 8, (RtVertsPerSide + 7) / 8);

                budget.RecordBuild(EstimatedTerrainScratchBytes);
                builtSlots[built++] = slotIdx;
            }

            for (var i = 0; i < built; i++)
            {
                var slot = _rtSlots![builtSlots[i]];
                var geom = new BlasTriangleGeometry(
                    VertexBuffer: slot.VertexBuffer,
                    VertexByteOffset: 0UL,
                    VertexStride: RtVertexStride,
                    MaxVertexIndex: RtVerticesPerChunk - 1,
                    IndexBuffer: _rtIndexBuffer,
                    IndexByteOffset: 0UL,
                    PrimitiveCount: RtTrianglesPerChunk,
                    Index16: true,
                    Opaque: true);

                commands.BuildBlas(
                    slot.Blas,
                    [geom],
                    AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowCompaction);
                commands.RequestBlasCompaction(slot.Blas);
            }
        }

        // Re-emit seasonal or material-edited PackedTintAo albedo/roughness into cached terrain vertex buffers without rebuilding BLASes.
        var reemitted = 0;
        var slots = _rtSlots!;
        for (var i = 0; i < slots.Length && reemitted < MaxTerrainSeasonReemitsPerFrame; i++)
        {
            var slot = slots[i];
            if (!slot.Valid || slot.NeedsBlasRebuild) continue;
            if (!slot.NeedsVertexReemit && Seasons.CircularDistance(slot.BakedSeason, season) < 0.05f) continue;

            if (reemitted == 0)
            {
                commands.SetComputePipeline(_rtEmitPipeline!);
                LevelGpu.Bind(commands);
            }

            commands.SetStorageBuffer(0, slot.VertexBuffer, writable: true);
            commands.PushConstants(new TerrainRtEmitPush
            {
                ChunkOriginXZ = new Vector2(slot.Coord.X * World.ChunkSize, slot.Coord.Y * World.ChunkSize),
                Seed = _world.Seed,
                Features = (uint)_world.FrameFeatures,
                Season = season,
                ReliefDepth = _reliefDepth
            });
            commands.Dispatch((RtVertsPerSide + 7) / 8, (RtVertsPerSide + 7) / 8);
            slot.BakedSeason = season;
            slot.NeedsVertexReemit = false;
            reemitted++;
        }
    }

    public void CollectRtInstances(in Render3DContext context, RtInstanceCollector collector)
    {
        if (!_rtSupported || !_rtInitialized || _rtSlots is null || _rtIndexBuffer is null) return;
        var idxAddr = _rtIndexBuffer.DeviceAddress;
        if (idxAddr == 0) return;

        var seedMaterial = unchecked((uint)_world.Seed);
        var kindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.Terrain, RtGeometryFlags.Index16);

        for (var i = 0; i < _rtSlots.Length; i++)
        {
            var slot = _rtSlots[i];
            if (!slot.Valid) continue;
            var blasAddr = slot.Blas.DeviceAddress;
            var posAddr = slot.VertexBuffer.DeviceAddress;
            if (blasAddr == 0 || posAddr == 0) continue;

            var inst = new TlasInstanceData
            {
                Row0 = new Vector4(1f, 0f, 0f, slot.Coord.X * World.ChunkSize),
                Row1 = new Vector4(0f, 1f, 0f, 0f),
                Row2 = new Vector4(0f, 0f, 1f, slot.Coord.Y * World.ChunkSize),
                CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, RtRayMask.Terrain),
                SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.None),
                BlasDeviceAddress = blasAddr
            };

            var record = new RtGeometryRecord
            {
                PositionAddr = posAddr,
                AttributeAddr = 0UL,
                IndexAddr = idxAddr,
                FirstVertex = 0u,
                FirstIndex = 0u,
                MaterialId = seedMaterial,
                KindAndFlags = kindAndFlags
            };

            collector.AddInstance(inst, in record);
        }
    }

    private void EnsureRtInitialized()
    {
        if (_rtInitialized) return;
        _rtInitialized = true;

        // Shared static uint16 index buffer: b-c diagonal split matching World.HeightAt & +Y geometric normals.
        var indices = new ushort[RtTrianglesPerChunk * 3];
        var k = 0;
        for (var z = 0; z < RtChunkQuads; z++)
        for (var x = 0; x < RtChunkQuads; x++)
        {
            var a = (ushort)(z * RtVertsPerSide + x);
            var b = (ushort)(a + 1);
            var c = (ushort)(a + RtVertsPerSide);
            var d = (ushort)(c + 1);
            indices[k++] = c; indices[k++] = d; indices[k++] = b;
            indices[k++] = c; indices[k++] = b; indices[k++] = a;
        }

        _rtIndexBuffer = new GpuBuffer<ushort>(
            BufferUsage.Index | BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput)
        {
            Placement = MemoryPlacement.Device
        };
        _rtIndexBuffer.SetData(indices);

        _rtSlots = new RtTerrainSlot[RtSlotCount];
        for (var i = 0; i < RtSlotCount; i++)
            _rtSlots[i] = new RtTerrainSlot();
    }

    private int SelectLruSlot()
    {
        var slots = _rtSlots!;
        var bestIdx = 0;
        var bestStamp = long.MaxValue;
        for (var i = 0; i < slots.Length; i++)
        {
            if (!slots[i].Valid) return i;
            if (slots[i].LastUsedStamp < bestStamp)
            {
                bestStamp = slots[i].LastUsedStamp;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    public SunShadowHeightMap? GetSunShadowHeight(Vector2 cameraXZ, Vector3 toSun)
    {
        var horizontal = toSun.Xz.Length;
        if (toSun.Y <= 0f || toSun.Y > 0.70f || horizontal < 1e-3f)
        {
            _macroShadowValid = false;
            return null;
        }

        var forward = -toSun.Xz / horizontal;
        var right = new Vector2(-forward.Y, forward.X);
        var rightOrigin = MathF.Floor(Vector2.Dot(cameraXZ, right) / MacroShadowStep) - MacroShadowRows / 2;
        var forwardOrigin = MathF.Floor(Vector2.Dot(cameraXZ, forward) / MacroShadowStep) - MacroShadowSteps * 0.78125f;
        var origin = MacroShadowStep * (right * rightOrigin + forward * forwardOrigin);
        var push = new MacroShadowPush
        {
            Origin = origin, Right = right, Forward = forward, CameraXZ = cameraXZ,
            Step = MacroShadowStep, Slope = toSun.Y / horizontal,
            Season = _world.Season, TreeHandoff = GpuTrees.FullDetailRadius,
            Seed = _world.Seed, Features = (uint)_world.FrameFeatures,
            LevelFlags = _world.LevelFlags, TreeLine = _world.TreeLine, LevelBounds = _world.LevelWorldBounds
        };

        if (_macroRow >= MacroShadowRows)
        {
            (_macroShadow, _nextMacroShadow) = (_nextMacroShadow, _macroShadow);
            _macroPush = _nextMacroPush;
            _macroRow = 0;
        }

        var target = _nextMacroShadow;
        var rows = MacroShadowRowsPerFrame;
        // A new level, a jump of the camera or the sun, or the first map can't wait.
        if (!_macroShadowValid || !IsNear(_macroPush, push) || (_macroRow > 0 && !IsNear(_nextMacroPush, push)))
        {
            _macroShadowValid = true;
            _macroPush = push;
            _macroRow = 0;
            target = _macroShadow;
            rows = MacroShadowRows;
        }
        else if (_macroRow == 0 && push == _macroPush)
        {
            rows = 0; // the finished map is what this one would be
        }
        else
        {
            if (_macroRow == 0) _nextMacroPush = push;
            push = _nextMacroPush with { FirstRow = (uint)_macroRow };
            _macroRow += rows;
        }

        return new SunShadowHeightMap(_macroShadow, _macroPush.Origin,
            _macroPush.Forward / (MacroShadowSteps * MacroShadowStep), _macroPush.Right / (MacroShadowRows * MacroShadowStep),
            rows > 0 ? target : null, rows > 0 ? cmd => DispatchSunShadowHeight(cmd, target, push, rows) : null);
    }

    private static bool IsNear(in MacroShadowPush a, in MacroShadowPush b) =>
        (a.CameraXZ - b.CameraXZ).Length < MacroShadowJump && MathF.Abs(a.Slope - b.Slope) < 0.01f
        && Vector2.Dot(a.Forward, b.Forward) > 0.9999f
        && a with { Origin = default, Right = default, Forward = default, CameraXZ = default, Slope = 0f, FirstRow = 0 }
        == b with { Origin = default, Right = default, Forward = default, CameraXZ = default, Slope = 0f, FirstRow = 0 };

    private void DispatchSunShadowHeight(ICommandList cmd, GPUTexture target, in MacroShadowPush push, int rows)
    {
        cmd.SetComputePipeline(_macroShadowPipeline);
        cmd.SetStorageTexture(1, target);
        cmd.SetTexture(16, HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(17, SplatAtlas, Sampler.LinearMipmapRepeat);
        // Bind a resident array even if the vista atlas is disabled by the scene.
        cmd.SetTexture(19, (push.Features & (uint)VistaFeatures.ForestEdges) != 0 ? VistaAtlas : SplatAtlas,
            Sampler.LinearMipmapRepeat);
        cmd.PushConstants(push);
        cmd.Dispatch(rows, 1, 1);
    }

    public void WarmPipelines(in PipelineWarmer3D warmer)
    {
        warmer.Compute(_macroShadowPipeline);
        warmer.Compute(_vistaClipmapPipeline);
        warmer.Compute(_clipmapPipeline);
        warmer.Compute(_bakeVertices);
        if (_rtEmitPipeline is not null) warmer.Compute(_rtEmitPipeline);
        if (!warmer.VisBuffer || !VisBuffer)
        {
            warmer.Forward(_forwardPipeline);
            return;
        }
        _visCompute.Warm(warmer);
    }

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var camXZ = ctx.Camera.Position.Xz;

        // 0. Upload any dirty level chunks / material table to GPU before clipmaps sample them.
        var lvl = _world.Level;
        LevelGpu.Sync(cmd, lvl, _world.Seed, _world.ViewIndex);
        _ground.Bake(cmd);

        _dirtyRects.Clear();
        if (lvl is not null)
        {
            var globalRev = lvl.GlobalRevision;
            var matRev = lvl.MaterialRevision;
            if (_lastGlobalRev >= 0 && globalRev != _lastGlobalRev)
            {
                Array.Clear(_clipInitialized);
                Array.Clear(_vistaInitialized);
                MarkAllRtSlotsForReemit();
            }
            else if (_lastMaterialRev >= 0 && matRev != _lastMaterialRev)
            {
                MarkAllRtSlotsForReemit();
            }
            _lastGlobalRev = globalRev;
            _lastMaterialRev = matRev;

            if (_reliefOf != (lvl, matRev, _world.SurfaceRelief))
            {
                _reliefOf = (lvl, matRev, _world.SurfaceRelief);
                var relief = 0f;
                if (_world.SurfaceRelief)
                    foreach (var material in lvl.Materials.All)
                        if (material.Variant == SurfaceMaterialVariant.Textured && material.HeightTexture.Length > 0)
                            relief = MathF.Max(relief, material.Settings.DisplacementHeight);
                if (relief != _reliefDepth && _rtSlots is not null)
                    foreach (var slot in _rtSlots) slot.NeedsBlasRebuild = true;
                _reliefDepth = relief;
            }
            lvl.DrainDirtyRects(_dirtyRects, _world.ViewIndex);
            if (_lastArrivedGeneration != _world.LevelGeneration) _arrived.Clear();
            _lastArrivedGeneration = _world.LevelGeneration;
            QueueArrived(camXZ);
        }

        // 1. Update toroidal clipmap textures incrementally on the GPU (0 dispatches when standing still!).
        ColdClipmapFill = false;
        var dispatches = UpdateClipmap(cmd, camXZ, _clipOrigin, _clipInitialized, TexSize, 0.5f, VistaFeatures.None);
        var placement = _world.FrameFeatures & VistaFeatures.Placement;
        if (placement != _vistaClipmapFeatures)
        {
            Array.Clear(_vistaInitialized);
            _vistaClipmapFeatures = placement;
        }
        var needVistaPass = placement != VistaFeatures.None || (lvl is { HasGroundEdits: true });
        if (needVistaPass)
            dispatches += UpdateClipmap(cmd, camXZ, _vistaOrigin, _vistaInitialized, VistaTexSize, 1f, placement, isVistaPass: true);

        // 1a. The ground that came with the camera. Rings that start further away than it reaches never show it.
        if (_arrivedNow.Count > 0)
        {
            var levels = lvl!.IsCutEverywhere ? NumLevels : 5;
            if (!ColdClipmapFill)
            {
                dispatches += RefillArrived(cmd, levels, _clipOrigin, TexSize, 0.5f, VistaFeatures.None, isVistaPass: false);
                if (needVistaPass) dispatches += RefillArrived(cmd, levels, _vistaOrigin, VistaTexSize, 1f, placement, isVistaPass: true);
            }
            foreach (var (min, max) in _arrivedNow) InvalidateRtSlots(min, max, heightChanged: true);
        }

        // 1b. Refill any edited world rectangles (padded by 5 m for 4 m curvature stencil, clamped to resident windows).
        if (_dirtyRects.Count > 0)
        {
            if (!ColdClipmapFill)
            {
                dispatches += RefillDirtyRects(cmd, _clipOrigin, TexSize, 0.5f, VistaFeatures.None, isVistaPass: false);
                if (needVistaPass)
                    dispatches += RefillDirtyRects(cmd, _vistaOrigin, VistaTexSize, 1f, placement, isVistaPass: true);
            }
            InvalidateRtSlotsForDirtyRects();
        }

        // 2. Snap each ring origin to 2 * tileSize_L (= tileSize_{L+1}) for watertight nested alignment.
        for (var level = 0; level < NumLevels; level++)
        {
            var meshStep = (float)(1 << level);
            var snap = 2f * TileQuads * meshStep;
            _ringOrigin[level] = new Vector2(
                MathF.Floor(camXZ.X / snap) * snap,
                MathF.Floor(camXZ.Y / snap) * snap);
        }

        // 3. Frustum-cull camera terrain tiles across all 8 rings (0 .. 14.3 km).
        Span<Vector4> planes = stackalloc Vector4[6];
        ExtractFrustumPlanes(ctx.ViewProjection, planes);
        _cameraTileCount = 0;
        // Over water and in mid-air the ground is further away than its height says, which only draws more than needed.
        _reliefViewHeight = MathF.Abs(ctx.Camera.Position.Y - _world.EvalHeight(camXZ.X, camXZ.Y));
        CollectRingTiles(0, NumLevels, planes, ref _cameraStaging, ref _cameraTileCount, camXZ);
        if (ctx.SimpleShading) BakeCameraTiles(cmd, ctx, all: dispatches > 0 && (ColdClipmapFill || _dirtyRects.Count > 0 || _arrivedNow.Count > 0));
        if (_cameraTileCount > 0)
            _cameraTileBuffer.SetData(_cameraStaging.AsSpan(0, _cameraTileCount));

        // 4. Frustum-cull shadow tiles for Levels 0..2 (±448 m) across the 4 cascades.
        var totalShadow = 0;
        var cascades = ctx.CascadeViewProjections.Span;
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            ExtractFrustumPlanes(cascades[c], planes);
            _shadowCascadeStart[c] = totalShadow;
            var maxLevel = c <= 1 ? 2 : ShadowLevels;
            CollectRingTiles(0, maxLevel, planes, ref _shadowStaging, ref totalShadow);
            _shadowCascadeCount[c] = totalShadow - _shadowCascadeStart[c];
        }
        if (totalShadow > 0)
            _shadowTileBuffer.SetData(_shadowStaging.AsSpan(0, totalShadow));

        LastStats = new GpuTerrainStats(_cameraTileCount, totalShadow, dispatches, HorizonRadiusMeters);
    }

    private void BakeCameraTiles(ICommandList cmd, in Render3DContext ctx, bool all)
    {
        if (_bakedTiles.Length == 0)
        {
            _bakedTiles = new TerrainTileGpu[NumLevels * BakedTilesPerLevel];
            _bakedVertices.Dispose();
            _bakedVertices = new GpuOnlyBuffer(BufferUsage.Storage, _bakedTiles.Length * TileVertices * BakedVertexBytes);
        }
        // ponytail: any edit in view makes all of it again; pick the tiles by the edit's rectangle if editing with simple shading gets slow.
        if (all) Array.Clear(_bakedTiles);
        var parts = Math.Max(_cameraTileCount / RefreshedTilesPerFrame, 1);
        var refreshed = _refreshFrame++ % parts;

        var count = 0;
        foreach (ref var tile in _cameraStaging.AsSpan(0, _cameraTileCount))
        {
            var (x, z, step, level) = tile.OriginStepLevel;
            if (step < 1f) continue;
            const int side = HalfTiles * 2;
            var tileX = (int)MathF.Round(x / (step * TileQuads));
            var tileZ = (int)MathF.Round(z / (step * TileQuads));
            var place = (int)level * BakedTilesPerLevel + (tileZ % side + side) % side * side + (tileX % side + side) % side;
            tile.RingOriginExtent.W = place + 1;
            if (_bakedTiles[place] == tile && place % parts != refreshed) continue;
            _bakedTiles[place] = tile;
            if (count == _bakeStaging.Length) Array.Resize(ref _bakeStaging, count * 2);
            _bakeStaging[count++] = tile;
        }
        if (count == 0) return;

        _tilesToBake.SetData(_bakeStaging.AsSpan(0, count));
        cmd.SetComputePipeline(_bakeVertices);
        cmd.SetStorageBuffer(10, _tilesToBake, writable: false);
        BindGround(cmd, ctx, count);
        cmd.SetTexture(17, SplatAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(19, VistaAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetStorageBuffer(30, _bakedVertices, writable: true);
        cmd.Dispatch(count);
    }

    public void DrawDepth(ICommandList cmd, in Render3DContext ctx)
    {
        if (_cameraTileCount <= 0) return;
        var pipe = ctx.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline;
        DrawTiles(cmd, ctx, pipe, _cameraTileBuffer, 0, _cameraTileCount, NoCascade, bindSplat: false);
    }

    public void DrawShadow(ICommandList cmd, in Render3DContext ctx, int cascade)
    {
        var count = _shadowCascadeCount[cascade];
        if (count <= 0) return;
        DrawTiles(cmd, ctx, _shadowPipeline, _shadowTileBuffer, _shadowCascadeStart[cascade], count, (uint)cascade, bindSplat: false);
    }

    public void DrawForward(ICommandList cmd, in Render3DContext ctx)
    {
        if (_cameraTileCount <= 0) return;
        DrawTiles(cmd, ctx, _forwardPipeline.For(ctx), _cameraTileBuffer, 0, _cameraTileCount, NoCascade, bindSplat: true);
    }

    /// <summary>Whether the visibility buffer takes the terrain, for tests and timings.</summary>
    internal bool VisBuffer { get; set; } = true;

    bool ICustomGeometry3D.SupportsVisBuffer => VisBuffer;

    public void DrawVisBuffer(ICommandList cmd, in Render3DContext ctx)
    {
        if (_cameraTileCount <= 0) return;
        DrawTiles(cmd, ctx, _visPipeline, _cameraTileBuffer, 0, _cameraTileCount, NoCascade, bindSplat: false);
    }

    public void EmitVisNormals(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels) => DispatchVis(cmd, ctx, pixels, emit: true);

    public void ShadeVisBuffer(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels) => DispatchVis(cmd, ctx, pixels, emit: false);

    private void DispatchVis(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels, bool emit)
    {
        if (_cameraTileCount <= 0) return;
        var multisampled = pixels.EdgeWorklist is not null;
        for (var edges = 0; edges < (multisampled ? 2 : 1); edges++)
        {
            cmd.SetComputePipeline(_visCompute.Get(emit, multisampled, edges == 1, ctx.Scene.Probes.Count > 0, pixels.ReusePrepassNR));
            cmd.SetStorageBuffer(10, _cameraTileBuffer, writable: false);
            BindGround(cmd, ctx, _cameraTileCount);
            if (!emit) BindSurface(cmd);
            cmd.SetStorageTexture(15, (emit ? pixels.NormalRoughness : pixels.Color)!);
            cmd.SetStorageTexture(20, pixels.Velocity);
            cmd.SetTexture(28, pixels.Ids, Sampler.NearestClamp);
            cmd.SetStorageBuffer(29, edges == 1 ? pixels.EdgeWorklist! : pixels.Worklist, writable: false);
            cmd.SetStorageBuffer(30, pixels.Dispatches, writable: false);
            if (multisampled && emit) cmd.SetStorageTexture(31, pixels.DominantDepth!);
            else if (multisampled) cmd.SetStorageBuffer(31, pixels.EdgePool!, writable: true);
            cmd.PushConstants(ctx.ViewProjection);
            pixels.Dispatch(cmd, VisKind.Terrain, edges == 1);
        }
    }

    private void DrawTiles(
        ICommandList cmd,
        in Render3DContext ctx,
        Pipeline pipeline,
        GpuBuffer<TerrainTileGpu> buffer,
        int firstTile,
        int tileCount,
        uint cascade,
        bool bindSplat)
    {
        var push = new DrawPush { FirstBatch = (uint)firstTile, Cascade = cascade };

        cmd.SetPipeline(pipeline);
        cmd.SetStorageBuffer(10, buffer, writable: false);
        BindGround(cmd, ctx, tileCount);
        cmd.SetStorageBuffer(30, _bakedVertices, writable: false);
        if (bindSplat) BindSurface(cmd);
        cmd.PushConstants(in push);
        Groups.GroundTile.Draw(cmd, tileCount);
    }

    // What the shading of the ground needs besides BindGround's.
    private void BindSurface(ICommandList cmd)
    {
        var wind = _wind.CurrentParams;
        cmd.PushUniforms(12, in wind);
        cmd.SetTexture(13, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(14, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(17, SplatAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(19, VistaAtlas, Sampler.LinearMipmapRepeat);
        LevelGpu.Bind(cmd);
        var material = GroundMaterial;
        cmd.PushUniforms(18, in material);
        _ground.Bind(cmd);
    }

    private void BindGround(ICommandList cmd, in Render3DContext ctx, int tileCount)
    {
        var maxTerrainH = MathF.Max(332f, _world.TerrainHeightRange.Max + 22f);
        var uniforms = new TerrainDrawUniforms
        {
            TileCount = (uint)tileCount,
            Seed = _world.Seed,
            Features = _world.FrameFeatures,
            Season = _world.Season,
            GrassHandoff = GpuGrass.HandoffParameters(ctx, _world.GpuGrass is not null),
            LevelBounds = _world.LevelWorldBounds,
            BrushParams = BrushParams,
            BrushParams2 = new Vector4(BrushParams2.X, BrushParams2.Y, maxTerrainH, BrushParams2.W),
            RampLine = RampLine,
            LevelFlags = _world.LevelFlags,
            SnowLine = _world.SnowLine,
            ReliefDepth = _reliefDepth,
            ReliefViewHeight = _reliefViewHeight
        };
        cmd.PushUniforms(11, in uniforms);
        cmd.SetTexture(16, HeightAtlas, Sampler.LinearMipmapRepeat);
        LevelGpu.BindMaterials(cmd);
        cmd.SetTexture(23, MaterialAtlas, Sampler.NearestClamp);
    }

    private int UpdateClipmap(ICommandList cmd, Vector2 camXZ, Vector2i[] origins, bool[] initialized,
        int size, float baseTexelSize, VistaFeatures features, bool isVistaPass = false)
    {
        var dispatches = 0;
        var vista = isVistaPass || features != VistaFeatures.None;

        void Dispatch(int x, int z, int width, int height, int level)
        {
            if (dispatches++ == 0)
            {
                cmd.SetComputePipeline(vista ? _vistaClipmapPipeline : _clipmapPipeline);
                LevelGpu.Bind(cmd);
            }
            var strip = new ClipmapPush
            {
                StartTexel = new Vector2i(x, z),
                CountX = (uint)width,
                CountY = (uint)height,
                Level = (uint)level,
                Seed = _world.Seed
            };
            // Re-bind storage textures so consecutive strips emit a Compute->Compute barrier.
            if (vista)
            {
                cmd.SetStorageTexture(1, VistaAtlas);
                cmd.SetStorageTexture(2, MaterialAtlas);
                cmd.PushConstants(new VistaClipmapPush { Strip = strip, Features = features });
            }
            else
            {
                cmd.SetStorageTexture(1, HeightAtlas);
                cmd.SetStorageTexture(2, SplatAtlas);
                cmd.PushConstants(strip);
            }
            cmd.Dispatch((width + 7) / 8, (height + 7) / 8);
        }

        for (var level = 0; level < NumLevels; level++)
        {
            var texelSize = baseTexelSize * (1 << level);
            var target = new Vector2i(
                (int)MathF.Floor(camXZ.X / texelSize) - size / 2,
                (int)MathF.Floor(camXZ.Y / texelSize) - size / 2);
            var prev = origins[level];
            var dx = target.X - prev.X;
            var dz = target.Y - prev.Y;
            if (!initialized[level] || Math.Abs(dx) >= size || Math.Abs(dz) >= size)
            {
                ColdClipmapFill = true;
                Dispatch(target.X, target.Y, size, size, level);
                initialized[level] = true;
            }
            else
            {
                if (dx != 0)
                    Dispatch(dx > 0 ? prev.X + size : target.X, target.Y, Math.Abs(dx), size, level);
                if (dz != 0)
                    Dispatch(target.X, dz > 0 ? prev.Y + size : target.Y, size, Math.Abs(dz), level);
            }
            origins[level] = target;
        }

        return dispatches;
    }

    private int RefillDirtyRects(ICommandList cmd, Vector2i[] origins, int size, float baseTexelSize, VistaFeatures features, bool isVistaPass = false)
    {
        // Merge all dirty rects from this frame into one bounding box to minimize redundant overlapping dispatches.
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var rect in _dirtyRects)
        {
            min = Vector2.ComponentMin(min, rect.MinXZ);
            max = Vector2.ComponentMax(max, rect.MaxXZ);
        }
        return Refill(cmd, min, max, NumLevels, origins, size, baseTexelSize, features, isVistaPass, isFirst: true);
    }

    // Ground that got composed for the camera, in squares this wide, and how many of them are filled in per frame.
    private const float ArrivedCell = 256f;
    private const int ArrivedPerFrame = 4;
    private readonly Dictionary<Vector2i, (Vector2 Min, Vector2 Max)> _arrived = [];
    private readonly List<(Vector2 Min, Vector2 Max)> _arrivedNow = [];

    // Takes the ground that came with the camera out of the dirty rects and picks the nearest of it for this frame.
    private void QueueArrived(Vector2 camera)
    {
        foreach (var rect in _dirtyRects)
        {
            if (!rect.Arrived) continue;
            var middle = (rect.MinXZ + rect.MaxXZ) * 0.5f / ArrivedCell;
            var cell = new Vector2i((int)MathF.Floor(middle.X), (int)MathF.Floor(middle.Y));
            _arrived[cell] = _arrived.TryGetValue(cell, out var bounds)
                ? (Vector2.ComponentMin(bounds.Min, rect.MinXZ), Vector2.ComponentMax(bounds.Max, rect.MaxXZ))
                : (rect.MinXZ, rect.MaxXZ);
        }
        _dirtyRects.RemoveAll(static rect => rect.Arrived);
        _arrivedNow.Clear();
        while (_arrivedNow.Count < ArrivedPerFrame && _arrived.Count > 0)
        {
            var (nearest, distance) = (default(Vector2i), float.MaxValue);
            foreach (var cell in _arrived.Keys)
                if (((cell.ToVector2() + new Vector2(0.5f)) * ArrivedCell - camera).LengthSquared is var d && d < distance)
                    (nearest, distance) = (cell, d);
            _arrivedNow.Add(_arrived[nearest]);
            _arrived.Remove(nearest);
        }
    }

    private int RefillArrived(ICommandList cmd, int levels, Vector2i[] origins, int size, float baseTexelSize, VistaFeatures features, bool isVistaPass)
    {
        var dispatches = 0;
        foreach (var (min, max) in _arrivedNow)
            dispatches += Refill(cmd, min, max, levels, origins, size, baseTexelSize, features, isVistaPass, dispatches == 0);
        return dispatches;
    }

    private int Refill(ICommandList cmd, Vector2 minW, Vector2 maxW, int levels, Vector2i[] origins, int size, float baseTexelSize,
        VistaFeatures features, bool isVistaPass, bool isFirst)
    {
        const float padMeters = 5f;
        var vista = isVistaPass || features != VistaFeatures.None;
        var dispatches = 0;
        minW -= new Vector2(padMeters, padMeters);
        maxW += new Vector2(padMeters, padMeters);

        for (var level = 0; level < levels; level++)
        {
            var texelSize = baseTexelSize * (1 << level);
            var resMinX = origins[level].X;
            var resMinZ = origins[level].Y;
            var resMaxX = resMinX + size;
            var resMaxZ = resMinZ + size;

            var tx0 = Math.Max(resMinX, (int)MathF.Floor(minW.X / texelSize) - 1);
            var tz0 = Math.Max(resMinZ, (int)MathF.Floor(minW.Y / texelSize) - 1);
            var tx1 = Math.Min(resMaxX, (int)MathF.Ceiling(maxW.X / texelSize) + 1);
            var tz1 = Math.Min(resMaxZ, (int)MathF.Ceiling(maxW.Y / texelSize) + 1);
            if (tx1 <= tx0 || tz1 <= tz0) continue;

            if (dispatches++ == 0 && isFirst)
            {
                cmd.SetComputePipeline(vista ? _vistaClipmapPipeline : _clipmapPipeline);
                LevelGpu.Bind(cmd);
            }

            var w = tx1 - tx0;
            var h = tz1 - tz0;
            var strip = new ClipmapPush
            {
                StartTexel = new Vector2i(tx0, tz0),
                CountX = (uint)w,
                CountY = (uint)h,
                Level = (uint)level,
                Seed = _world.Seed
            };
            if (vista)
            {
                cmd.SetStorageTexture(1, VistaAtlas);
                cmd.SetStorageTexture(2, MaterialAtlas);
                cmd.PushConstants(new VistaClipmapPush { Strip = strip, Features = features });
            }
            else
            {
                cmd.SetStorageTexture(1, HeightAtlas);
                cmd.SetStorageTexture(2, SplatAtlas);
                cmd.PushConstants(strip);
            }
            cmd.Dispatch((w + 7) / 8, (h + 7) / 8);
        }

        return dispatches;
    }

    private void MarkAllRtSlotsForReemit()
    {
        if (_rtSlots is null) return;
        for (var i = 0; i < _rtSlots.Length; i++)
        {
            if (_rtSlots[i].Valid)
                _rtSlots[i].NeedsVertexReemit = true;
        }
    }

    private void InvalidateRtSlotsForDirtyRects()
    {
        foreach (var rect in _dirtyRects)
            if (rect.HeightChanged || rect.SurfaceChanged) InvalidateRtSlots(rect.MinXZ, rect.MaxXZ, rect.HeightChanged);
    }

    private void InvalidateRtSlots(Vector2 min, Vector2 max, bool heightChanged)
    {
        if (_rtSlots is null || _rtCoordToSlot.Count == 0) return;
        const float pad = 5f;
        var minCx = (int)MathF.Floor((min.X - pad) / World.ChunkSize);
        var maxCx = (int)MathF.Floor((max.X + pad) / World.ChunkSize);
        var minCz = (int)MathF.Floor((min.Y - pad) / World.ChunkSize);
        var maxCz = (int)MathF.Floor((max.Y + pad) / World.ChunkSize);
        for (var cz = minCz; cz <= maxCz; cz++)
        for (var cx = minCx; cx <= maxCx; cx++)
        {
            if (!_rtCoordToSlot.TryGetValue(new Vector2i(cx, cz), out var slotIdx)) continue;
            var slot = _rtSlots[slotIdx];
            if (heightChanged) slot.NeedsBlasRebuild = true;
            else slot.NeedsVertexReemit = true;
        }
    }

    private void CollectRingTiles(
        int minLevel,
        int maxLevelExclusive,
        ReadOnlySpan<Vector4> planes,
        ref TerrainTileGpu[] staging,
        ref int count,
        Vector2? reliefAround = null)
    {
        // Conservative world elevation bounds from Level.HeightRange (default -85 m .. +320 m) keep tile frustum culling O(1)
        // with zero per-tile CPU noise evaluations and zero false-negative mountain clipping!
        var heightRange = _world.TerrainHeightRange;
        var minY = heightRange.Min - 5f;
        var maxY = heightRange.Max + 10f;
        var midY = (minY + maxY) * 0.5f;
        var halfY = (maxY - minY) * 0.5f;

        var voidLevel = _world.Level is { IsVoidOutside: true, Bounds: { } vb };
        var voidMin = voidLevel ? _world.Level!.Bounds!.Value.MinWorld : default;
        var voidMax = voidLevel ? _world.Level!.Bounds!.Value.MaxWorld : default;

        for (var level = minLevel; level < maxLevelExclusive; level++)
        {
            var meshStep = (float)(1 << level);
            var tileSize = TileQuads * meshStep;
            var halfExtent = HalfTiles * tileSize;
            var ringOrigin = _ringOrigin[level];

            // Inner hole covered by Level L-1: exact HalfTiles x HalfTiles block shifted by 0 or +1 tile!
            var hasHole = level > minLevel;
            int holeMinX = 0, holeMaxX = 0, holeMinZ = 0, holeMaxZ = 0;
            if (hasHole)
            {
                var offX = (int)MathF.Round((_ringOrigin[level - 1].X - ringOrigin.X) / tileSize);
                var offZ = (int)MathF.Round((_ringOrigin[level - 1].Y - ringOrigin.Y) / tileSize);
                holeMinX = offX - HalfTiles / 2;
                holeMaxX = holeMinX + HalfTiles;
                holeMinZ = offZ - HalfTiles / 2;
                holeMaxZ = holeMinZ + HalfTiles;
            }

            var halfXZ = tileSize * 0.5f;
            var ext = new Vector3(halfXZ, halfY, halfXZ);

            for (var tz = -HalfTiles; tz < HalfTiles; tz++)
            for (var tx = -HalfTiles; tx < HalfTiles; tx++)
            {
                if (hasHole && tx >= holeMinX && tx < holeMaxX && tz >= holeMinZ && tz < holeMaxZ)
                    continue;

                var ox = ringOrigin.X + tx * tileSize;
                var oz = ringOrigin.Y + tz * tileSize;
                if (voidLevel && (ox + tileSize < voidMin.X || ox > voidMax.X || oz + tileSize < voidMin.Y || oz > voidMax.Y))
                    continue;
                var center = new Vector3(ox + halfXZ, midY, oz + halfXZ);
                if (!AabbInFrustum(center, ext, planes)) continue;

                var ring = new Vector4(ringOrigin.X, ringOrigin.Y, halfExtent, 0f);
                if (level == 0 && _reliefDepth > 0f && reliefAround is { } camera)
                    AddReliefTiles(new Vector2(ox, oz), 0, ring, camera, midY, halfY, planes, ref staging, ref count);
                else
                    AddTile(new Vector4(ox, oz, meshStep, level), ring, ref staging, ref count);
            }
        }
    }

    // How near the ground is drawn in quads of half a metre, a quarter and so on, in metres. As in terrain_paint.slang, which
    // relies on a tile being drawn with those of half its size wherever a part of it is nearer than this.
    private static readonly float[] ReliefReach = [40f, 20f, 11f, 6f, 3.2f];

    private void AddReliefTiles(Vector2 corner, int finer, Vector4 ring, Vector2 camera, float midY, float halfY, ReadOnlySpan<Vector4> planes,
        ref TerrainTileGpu[] staging, ref int count)
    {
        var step = 1f / (1 << finer);
        var size = TileQuads * step;
        var away = Vector2.Clamp(camera, corner, corner + new Vector2(size)) - camera;
        if (finer == ReliefReach.Length || away.LengthSquared + _reliefViewHeight * _reliefViewHeight >= ReliefReach[finer] * ReliefReach[finer])
        {
            AddTile(new Vector4(corner.X, corner.Y, step, 0f), ring, ref staging, ref count);
            return;
        }
        var half = size * 0.5f;
        for (var i = 0; i < 4; i++)
        {
            var part = corner + new Vector2(i & 1, i >> 1) * half;
            if (AabbInFrustum(new Vector3(part.X + half * 0.5f, midY, part.Y + half * 0.5f), new Vector3(half * 0.5f, halfY, half * 0.5f), planes))
                AddReliefTiles(part, finer + 1, ring, camera, midY, halfY, planes, ref staging, ref count);
        }
    }

    private static void AddTile(Vector4 originStepLevel, Vector4 ring, ref TerrainTileGpu[] staging, ref int count)
    {
        if (count >= staging.Length) Array.Resize(ref staging, staging.Length * 2);
        staging[count++] = new TerrainTileGpu { OriginStepLevel = originStepLevel, RingOriginExtent = ring };
    }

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

    private static Vector4 NormalizePlane(Vector4 p)
    {
        var len = p.Xyz.Length;
        return len > 1e-6f ? p / len : p;
    }

    private static bool AabbInFrustum(Vector3 center, Vector3 ext, ReadOnlySpan<Vector4> planes)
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
        Groups.Dispose();
        HeightAtlas.Dispose();
        SplatAtlas.Dispose();
        VistaAtlas.Dispose();
        MaterialAtlas.Dispose();
        LevelGpu.Dispose();
        _ground.Dispose();
        _macroShadow.Dispose();
        _nextMacroShadow.Dispose();
        _cameraTileBuffer.Dispose();
        _tilesToBake.Dispose();
        _bakedVertices.Dispose();
        _shadowTileBuffer.Dispose();
        _rtIndexBuffer?.Dispose();
        if (_rtSlots is not null)
        {
            foreach (var slot in _rtSlots)
                slot.Dispose();
        }
        _rtCoordToSlot.Clear();
    }
}
