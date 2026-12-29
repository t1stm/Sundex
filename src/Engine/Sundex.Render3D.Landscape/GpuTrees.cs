using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>Live per-frame GPU tree generation counters read back from the device.</summary>
public readonly record struct GpuTreeStats(
    uint VisibleTrees,
    uint Level1Stems,
    uint Level2Stems,
    uint StemSegments,
    uint Leaves,
    uint OverflowFlags,
    int StreamedTrees,
    uint FarCascadeCasters);

/// <summary>
///     What occlusion culling did to the trees in the camera passes, a few frames back: per kind and pass, the records
///     tested against a Hi-Z pyramid and those drawn. The early depth prepass tests against last frame's depth and
///     leaves the rest to the late one, which tests against this frame's early depth; the forward pass tests against
///     the finished depth.
/// </summary>
public readonly record struct TreeOcclusionStats(
    uint EarlyStemsTested,
    uint EarlyStemsDrawn,
    uint LateStemsTested,
    uint LateStemsDrawn,
    uint FinalStemsTested,
    uint FinalStemsDrawn,
    uint EarlyLeavesTested,
    uint EarlyLeavesDrawn,
    uint LateLeavesTested,
    uint LateLeavesDrawn,
    uint FinalLeavesTested,
    uint FinalLeavesDrawn);

/// <summary>
///     How finely near trees are built. <paramref name="PixelsPerTri" /> sets bark tessellation, stems thinner than
///     <paramref name="MinBarkRadiusPx" /> on screen carry no bark, and leaves thin out beyond
///     <paramref name="LeafStartDist" /> metres down to <paramref name="LeafMinKeep" /> of the crown.
///     Ray-traced trees follow it up to <see cref="High" />.
/// </summary>
public readonly record struct TreeDetail(float PixelsPerTri, float MinBarkRadiusPx, float LeafStartDist, float LeafMinKeep)
{
    public static readonly TreeDetail Lowest = new(24f, 1f, 2.75f, 0.013f);
    public static readonly TreeDetail Low = new(16f, 0.8f, 6f, 0.026f);
    public static readonly TreeDetail Medium = new(12f, 0.6f, 10f, 0.036f);
    public static readonly TreeDetail High = new(10f, 0.45f, 18f, 0.05f);
    // More leaves and segments than High: watch the debug overlay's tree line for an [OVF] buffer overflow.
    public static readonly TreeDetail Ultra = new(7f, 0.3f, 24f, 0.08f);
}

/// <summary>
///     Infinite-world streaming GPU tree generator (0 .. ~520 m around the camera).
///     As the camera crosses 32 m chunk boundaries, a background task gathers all trees within the active
///     streaming radius from <see cref="World.GetChunk" /> and uploads them seamlessly into a multi-copy
///     device-mapped buffer; beyond ~465..520 m, <see cref="GpuDistantTrees" /> takes over out to 3.8 km.
/// </summary>
public sealed class GpuTrees : ICustomGeometry3D, IRtGeometryProvider, IDisposable
{
    private const uint NoCascade = uint.MaxValue;
    private const int CounterCount = 20;
    private const int OcclusionStatCount = 12;
    // The late list: mesh-task args for stems and leaves, their counts, then the record indices (tree_occlusion).
    private const int LateListHeader = 8;
    private const int LateStemArgsOffset = 0;
    private const int LateLeafArgsOffset = 3 * sizeof(uint);
    private const int OcclusionStatsBytes = OcclusionStatCount * sizeof(uint);
    private const uint OcclusionOff = 0u, OcclusionEarly = 1u, OcclusionLate = 2u, OcclusionFinal = 3u;
    private const int CountersBytes = CounterCount * sizeof(uint);
    private const int L1IndirectOffset = 4 * sizeof(uint);
    private const int L2IndirectOffset = 7 * sizeof(uint);
    private const int StemIndirectOffset = 10 * sizeof(uint);
    private const int LeafIndirectOffset = 13 * sizeof(uint);

    // Phase 3B/3C: Procedural tree archetype BLAS pool (3 species * (6 live + 1 snag) = 21 archetypes).
    private const int RtSpeciesCount = 3;
    private const int RtLiveVariantsPerSpecies = 6;
    private const int RtArchetypesPerSpecies = RtLiveVariantsPerSpecies + 1;
    private const int RtTotalArchetypes = RtSpeciesCount * RtArchetypesPerSpecies;
    private const int RtVertexStride = 24;
    private const int RtMaxFullStemVerts = 3072;
    private const int RtMaxFullStemTris = 3600;
    private const int RtMaxFullLeafCards = 1536;
    private const int RtMaxCoarseStemVerts = 768;
    private const int RtMaxCoarseStemTris = 768;
    private const int RtMaxCoarseClusters = 32;
    private const int RtMaxSnagStemVerts = 1024;
    private const int RtMaxSnagStemTris = 1024;
    internal const float DefaultRtFullDetailRadiusMeters = 24f;
    private const float RtLeafKeep = 0.35f; // of the drawn cards, for bounces
    private const float RtMaxRadiusMeters = 120f;
    private const float RtCrownReachMeters = 10f;
    private const float SeasonStepsForCasters = 32f; // per season; each step checks again which crowns are bare
    private const int MaxTreeBlasBuildsPerFrame = 2;
    private const ulong EstimatedFullTreeScratchBytes = 2048UL * 1024UL;
    private const ulong EstimatedCoarseTreeScratchBytes = 128UL * 1024UL;
    private const uint RtFlagSnag = 1u << 0;
    private const uint RtFlagCoarse = 1u << 1;
    private const uint RtFlagOpaqueLeaves = 1u << 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeFinalizePush
    {
        public uint Mode;
        public uint NoTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeRtEmitPush
    {
        public uint Species;
        public uint Seed;
        public uint Flags;
        public uint MaxStemVerts;
        public uint MaxStemTris;
        public uint MaxLeafSlots;
        public float StandCoverage;
        public float StemSides, MinTwigRadius, LeafKeep;
    }

    private readonly record struct RtBuildWorkItem(int ArchetypeIndex, bool Coarse);

    private sealed class RtTreeArchetype(uint species, uint seed, bool isSnag, float trunkLength) : IDisposable
    {
        public readonly uint Species = species;
        public readonly uint Seed = seed;
        public readonly bool IsSnag = isSnag;
        public readonly float TrunkLength = trunkLength;

        public TreeDetail Detail; // of the full buffers
        public GpuOnlyBuffer? FullStemVerts;
        public GpuOnlyBuffer? FullStemIndices;
        public GpuOnlyBuffer? FullLeafVerts;
        public GpuAccelerationStructure? StemBlas;
        public GpuAccelerationStructure? LeafBlas;

        // The leaves that lamp shadows see: every drawn twig, cut out by its texture. The others are too coarse for a
        // shadow with sharp edges.
        public GpuOnlyBuffer? LampLeafVerts;
        public GpuAccelerationStructure? LampLeafBlas;

        public GpuOnlyBuffer? CoarseStemVerts;
        public GpuOnlyBuffer? CoarseStemIndices;
        public GpuOnlyBuffer? CoarseLeafVerts;
        public GpuAccelerationStructure? CoarseBlas;

        public void DisposeFull()
        {
            LampLeafBlas?.Dispose();
            LampLeafVerts?.Dispose();
            LeafBlas?.Dispose();
            StemBlas?.Dispose();
            FullLeafVerts?.Dispose();
            FullStemIndices?.Dispose();
            FullStemVerts?.Dispose();
            (LampLeafBlas, LampLeafVerts) = (null, null);
            (LeafBlas, StemBlas) = (null, null);
            (FullLeafVerts, FullStemIndices, FullStemVerts) = (null, null, null);
        }

        public void Dispose()
        {
            DisposeFull();
            CoarseBlas?.Dispose();
            CoarseLeafVerts?.Dispose();
            CoarseStemIndices?.Dispose();
            CoarseStemVerts?.Dispose();
        }
    }

    private const int StreamRadiusChunks = 15; // ±480 m window around camera chunk
    internal const float MaxStreamRadiusMeters = 475f;
    internal const float FullDetailRadius = 410f;
    private const float StreamFadeWidth = 64f;
    private const float StreamCrossfadeSeconds = 0.55f;
    private const int StreamSide = StreamRadiusChunks * 2 + 1;
    private const int MaxStreamedTrees = 24_576;

    private const int MaxLevel1Stems = 262_144;
    private const int MaxLevel2Stems = 1_048_576;
    private const int MaxStemSegments = 524_288;
    private const int MaxLeaves = 1_572_864;
    private const int DrawnViews = 5; // the camera and the shadow cascades
    private const int DrawnArgsBytes = DrawnViews * 2 * (5 + 1) * sizeof(uint); // indexed draw arguments, then record counts
    private const int MaxShrubsPerChunk = 2;
    private const int InteriorShrubThreshold = 34; // Out of 256 tree seeds.
    private const uint SnagBit = 1u << 23; // Matches tree_common.slang.

    private const int StemRecordBytes = 64;
    private const int StemSegmentBytes = 64;
    private const int LeafRecordBytes = 32;
    private const int TwigAtlasSize = 1024; // Matches tree_twigs.slang.
    private const int TwigAtlasMipLevels = 11;

    // Continuous LOD (Kuth et al., Sections 3.2 & 3.3); the rest is World.TreeDetail.
    private const float LeafFadeBand = 0.25f;

    [StructLayout(LayoutKind.Sequential)]
    private struct StemLevelGpu
    {
        public float Length, LengthV, Taper;
        public uint Segments;
        public float Curve, CurveV;
        public uint Branches;
        public float DownAngle, DownAngleV, Rotate, RotateV;
        public uint Sides;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeSpeciesGpu
    {
        public uint Shape;
        public float Height, HeightV, BaseSize;
        public float Ratio, RatioPower, AttractionUp;
        public uint LevelCount;
        public uint Leaves;
        public float LeafLength, LeafWidth;
        public float SeasonOffset;
        public Vector4 BarkColor;
        public Vector4 LeafColor;
        public SurfaceMaterialSettings BarkMaterial;
        public uint BarkMaterialId;
        public uint BarkVariant;
        public uint BarkPad0;
        public uint BarkPad1;
        public StemLevelGpu Level0, Level1, Level2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeInstanceGpu
    {
        public Vector3 Position;
        public float Scale;
        public float Yaw;
        public uint SpeciesFlags;
        public uint Seed;
        public float StandCoverage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeGenUniforms
    {
        public Matrix4 CameraVP;
        public Matrix4 CascadeVP0, CascadeVP1, CascadeVP2, CascadeVP3;
        public Vector4 CameraPosNear;
        public Vector4 ScreenProj;
        public Vector4 LodParams;
        public uint TreeCount, MaxLevel1, MaxLevel2, MaxSegments;
        public uint MaxLeaves;
        public VegetationFeatures Features;
        public float Season; // fills Caps2.z
        public uint Pad1;    // fills Caps2.w
        public TreeHandoffUniforms Handoff;
        public ShadowReceivers3D Receivers;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TreeHandoffUniforms
    {
        public Vector4 ResidentCoverage;
        public Vector2i FirstChunk;
        public uint ActiveSide;
        public float Clock;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeDrawUniforms
    {
        public float PixelsPerTri;
        public VegetationFeatures Features;
        public uint MaxSegments;
        public uint MaxLeaves;
        public int TerrainSeed;
        public uint Samples;
        public float Season;
        public uint OcclusionPhase;
        public Vector4 WindAxisAmp;   // xy = windAxis, z = swayAmp, w = leafFlutterAmp
        public Vector4 WindPhaseTime; // x = swayPhaseTime, y = flutterPhaseTime, zw = last frame's xy
        public Matrix4 OcclusionViewProj;
        public Vector4 OcclusionInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawnListPush
    {
        public Vector4 Camera;
        public uint MaxSegments;
        public uint MaxLeaves;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TwigBakePush
    {
        public float Season;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShrubDrawUniforms
    {
        public int Seed;
        public VistaFeatures Features;
        public float Season;
        public float Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShrubInstanceGpu
    {
        public Vector3 Position;
        public uint Seed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public uint FirstBatch;
        public uint Cascade;
    }

    private readonly World _world;
    private readonly float _trunkSink;
    private readonly WindField _wind;
    private readonly GpuTerrain _terrain;
    private readonly IGraphicsDevice _device;
    private readonly bool _rtSupported;
    private readonly bool _ommSupported;
    // By reference: they're the ones in TreeSpecies.All, and hashing a whole record for each tree is slow.
    private readonly Dictionary<TreeSpecies, uint> _speciesIndex = new(ReferenceEqualityComparer.Instance);

    // Lazy-initialized RT archetype BLAS pool & twig cutout state (zero allocation when RT disabled/unsupported).
    private bool _rtInitialized;
    private ComputePipeline? _twigCutout;
    private readonly ComputePipeline _treeRtEmit;
    private GpuOnlyBuffer? _twigCutouts;
    private GpuOnlyBuffer? _rtDummyLeafVerts;
    private GpuBuffer<ushort>? _rtFullLeafIndices;
    private GpuBuffer<ushort>? _rtLampLeafIndices;
    private GpuBuffer<ushort>? _rtCoarseLeafIndices;
    private RtTreeArchetype[]? _rtArchetypes;
    private RtBuildWorkItem[]? _rtBuildQueue;
    private int _rtBuildCursor;
    private TreeDetail _rtDetail; // what the archetypes are built for
    private uint _casterGeneration; // bumped when the archetypes are made again for light shadow maps
    private uint _twigLeafMaterialId;
    private int _rtFullInstancesLastFrame;
    private int _rtCoarseInstancesLastFrame;
    private readonly LightReachGrid _rtLampReach = new();
    private int _rtSnagInstancesLastFrame;

    private readonly ShaderPool _shaders;
    private readonly bool _taskShaders;
    private readonly ComputePipeline _level0;
    private readonly ComputePipeline _levelN;
    private readonly ComputePipeline _finalize;
    private readonly ComputePipeline? _listStems, _listLeaves;
    private readonly GpuOnlyBuffer? _drawn, _drawnArgs; // see tree_draw_lists.slang
    private readonly ComputePipeline _twigBake;
    private readonly ComputePipeline _twigMips;
    private readonly TreeBark _bark;
    private readonly GPUTexture _twigColor = CreateTwigAtlas();
    private readonly GPUTexture _twigMaterial = CreateTwigAtlas();
    private bool _twigAtlasReady;
    private float _bakedTwigSeason = float.NaN;
    private float _swayTime = float.NaN;
    private Vector2 _swayPhase, _prevSwayPhase;
    private readonly Pipeline _stemDepth;
    private readonly Pipeline _stemDepthOnly;
    private readonly Pipeline _stemShadow;
    private readonly LitPipeline _stemForward;
    private readonly Pipeline _stemVis;
    private readonly VisPipelines _stemVisCompute;
    private readonly Pipeline _leafDepth;
    private readonly Pipeline _leafDepthSingle;
    private readonly Pipeline _leafDepthOnly;
    private readonly Pipeline _leafDepthOnlySingle;
    private readonly Pipeline _leafShadow;
    private readonly LitPipeline _leafForward;
    private readonly Pipeline _shrubDepth;
    private readonly Pipeline _shrubDepthOnly;
    private readonly LitPipeline _shrubForward;

    private readonly GpuBuffer<TreeSpeciesGpu> _speciesBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.Device };
    private readonly GpuBuffer<TreeInstanceGpu> _treesBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    internal GpuBuffer<float> TreeArrivals { get; } = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuBuffer<ShrubInstanceGpu> _shrubBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuOnlyBuffer _level1Stems = new(BufferUsage.Storage, MaxLevel1Stems * StemRecordBytes);
    private readonly GpuOnlyBuffer _level2Stems = new(BufferUsage.Storage, MaxLevel2Stems * StemRecordBytes);
    private readonly GpuOnlyBuffer _segments = new(BufferUsage.Storage, MaxStemSegments * StemSegmentBytes);
    private readonly GpuOnlyBuffer _leaves = new(BufferUsage.Storage, MaxLeaves * LeafRecordBytes);
    private readonly GpuOnlyBuffer _counters = new(BufferUsage.Storage | BufferUsage.Indirect, CountersBytes);
    private readonly ReadbackBuffer[] _statsReadback = [new(CountersBytes), new(CountersBytes), new(CountersBytes)];
    private readonly bool[] _statsSlotPending = new bool[3];
    // Alternate frames: one is read back while the other is cleared, never the same buffer.
    private readonly GpuOnlyBuffer[] _occlusionStats =
        [new(BufferUsage.Storage, OcclusionStatsBytes), new(BufferUsage.Storage, OcclusionStatsBytes)];
    private int _occlusionStatsFrame;
    private readonly ReadbackBuffer[] _occlusionReadback = [new(OcclusionStatsBytes), new(OcclusionStatsBytes), new(OcclusionStatsBytes)];
    private readonly bool[] _occlusionSlotPending = new bool[3];
    private readonly GpuOnlyBuffer _lateList = new(BufferUsage.Storage | BufferUsage.Indirect,
        (LateListHeader + MaxStemSegments + MaxLeaves) * sizeof(uint));
    private int _occlusionWriteSlot;
    private long _lastOcclusionReadFrame = long.MinValue;
    private bool _occlusionStatsDirty = true;

    private sealed record TreeWindow(List<TreeInstanceGpu> Trees, List<ShrubInstanceGpu> Shrubs, float CompleteRadius);
    private sealed record TreeStream(PlacementRequest Request, Vector2i Center, long LevelRevision, long LevelGeneration, float Radius, Task<TreeWindow> Work);
    private readonly record struct TreeGenKey(
        Matrix4 CameraVP,
        Matrix4 CascadeVP0,
        Matrix4 CascadeVP1,
        Matrix4 CascadeVP2,
        Matrix4 CascadeVP3,
        Vector4 CameraPosNear,
        Vector4 ScreenProj,
        uint TreeCount,
        uint StreamGeneration,
        uint ActiveSide,
        VegetationFeatures Features,
        TreeDetail Detail,
        int SeasonBits);

    private TreeStream? _stream;
    private TreeStream? _stagedStream;
    private Vector2i _streamCenter;
    private long _residentRevision;
    private long _residentGeneration;
    private long _uploadedBarkRevision = -1;
    private float _completeStreamRadius;
    private float _residentRadius;
    private float[] _arrivals = new float[StreamSide * StreamSide];
    private float[] _nextArrivals = new float[StreamSide * StreamSide];
    private float _handoffClock;
    private float _lastStreamUpload = -1f;
    private int _treeCount;
    private uint _streamGeneration;
    private bool _hasGenerated;
    private bool _keptTrees;
    private Vector3 _lastGenForward;
    private TreeGenKey _lastGenKey;
    private TreeWindow _resident;
    private TreeWindow? _spareWindow; // whose lists the next one takes over
    private ReadOnlySpan<TreeInstanceGpu> ResidentTrees => CollectionsMarshal.AsSpan(_resident.Trees);
    private int _shrubCount;
    private int _statsWriteSlot;
    private long _lastReadStatsFrame = long.MinValue;

    internal GpuTrees(World world, float trunkSink, WindField wind, GpuTerrain terrain, IGraphicsDevice device, ShaderPool shaders)
    {
        _shaders = shaders;
        _world = world;
        _trunkSink = trunkSink;
        _wind = wind;
        _terrain = terrain;
        _device = device;
        _rtSupported = device.Capabilities.SupportsRayQuery && device.Capabilities.SupportsAccelerationStructure;
        _ommSupported = _rtSupported && device.Capabilities.SupportsOpacityMicromap;

        for (var i = 0; i < TreeSpecies.All.Length; i++)
            _speciesIndex[TreeSpecies.All[i]] = (uint)i;

        _level0 = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_level0"));
        _levelN = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_level_n"));
        _treeRtEmit = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_rt_emit"));
        _finalize = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_finalize"));
        _twigBake = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_twig_bake")) { Sliced = true };
        _twigMips = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_twig_mips"));
        _bark = new TreeBark(_shaders);

        // Without a task stage the mesh groups cull the records themselves. Without mesh shaders, compute shaders do.
        _taskShaders = device.Capabilities.SupportsTaskShaders || !device.Capabilities.SupportsMeshShaders;
        if (!device.Capabilities.SupportsMeshShaders)
        {
            OcclusionCulling = false;
            _listStems = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_draw_lists_stems"));
            _listLeaves = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_draw_lists"));
            _drawn = new GpuOnlyBuffer(BufferUsage.Storage, DrawnViews * (MaxStemSegments + MaxLeaves) * sizeof(uint));
            _drawnArgs = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, DrawnArgsBytes);
        }
        var noTask = _taskShaders ? "" : "_notask";
        var stemDepthShader = _shaders.GetOrLoad("Assets/Shaders/tree_stem_depth" + noTask);
        var stemDepthOnlyShader = _shaders.GetOrLoad("Assets/Shaders/tree_stem_depth_only" + noTask);
        var stemShadowShader = _shaders.GetOrLoad("Assets/Shaders/tree_stem_shadow" + noTask);
        var stemForwardShader = _shaders.GetOrLoad("Assets/Shaders/tree_stem_forward" + noTask);
        var leafDepthShader = _shaders.GetOrLoad("Assets/Shaders/tree_leaf_depth" + noTask);
        var leafDepthSingleShader = _shaders.GetOrLoad("Assets/Shaders/tree_leaf_depth_single" + noTask);
        var leafDepthOnlyShader = _shaders.GetOrLoad("Assets/Shaders/tree_leaf_depth_only" + noTask);
        var leafDepthOnlySingleShader = _shaders.GetOrLoad("Assets/Shaders/tree_leaf_depth_only_single" + noTask);
        var leafShadowShader = _shaders.GetOrLoad("Assets/Shaders/tree_leaf_shadow" + noTask);
        var leafForwardShader = _shaders.GetOrLoad("Assets/Shaders/tree_leaf_forward" + noTask);

        _stemDepth = new Pipeline(new PipelineDescription(stemDepthShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _stemDepthOnly = new Pipeline(new PipelineDescription(stemDepthOnlyShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _stemShadow = new Pipeline(new PipelineDescription(stemShadowShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true)
        });
        _stemForward = new LitPipeline(new PipelineDescription(stemForwardShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.Back),
            CoarseShading = true
        });
        var stemVisShader = _shaders.GetOrLoad("Assets/Shaders/tree_stem_vis" + (device.Capabilities.SupportsMeshShaders ? noTask : "_vertex"));
        _stemVis = new Pipeline(new PipelineDescription(stemVisShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
        _stemVisCompute = new VisPipelines(_shaders, "Assets/Shaders/tree_stem_vis");
        _leafDepth = new Pipeline(new PipelineDescription(leafDepthShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _leafDepthSingle = new Pipeline(new PipelineDescription(leafDepthSingleShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _leafDepthOnly = new Pipeline(new PipelineDescription(leafDepthOnlyShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _leafDepthOnlySingle = new Pipeline(new PipelineDescription(leafDepthOnlySingleShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _leafShadow = new Pipeline(new PipelineDescription(leafShadowShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true)
        });
        // Equal, so the texels the prepass cut out of a card fail the depth test before they are shaded.
        _leafForward = new LitPipeline(new PipelineDescription(leafForwardShader, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.None),
            CoarseShading = true
        });
        _shrubDepth = new Pipeline(new PipelineDescription(_shaders.GetOrLoad("Assets/Shaders/perimeter_shrubs_depth"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _shrubDepthOnly = new Pipeline(new PipelineDescription(_shaders.GetOrLoad("Assets/Shaders/perimeter_shrubs_depth_only"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _shrubForward = new LitPipeline(new PipelineDescription(_shaders.GetOrLoad("Assets/Shaders/perimeter_shrubs_forward"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.None),
            CoarseShading = true
        });

        UploadSpecies();

        // Synchronously warm up the spawn streaming window in parallel so Frame 1 already renders the full forest.
        var spawnChunk = new Vector2i(
            (int)MathF.Floor(world.SpawnPosition.X / World.ChunkSize),
            (int)MathF.Floor(world.SpawnPosition.Y / World.ChunkSize));
        _resident = GatherTreesAround(spawnChunk, world.ActivePlacement, world.NearTreeDistance);
        _residentRadius = world.NearTreeDistance;
        _completeStreamRadius = _resident.CompleteRadius;
        var initialCount = _resident.Trees.Count;
        UploadShrubs();
        _streamCenter = spawnChunk;
        Array.Fill(_arrivals, -1f);
        TreeArrivals.SetData(_arrivals);
        _treeCount = initialCount;
        if (initialCount > 0)
            _treesBuffer.SetData(ResidentTrees);
        else
            _treesBuffer.SetData(new TreeInstanceGpu[1]);

        StaticBytes = TreeSpecies.All.Length * Marshal.SizeOf<TreeSpeciesGpu>()
                    + Math.Max(1, initialCount) * Marshal.SizeOf<TreeInstanceGpu>();
    }

    public int StaticBytes { get; private set; }
    public float WindStrength { get; set; } = 0.35f;
    public GpuTreeStats LastStats { get; private set; }

    /// <summary>
    ///     Culls trees by occlusion in the camera passes when the renderer offers it
    ///     (<see cref="ReferenceRenderer3D.CustomOcclusionCulling" />).
    /// </summary>
    public bool OcclusionCulling { get; set; } = true;

    /// <summary>
    ///     How many tree cascade casters (counting a tree once per cascade) a few frames back were left out because
    ///     their shadow can't reach the camera's view (<see cref="Render3DContext.ShadowReceivers" />).
    /// </summary>
    public uint LastReceiverCulled { get; private set; }

    /// <summary>What occlusion culling did, a few frames back.</summary>
    public TreeOcclusionStats LastOcclusionStats { get; private set; }

    // Two-phase culling gives a history to cull the depth prepass by; the forward pass always has a final depth.
    private static bool CullsDepth(in Render3DContext ctx) => ctx.OcclusionHistory is not null;
    public int ShrubCount => _shrubCount;
    public int RtArchetypeBlasesBuilt => _rtBuildCursor;
    public int RtTotalArchetypeBlases => _rtBuildQueue?.Length ?? 0;
    public (int Full, int Coarse, int Snag) RtLastInstanceCounts =>
        (_rtFullInstancesLastFrame, _rtCoarseInstancesLastFrame, _rtSnagInstancesLastFrame);

    public ulong RtBlasBytes
    {
        get
        {
            if (_rtArchetypes is null) return 0UL;
            ulong total = 0UL;
            for (var i = 0; i < _rtArchetypes.Length; i++)
            {
                var a = _rtArchetypes[i];
                if (a.StemBlas is { } sb) total += sb.CompactedSizeBytes > 0 ? sb.CompactedSizeBytes : sb.SizeBytes;
                if (a.LeafBlas is { } lb) total += lb.CompactedSizeBytes > 0 ? lb.CompactedSizeBytes : lb.SizeBytes;
                if (a.LampLeafBlas is { } ll) total += ll.CompactedSizeBytes > 0 ? ll.CompactedSizeBytes : ll.SizeBytes;
                if (a.CoarseBlas is { } cb) total += cb.CompactedSizeBytes > 0 ? cb.CompactedSizeBytes : cb.SizeBytes;
            }
            return total;
        }
    }

    public void PrepareRtGeometry(ICommandList commands, in Render3DContext context, ref RtBuildBudget budget)
    {
        if (!_rtSupported) return;
        EnsureRtInitialized(commands);
        if (_rtDetail != _world.TreeDetail)
        {
            // Each archetype stays traced as it was until its turn in the queue.
            _rtDetail = _world.TreeDetail;
            _rtBuildCursor = 0;
        }

        if (_rtBuildQueue is null || _rtBuildCursor >= _rtBuildQueue.Length) return;

        var built = 0;
        while (_rtBuildCursor < _rtBuildQueue.Length && built < MaxTreeBlasBuildsPerFrame)
        {
            var item = _rtBuildQueue[_rtBuildCursor];
            var arch = _rtArchetypes![item.ArchetypeIndex];
            var estScratch = item.Coarse || arch.IsSnag
                ? EstimatedCoarseTreeScratchBytes
                : EstimatedFullTreeScratchBytes;
            if (!budget.CanBuild(estScratch)) break;

            BuildArchetypeBlas(commands, arch, item.Coarse);
            budget.RecordBuild(estScratch);
            _rtBuildCursor++;
            built++;
        }
    }

    public void CollectRtInstances(in Render3DContext context, RtInstanceCollector collector)
    {
        _rtFullInstancesLastFrame = 0;
        _rtCoarseInstancesLastFrame = 0;
        _rtSnagInstancesLastFrame = 0;

        if (!_rtSupported || !_rtInitialized || _rtArchetypes is null || _treeCount == 0) return;

        var fullLeafIdxAddr = _rtFullLeafIndices?.DeviceAddress ?? 0UL;
        var coarseLeafIdxAddr = _rtCoarseLeafIndices?.DeviceAddress ?? 0UL;
        var camX = context.Camera.Position.X;
        var camZ = context.Camera.Position.Z;
        var fullRadius = Math.Clamp(_world.RtTreeDetailDistance, 0f, RtMaxRadiusMeters);
        var fullRadiusSq = fullRadius * fullRadius;
        const float maxRadiusSq = RtMaxRadiusMeters * RtMaxRadiusMeters;
        _rtLampReach.Build(context.Scene.Lights.Bounds, context.Camera.Position.Xz, context.LightShadowDistance,
            RtCrownReachMeters, context.Scene.Lights.Shades);

        var opaqueFullLeaves = !_ommSupported;
        var fullLeafFlags = opaqueFullLeaves
            ? RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive
            : RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive | RtGeometryFlags.AlphaTested;
        var fullLeafInstFlags = opaqueFullLeaves
            ? GeometryInstanceFlags.TriangleFacingCullDisable | GeometryInstanceFlags.ForceOpaque
            : GeometryInstanceFlags.TriangleFacingCullDisable;
        const RtGeometryFlags coarseLeafFlags =
            RtGeometryFlags.Index16 | RtGeometryFlags.ThinTransmissive;

        Span<RtGeometryRecord> liveRecords = stackalloc RtGeometryRecord[2];
        var trees = ResidentTrees;
        var count = Math.Min(_treeCount, trees.Length);
        var season = _world.Season;
        var snowW = Seasons.SnowWeight(season);
        var frostW = Seasons.FrostWeight(season);
        var (swayAxisAmp, swayPhase) = Sway(context.Time);

        for (var i = 0; i < count; i++)
        {
            ref readonly var tree = ref trees[i];
            var dx = tree.Position.X - camX;
            var dz = tree.Position.Z - camZ;
            var distSq = dx * dx + dz * dz;
            // Trees near a lamp are there in full detail for its shadow rays, so its shadows don't change with distance.
            var bounces = distSq <= maxRadiusSq;
            var nearLamp = _rtLampReach.Contains(tree.Position.X, tree.Position.Z);
            if (!bounces && !nearLamp) continue;
            var wantCoarse = distSq > fullRadiusSq;
            var lampStem = nearLamp ? RtRayMask.TreeStemDetail : 0;

            var species = Math.Min(tree.SpeciesFlags & 3u, (uint)(RtSpeciesCount - 1));
            var spInfo = TreeSpecies.All[(int)species];
            var baseBarkColor = ResolveBarkColor((int)species, spInfo.BarkColor);
            var treeJitter = Seasons.TreePhaseFromSeed(tree.Seed);
            var effSeason = Seasons.EffectiveSeason(season, spInfo.SeasonOffset, treeJitter);
            var seasonalBark = snowW > 0.001f
                ? Vector3.Lerp(baseBarkColor, Seasons.SnowAlbedo, snowW * 0.28f)
                : baseBarkColor;
            var barkScale = new Vector4(seasonalBark, float.Lerp(0.90f, 0.72f, snowW * 0.5f));
            var seasonalLeaf = Seasons.FoliageColor(spInfo.LeafColor, species, effSeason, treeJitter * 0.85f);
            var transScale = species == 2u ? float.Lerp(0.55f, 0.24f, frostW) : 1.0f;
            var leafScale = new Vector4(seasonalLeaf, transScale);
            var leafTransTint = new Vector4(Seasons.LeafTransmissionTint(season, species), 0.0f);
            var isSnag = (tree.SpeciesFlags & SnagBit) != 0;
            var (arch, cs, ss, sy, treeTrunkLen) = FitArchetype(_rtArchetypes, in tree, species, isSnag);
            var lean = nearLamp ? SwayLean(tree.Position.Xz, treeTrunkLen, swayAxisAmp, swayPhase.X) : Vector2.Zero;

            if (isSnag)
            {
                if (arch.StemBlas is not { DeviceAddress: > 0 } snagBlas
                    || arch.FullStemVerts is not { DeviceAddress: > 0 } snagVerts
                    || arch.FullStemIndices is not { DeviceAddress: > 0 } snagIndices)
                    continue;

                var snagBark = Vector3.Lerp(seasonalBark, new Vector3(0.16f, 0.14f, 0.11f), 0.35f * (1f - snowW * 0.5f));
                var inst = new TlasInstanceData
                {
                    Row0 = new Vector4(cs, 0f, -ss, tree.Position.X),
                    Row1 = new Vector4(0f, sy, 0f, tree.Position.Y),
                    Row2 = new Vector4(ss, 0f, cs, tree.Position.Z),
                    CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, (byte)((bounces ? RtRayMask.TreeStem : 0) | lampStem)),
                    SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.ForceOpaque),
                    BlasDeviceAddress = snagBlas.DeviceAddress
                };
                var rec = new RtGeometryRecord
                {
                    PositionAddr = snagVerts.DeviceAddress,
                    AttributeAddr = 0UL,
                    IndexAddr = snagIndices.DeviceAddress,
                    MaterialId = species,
                    KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeStem, RtGeometryFlags.None, (byte)species),
                    DequantScale = new Vector4(snagBark, float.Lerp(0.92f, 0.74f, snowW * 0.5f))
                };
                collector.AddInstance(inst, in rec, lean);
                _rtSnagInstancesLastFrame++;
                continue;
            }

            // Winter bare deciduous swap: emit stem-only StemBlas so winter sky light passes freely through bare crowns.
            if (species != 2u && Seasons.IsDeciduousBare(effSeason, species))
            {
                if (arch.StemBlas is not { DeviceAddress: > 0 } stemBlas
                    || arch.FullStemVerts is not { DeviceAddress: > 0 } stemVerts
                    || arch.FullStemIndices is not { DeviceAddress: > 0 } stemIndices)
                    continue;

                var inst = new TlasInstanceData
                {
                    Row0 = new Vector4(cs, 0f, -ss, tree.Position.X),
                    Row1 = new Vector4(0f, sy, 0f, tree.Position.Y),
                    Row2 = new Vector4(ss, 0f, cs, tree.Position.Z),
                    CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, (byte)((bounces ? RtRayMask.TreeStem : 0) | lampStem)),
                    SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.ForceOpaque),
                    BlasDeviceAddress = stemBlas.DeviceAddress
                };
                var rec = new RtGeometryRecord
                {
                    PositionAddr = stemVerts.DeviceAddress,
                    AttributeAddr = 0UL,
                    IndexAddr = stemIndices.DeviceAddress,
                    MaterialId = species,
                    KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeStem, RtGeometryFlags.None, (byte)species),
                    DequantScale = barkScale
                };
                collector.AddInstance(inst, in rec, lean);
                if (wantCoarse) _rtCoarseInstancesLastFrame++;
                else _rtFullInstancesLastFrame++;
                continue;
            }

            if (wantCoarse && bounces
                && arch.CoarseBlas is { DeviceAddress: > 0 } coarseBlas
                && arch.CoarseStemVerts is { DeviceAddress: > 0 } cStemVerts
                && arch.CoarseStemIndices is { DeviceAddress: > 0 } cStemIdx
                && arch.CoarseLeafVerts is { DeviceAddress: > 0 } cLeafVerts
                && coarseLeafIdxAddr != 0)
            {
                var inst = new TlasInstanceData
                {
                    Row0 = new Vector4(cs, 0f, -ss, tree.Position.X),
                    Row1 = new Vector4(0f, sy, 0f, tree.Position.Y),
                    Row2 = new Vector4(ss, 0f, cs, tree.Position.Z),
                    CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, RtRayMask.TreeStem | RtRayMask.TreeLeaf),
                    SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.ForceOpaque),
                    BlasDeviceAddress = coarseBlas.DeviceAddress
                };
                liveRecords[0] = new RtGeometryRecord
                {
                    PositionAddr = cStemVerts.DeviceAddress,
                    AttributeAddr = 0UL,
                    IndexAddr = cStemIdx.DeviceAddress,
                    MaterialId = species,
                    KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeStem, RtGeometryFlags.None, (byte)species),
                    DequantScale = barkScale
                };
                liveRecords[1] = new RtGeometryRecord
                {
                    PositionAddr = cLeafVerts.DeviceAddress,
                    AttributeAddr = 0UL,
                    IndexAddr = coarseLeafIdxAddr,
                    MaterialId = _twigLeafMaterialId,
                    KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeLeaf, coarseLeafFlags, (byte)species),
                    DequantScale = leafScale,
                    DequantOffset = leafTransTint
                };
                collector.AddInstance(inst, liveRecords);
                _rtCoarseInstancesLastFrame++;
            }
            if (!wantCoarse || nearLamp)
            {
                if (arch.StemBlas is not { DeviceAddress: > 0 } stemBlas
                    || arch.LeafBlas is not { DeviceAddress: > 0 } leafBlas
                    || arch.FullStemVerts is not { DeviceAddress: > 0 } fStemVerts
                    || arch.FullStemIndices is not { DeviceAddress: > 0 } fStemIdx
                    || arch.FullLeafVerts is not { DeviceAddress: > 0 } fLeafVerts
                    || arch.LampLeafBlas is not { DeviceAddress: > 0 } lampLeafBlas
                    || arch.LampLeafVerts is not { DeviceAddress: > 0 } lampLeafVerts
                    || fullLeafIdxAddr == 0)
                    continue;

                // Keep stems in a single-sided instance (None) so GI rays escaping from inside a swayed or
                // archetype-approximated trunk cull backfaces cleanly, while leaf cards stay double-sided.
                var stemInst = new TlasInstanceData
                {
                    Row0 = new Vector4(cs, 0f, -ss, tree.Position.X),
                    Row1 = new Vector4(0f, sy, 0f, tree.Position.Y),
                    Row2 = new Vector4(ss, 0f, cs, tree.Position.Z),
                    CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, (byte)((wantCoarse ? 0 : RtRayMask.TreeStem) | lampStem)),
                    SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.ForceOpaque),
                    BlasDeviceAddress = stemBlas.DeviceAddress
                };
                var stemRec = new RtGeometryRecord
                {
                    PositionAddr = fStemVerts.DeviceAddress,
                    AttributeAddr = 0UL,
                    IndexAddr = fStemIdx.DeviceAddress,
                    MaterialId = species,
                    KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeStem, RtGeometryFlags.None, (byte)species),
                    DequantScale = barkScale
                };
                collector.AddInstance(stemInst, in stemRec, lean);

                var leafInst = new TlasInstanceData
                {
                    Row0 = new Vector4(cs, 0f, -ss, tree.Position.X),
                    Row1 = new Vector4(0f, sy, 0f, tree.Position.Y),
                    Row2 = new Vector4(ss, 0f, cs, tree.Position.Z),
                    CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, RtRayMask.TreeLeaf),
                    SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, fullLeafInstFlags),
                    BlasDeviceAddress = leafBlas.DeviceAddress
                };
                var leafRec = new RtGeometryRecord
                {
                    PositionAddr = fLeafVerts.DeviceAddress,
                    AttributeAddr = 0UL,
                    IndexAddr = fullLeafIdxAddr,
                    MaterialId = _twigLeafMaterialId,
                    KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeLeaf, fullLeafFlags, (byte)species),
                    DequantScale = leafScale,
                    DequantOffset = leafTransTint
                };
                if (!wantCoarse) collector.AddInstance(leafInst, in leafRec, lean);
                if (nearLamp)
                {
                    collector.AddInstance(leafInst with
                    {
                        CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(0u, RtRayMask.TreeLeafDetail),
                        SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, GeometryInstanceFlags.TriangleFacingCullDisable),
                        BlasDeviceAddress = lampLeafBlas.DeviceAddress
                    }, leafRec with
                    {
                        PositionAddr = lampLeafVerts.DeviceAddress,
                        IndexAddr = _rtLampLeafIndices!.DeviceAddress,
                        KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeLeaf,
                            RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive | RtGeometryFlags.AlphaTested,
                            (byte)species)
                    }, lean);
                }
                _rtFullInstancesLastFrame++;
            }
        }
    }

    // The archetype that stands in for a tree, its turned uniform scale, and the tree's trunk length.
    // Matches tree_level0.slang (TreeArchetypeSeed + uniform trunkScale) so RT trunks align with rasterized trunks.
    private static (RtTreeArchetype Archetype, float Cos, float Sin, float Height, float TrunkLength) FitArchetype(
        RtTreeArchetype[] archetypes, in TreeInstanceGpu tree, uint species, bool isSnag)
    {
        var variant = isSnag
            ? RtLiveVariantsPerSpecies
            : (int)(HashU32(tree.Seed) % (uint)RtLiveVariantsPerSpecies);
        var arch = archetypes[(int)species * RtArchetypesPerSpecies + variant];
        var (sinYaw, cosYaw) = MathF.SinCos(tree.Yaw);
        var ageNorm = isSnag ? 0.75f : ((tree.SpeciesFlags >> 8) & 0xFFu) * (1f / 255f);
        var scale = tree.Scale * float.Lerp(0.88f, 1.08f, ageNorm);
        return (arch, cosYaw * scale, sinYaw * scale, scale, arch.TrunkLength * scale);
    }

    public long LightShadowVersion =>
        HashCode.Combine(_streamGeneration, _casterGeneration, (int)(_world.Season * SeasonStepsForCasters));

    // False until the archetypes are there at the current detail. Then PrepareLightShadowCasters replaces their buffers.
    private bool ShadowCastersReady
    {
        get
        {
            if (_rtArchetypes is null) return false;
            var detail = _world.TreeDetail;
            foreach (var arch in _rtArchetypes)
                if (arch.FullStemVerts is null || arch.Detail != detail) return false;
            return true;
        }
    }

    // The light shadow maps draw the archetypes that rays hit, so both kinds of shadow come from the same shapes.
    private void PrepareLightShadowCasters(ICommandList cmd)
    {
        EnsureRtInitialized(cmd);
        if (ShadowCastersReady) return;
        _rtDetail = _world.TreeDetail;
        foreach (var arch in _rtArchetypes!)
        {
            arch.DisposeFull();
            EmitFullArchetype(cmd, arch);
        }
        _rtBuildCursor = 0; // Rays need acceleration structures of the new shapes.
        _casterGeneration++;
    }

    public void CollectLightShadowCasters(Vector4 light, LightShadowCasters casters)
    {
        if (!ShadowCastersReady) return;
        var reach = light.W + RtCrownReachMeters;
        foreach (ref readonly var tree in ResidentTrees[..Math.Min(_treeCount, _resident.Trees.Count)])
        {
            if ((tree.Position.Xz - light.Xz).LengthSquared >= reach * reach) continue;
            var species = Math.Min(tree.SpeciesFlags & 3u, (uint)(RtSpeciesCount - 1));
            var isSnag = (tree.SpeciesFlags & SnagBit) != 0;
            var (arch, cs, ss, sy, trunkLength) = FitArchetype(_rtArchetypes!, in tree, species, isSnag);
            if (arch.FullStemVerts is not { DeviceAddress: > 0 } stemVerts || arch.FullStemIndices is not { } stemIndices) continue;

            var stems = new LightShadowCaster
            {
                Row0 = new Vector4(cs, 0f, -ss, tree.Position.X),
                Row1 = new Vector4(0f, sy, 0f, tree.Position.Y),
                Row2 = new Vector4(ss, 0f, cs, tree.Position.Z),
                Bounds = new Vector4(tree.Position + new Vector3(0f, trunkLength * 0.5f, 0f), trunkLength * 0.5f + RtCrownReachMeters * 0.5f),
                Positions = stemVerts.DeviceAddress,
                VertexStride = RtVertexStride,
                Indices = stemIndices,
                IndexCount = (isSnag ? RtMaxSnagStemTris : RtMaxFullStemTris) * 3
            };
            casters.Add(in stems);

            var effSeason = Seasons.EffectiveSeason(_world.Season, TreeSpecies.All[(int)species].SeasonOffset, Seasons.TreePhaseFromSeed(tree.Seed));
            if (isSnag || Seasons.IsDeciduousBare(effSeason, species)) continue;
            if (arch.LampLeafVerts is not { DeviceAddress: > 0 } leafVerts || _rtLampLeafIndices is null) continue;
            casters.Add(stems with
            {
                Positions = leafVerts.DeviceAddress,
                Indices = _rtLampLeafIndices,
                Index16 = true,
                IndexCount = RtMaxFullLeafCards * 18,
                AlphaTexture = (int)(_twigLeafMaterialId & 0xFFFFu)
            });
        }
    }

    private void EnsureRtInitialized(ICommandList cmd)
    {
        if (_rtInitialized) return;
        _rtInitialized = true;

        // Always fit RT octagon cutouts against the fullest summer silhouette so they remain conservative in all seasons.
        if (!_twigAtlasReady || Seasons.CircularDistance(_bakedTwigSeason, Seasons.Summer) > 0.001f)
            BakeTwigAtlas(cmd, Seasons.Summer);

        var colorSlot = _device.RegisterBindless(_twigColor);
        var matSlot = _device.RegisterBindless(_twigMaterial);
        _twigLeafMaterialId = (colorSlot >= 0 ? (uint)colorSlot & 0xFFFFu : 0u)
                            | ((matSlot >= 0 ? (uint)matSlot & 0xFFFFu : 0u) << 16);

        _twigCutout = new ComputePipeline(_shaders.GetOrLoad("Assets/Shaders/tree_twig_cutout"));

        // 6 twig atlas tiles * 8 CCW octagon vertices * 8 bytes (float2) = 384 bytes.
        _twigCutouts = new GpuOnlyBuffer(BufferUsage.Storage, 6 * 8 * sizeof(float) * 2);
        _rtDummyLeafVerts = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput, RtVertexStride);

        // One-time tight cutout fitting from summer TwigColor alpha (also transitions _twigColor -> SHADER_READ_ONLY_OPTIMAL).
        cmd.SetComputePipeline(_twigCutout);
        cmd.SetTexture(2, _twigColor, Sampler.LinearClamp);
        cmd.SetStorageBuffer(3, _twigCutouts, writable: true);
        cmd.Dispatch(6, 1, 1);

        // Re-bake twig atlas to match the initial active season if launched outside Summer.
        if (Seasons.CircularDistance(_world.Season, _bakedTwigSeason) >= 0.03f)
            BakeTwigAtlas(cmd, _world.Season);

        // Optional VK_EXT_opacity_micromap hook (RADV on RX 9070 XT does not expose OMM; tight cutouts + bindless alpha test run).
        if (_ommSupported)
            PrepareTwigOpacityMicromaps(cmd);

        // Shared static uint16 index buffer for full leaf cards. The lamps' cards are always octagons.
        // - With OMM: 8-vertex conservative octagon cutouts (6 triangles/card).
        // - Without OMM: 4-vertex area-matched opaque diamond cutouts (2 triangles/card, 3x fewer BLAS tris).
        _rtFullLeafIndices = CreateFanIndices(RtMaxFullLeafCards, _ommSupported ? 8 : 4);
        _rtLampLeafIndices = CreateFanIndices(RtMaxFullLeafCards, 8);

        // Shared static uint16 index buffer for coarse opaque crown cluster octahedrons (8 triangles/cluster).
        ReadOnlySpan<ushort> octTris = [0, 1, 2, 0, 2, 3, 0, 3, 4, 0, 4, 1, 5, 2, 1, 5, 3, 2, 5, 4, 3, 5, 1, 4];
        var coarseIndices = new ushort[RtMaxCoarseClusters * octTris.Length];
        for (var cluster = 0; cluster < RtMaxCoarseClusters; cluster++)
        {
            var v = (ushort)(cluster * 6);
            var dstBase = cluster * octTris.Length;
            for (var t = 0; t < octTris.Length; t++)
                coarseIndices[dstBase + t] = (ushort)(v + octTris[t]);
        }
        _rtCoarseLeafIndices = new GpuBuffer<ushort>(
            BufferUsage.Index | BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput)
        {
            Placement = MemoryPlacement.Device
        };
        _rtCoarseLeafIndices.SetData(coarseIndices);

        // Allocate archetype metadata & round-robin build queue (Full/Snag first, then Coarse proxies).
        _rtArchetypes = new RtTreeArchetype[RtTotalArchetypes];
        for (uint sp = 0; sp < RtSpeciesCount; sp++)
        {
            var spInfo = TreeSpecies.All[(int)sp];
            for (var v = 0; v < RtLiveVariantsPerSpecies; v++)
            {
                // Independent of World.Seed so switching levels doesn't rebuild all 21 archetype BLASes.
                var seed = HashU32((sp + 1u) * 0x9E3779B9u ^ (uint)(v + 1) * 0x85EBCA6Bu ^ 1337u);
                var archLen = ArchetypeTrunkLength(spInfo, seed);
                _rtArchetypes[sp * RtArchetypesPerSpecies + v] = new RtTreeArchetype(sp, seed, isSnag: false, archLen);
            }
            var snagSeed = HashU32((sp + 1u) * 0xC2B2AE35u ^ 0x27D4EB2Fu ^ 1337u);
            var snagLen = ArchetypeTrunkLength(spInfo, snagSeed);
            _rtArchetypes[sp * RtArchetypesPerSpecies + RtLiveVariantsPerSpecies] = new RtTreeArchetype(sp, snagSeed, isSnag: true, snagLen);
        }

        var queue = new List<RtBuildWorkItem>(RtSpeciesCount * (RtLiveVariantsPerSpecies * 2 + 1));
        for (var v = 0; v < RtLiveVariantsPerSpecies; v++)
        for (var sp = 0; sp < RtSpeciesCount; sp++)
            queue.Add(new RtBuildWorkItem(sp * RtArchetypesPerSpecies + v, Coarse: false));
        for (var sp = 0; sp < RtSpeciesCount; sp++)
            queue.Add(new RtBuildWorkItem(sp * RtArchetypesPerSpecies + RtLiveVariantsPerSpecies, Coarse: false));
        for (var v = 0; v < RtLiveVariantsPerSpecies; v++)
        for (var sp = 0; sp < RtSpeciesCount; sp++)
            queue.Add(new RtBuildWorkItem(sp * RtArchetypesPerSpecies + v, Coarse: true));

        _rtBuildQueue = [.. queue];
        _rtBuildCursor = 0;
    }

    // Indices of cards that are each a triangle fan of their own vertices.
    private static GpuBuffer<ushort> CreateFanIndices(int cards, int vertsPerCard)
    {
        var indices = new ushort[cards * (vertsPerCard - 2) * 3];
        var k = 0;
        for (var card = 0; card < cards; card++)
        {
            var v = card * vertsPerCard;
            for (var tri = 1; tri < vertsPerCard - 1; tri++)
            {
                indices[k++] = (ushort)v;
                indices[k++] = (ushort)(v + tri);
                indices[k++] = (ushort)(v + tri + 1);
            }
        }
        var buffer = new GpuBuffer<ushort>(BufferUsage.Index | BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput)
        {
            Placement = MemoryPlacement.Device
        };
        buffer.SetData(indices);
        return buffer;
    }

    private void PrepareTwigOpacityMicromaps(ICommandList cmd)
    {
        // Reserved optional VK_EXT_opacity_micromap bake hook when hardware supports OMM.
        _ = cmd;
    }

    private void BuildArchetypeBlas(ICommandList cmd, RtTreeArchetype arch, bool coarse)
    {
        const BufferUsage vertexUsage = BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        const BufferUsage indexUsage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        const AccelerationStructureFlags buildFlags = AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowCompaction;

        // The coarse crowns are the same at every detail.
        if (coarse && arch.CoarseBlas is not null) return;
        if (!coarse) arch.DisposeFull();

        if (arch.IsSnag)
        {
            EmitFullArchetype(cmd, arch);
            arch.StemBlas = new GpuAccelerationStructure(topLevel: false);

            var stemGeom = new BlasTriangleGeometry(
                VertexBuffer: arch.FullStemVerts!,
                VertexByteOffset: 0UL,
                VertexStride: RtVertexStride,
                MaxVertexIndex: RtMaxSnagStemVerts - 1,
                IndexBuffer: arch.FullStemIndices,
                IndexByteOffset: 0UL,
                PrimitiveCount: RtMaxSnagStemTris,
                Index16: false,
                Opaque: true);

            cmd.BuildBlas(arch.StemBlas, [stemGeom], buildFlags);
            cmd.RequestBlasCompaction(arch.StemBlas);
            return;
        }

        if (coarse)
        {
            arch.CoarseStemVerts = new GpuOnlyBuffer(vertexUsage, RtMaxCoarseStemVerts * RtVertexStride);
            arch.CoarseStemIndices = new GpuOnlyBuffer(indexUsage, RtMaxCoarseStemTris * 3 * sizeof(uint));
            arch.CoarseLeafVerts = new GpuOnlyBuffer(vertexUsage, RtMaxCoarseClusters * 6 * RtVertexStride);
            arch.CoarseBlas = new GpuAccelerationStructure(topLevel: false);

            cmd.SetComputePipeline(_treeRtEmit);
            cmd.SetStorageBuffer(0, _speciesBuffer, writable: false);
            cmd.SetStorageBuffer(1, _twigCutouts!, writable: false);
            cmd.SetStorageBuffer(2, arch.CoarseStemVerts, writable: true);
            cmd.SetStorageBuffer(3, arch.CoarseStemIndices, writable: true);
            cmd.SetStorageBuffer(4, arch.CoarseLeafVerts, writable: true);
            cmd.PushConstants(RtEmitPush(arch) with
            {
                Flags = RtFlagCoarse,
                MaxStemVerts = RtMaxCoarseStemVerts,
                MaxStemTris = RtMaxCoarseStemTris,
                MaxLeafSlots = RtMaxCoarseClusters
            });
            cmd.Dispatch(1, 1, 1);

            var stemGeom = new BlasTriangleGeometry(
                VertexBuffer: arch.CoarseStemVerts,
                VertexByteOffset: 0UL,
                VertexStride: RtVertexStride,
                MaxVertexIndex: RtMaxCoarseStemVerts - 1,
                IndexBuffer: arch.CoarseStemIndices,
                IndexByteOffset: 0UL,
                PrimitiveCount: RtMaxCoarseStemTris,
                Index16: false,
                Opaque: true);
            var leafGeom = new BlasTriangleGeometry(
                VertexBuffer: arch.CoarseLeafVerts,
                VertexByteOffset: 0UL,
                VertexStride: RtVertexStride,
                MaxVertexIndex: RtMaxCoarseClusters * 6 - 1,
                IndexBuffer: _rtCoarseLeafIndices,
                IndexByteOffset: 0UL,
                PrimitiveCount: RtMaxCoarseClusters * 8,
                Index16: true,
                Opaque: true);

            cmd.BuildBlas(arch.CoarseBlas, [stemGeom, leafGeom], buildFlags);
            cmd.RequestBlasCompaction(arch.CoarseBlas);
            return;
        }

        var opaqueFullLeaves = !_ommSupported;
        var fullVertsPerCard = opaqueFullLeaves ? 4 : 8;
        var fullTrisPerCard = opaqueFullLeaves ? 2 : 6;
        EmitFullArchetype(cmd, arch);
        arch.StemBlas = new GpuAccelerationStructure(topLevel: false);
        arch.LeafBlas = new GpuAccelerationStructure(topLevel: false);
        arch.LampLeafBlas = new GpuAccelerationStructure(topLevel: false);

        var fullStemGeom = new BlasTriangleGeometry(
            VertexBuffer: arch.FullStemVerts!,
            VertexByteOffset: 0UL,
            VertexStride: RtVertexStride,
            MaxVertexIndex: RtMaxFullStemVerts - 1,
            IndexBuffer: arch.FullStemIndices,
            IndexByteOffset: 0UL,
            PrimitiveCount: RtMaxFullStemTris,
            Index16: false,
            Opaque: true);
        var fullLeafGeom = new BlasTriangleGeometry(
            VertexBuffer: arch.FullLeafVerts!,
            VertexByteOffset: 0UL,
            VertexStride: RtVertexStride,
            MaxVertexIndex: RtMaxFullLeafCards * fullVertsPerCard - 1,
            IndexBuffer: _rtFullLeafIndices,
            IndexByteOffset: 0UL,
            PrimitiveCount: RtMaxFullLeafCards * fullTrisPerCard,
            Index16: true,
            Opaque: opaqueFullLeaves);
        var lampLeafGeom = new BlasTriangleGeometry(
            VertexBuffer: arch.LampLeafVerts!,
            VertexByteOffset: 0UL,
            VertexStride: RtVertexStride,
            MaxVertexIndex: RtMaxFullLeafCards * 8 - 1,
            IndexBuffer: _rtLampLeafIndices,
            IndexByteOffset: 0UL,
            PrimitiveCount: RtMaxFullLeafCards * 6,
            Index16: true,
            Opaque: false);

        // Separate single-sided stem BLAS and double-sided leaf BLAS so stems always cull backfaces while leaves stay double-sided.
        cmd.BuildBlas(arch.StemBlas, [fullStemGeom], buildFlags);
        cmd.RequestBlasCompaction(arch.StemBlas);
        cmd.BuildBlas(arch.LeafBlas, [fullLeafGeom], buildFlags);
        cmd.RequestBlasCompaction(arch.LeafBlas);
        cmd.BuildBlas(arch.LampLeafBlas, [lampLeafGeom], buildFlags);
        cmd.RequestBlasCompaction(arch.LampLeafBlas);
    }

    // Grows an archetype's triangles at full detail; a snag has no leaves.
    private void EmitFullArchetype(ICommandList cmd, RtTreeArchetype arch)
    {
        const BufferUsage vertexUsage = BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        const BufferUsage indexUsage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        var (maxVerts, maxTris) = arch.IsSnag ? (RtMaxSnagStemVerts, RtMaxSnagStemTris) : (RtMaxFullStemVerts, RtMaxFullStemTris);
        arch.Detail = _rtDetail;
        arch.FullStemVerts = new GpuOnlyBuffer(vertexUsage, maxVerts * RtVertexStride);
        arch.FullStemIndices = new GpuOnlyBuffer(indexUsage, maxTris * 3 * sizeof(uint));
        if (!arch.IsSnag)
            arch.FullLeafVerts = new GpuOnlyBuffer(vertexUsage, RtMaxFullLeafCards * (_ommSupported ? 8 : 4) * RtVertexStride);

        cmd.SetComputePipeline(_treeRtEmit);
        cmd.SetStorageBuffer(0, _speciesBuffer, writable: false);
        cmd.SetStorageBuffer(1, _twigCutouts!, writable: false);
        cmd.SetStorageBuffer(2, arch.FullStemVerts, writable: true);
        cmd.SetStorageBuffer(3, arch.FullStemIndices, writable: true);
        cmd.SetStorageBuffer(4, arch.FullLeafVerts ?? _rtDummyLeafVerts!, writable: true);
        cmd.PushConstants(RtEmitPush(arch) with
        {
            Flags = arch.IsSnag ? RtFlagSnag : _ommSupported ? 0u : RtFlagOpaqueLeaves,
            MaxStemVerts = (uint)maxVerts,
            MaxStemTris = (uint)maxTris,
            MaxLeafSlots = arch.IsSnag ? 0u : RtMaxFullLeafCards
        });
        cmd.Dispatch(1, 1, 1);
        if (arch.IsSnag) return;

        arch.LampLeafVerts = new GpuOnlyBuffer(vertexUsage, RtMaxFullLeafCards * 8 * RtVertexStride);
        cmd.SetStorageBuffer(4, arch.LampLeafVerts, writable: true);
        var push = RtEmitPush(arch);
        cmd.PushConstants(push with
        {
            MaxLeafSlots = RtMaxFullLeafCards, // and no room for stems, so none are written
            LeafKeep = push.LeafKeep / RtLeafKeep
        });
        cmd.Dispatch(1, 1, 1);
    }

    // The archetypes' buffers are sized for High, so Ultra traces the same trees.
    private TreeRtEmitPush RtEmitPush(RtTreeArchetype arch) => new()
    {
        Species = arch.Species,
        Seed = arch.Seed,
        StandCoverage = 0.55f,
        StemSides = MathF.Min(1f, TreeDetail.High.PixelsPerTri / _rtDetail.PixelsPerTri),
        MinTwigRadius = 0.015f * MathF.Max(1f, _rtDetail.MinBarkRadiusPx / TreeDetail.High.MinBarkRadiusPx),
        // The drawn trees' leaf falloff (tree_level0), next to High's at the same distance.
        // A third of the drawn trees' cards, each larger, is enough for bounces.
        LeafKeep = RtLeafKeep * MathF.Min(1f, MathF.Pow(_rtDetail.LeafStartDist / TreeDetail.High.LeafStartDist, 1.15f))
    };

    private static float ArchetypeTrunkLength(TreeSpecies sp, uint seed)
    {
        var rng = HashU32(seed ^ 0xA511E9B3u);
        return sp.Height + Vary(ref rng, sp.HeightV);
    }

    private static float Vary(ref uint rng, float spread)
    {
        rng = HashU32(unchecked(rng + 0x9E3779B9u));
        var u = (rng & 0x00FFFFFFu) * (1f / 16777216f);
        return (u * 2f - 1f) * spread;
    }

    private static uint HashU32(uint v)
    {
        var state = unchecked(v * 747796405u + 2891336453u);
        var word = unchecked(((state >> (int)((state >> 28) + 4)) ^ state) * 277803737u);
        return (word >> 22) ^ word;
    }
    internal TreeHandoffUniforms Handoff => new()
    {
        ResidentCoverage = new Vector4((_streamCenter.X + 0.5f) * World.ChunkSize,
            (_streamCenter.Y + 0.5f) * World.ChunkSize, _completeStreamRadius, StreamFadeWidth),
        FirstChunk = _streamCenter - new Vector2i(StreamRadiusChunks),
        ActiveSide = _handoffClock - _lastStreamUpload < 1f ? StreamSide : 0u,
        Clock = _handoffClock
    };

    public void WarmPipelines(in PipelineWarmer3D warmer)
    {
        warmer.Compute(_treeRtEmit);
        if (warmer.VisBuffer && VisBuffer) _stemVisCompute.Warm(warmer);
        else warmer.Forward(_stemForward);
        warmer.Forward(_leafForward);
        warmer.Forward(_shrubForward);
    }

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        PrepareOcclusionStats(cmd);
        _handoffClock = ctx.Time / StreamCrossfadeSeconds;
        var barkRev = _world.Level is { } lvl ? lvl.TreeBarkRevision + lvl.MaterialRevision : 0L;
        if (barkRev != _uploadedBarkRevision)
        {
            UploadSpecies();
            _twigAtlasReady = false;
            _uploadedBarkRevision = barkRev;
        }
        UpdateStreamingWindow(ctx.Camera.Position.Xz);

        if (_treeCount == 0)
        {
            _hasGenerated = false;
            return;
        }
        if (!_twigAtlasReady || Seasons.CircularDistance(_world.Season, _bakedTwigSeason) >= 0.03f)
            BakeTwigAtlas(cmd, _world.Season);
        _bark.Bake(cmd);
        if (ctx.LightShadowMaps) PrepareLightShadowCasters(cmd);
        TryReadStats();

        var cascades = ctx.CascadeViewProjections.Span;
        var cameraPosNear = new Vector4(ctx.Camera.Position, ctx.Camera.NearPlane);
        var handoff = Handoff;
        var season = _world.Season;
        var features = _world.Vegetation;
        var detail = _world.TreeDetail;

        // Without the upscaler's jitter, which would regenerate every tree each frame under a still camera.
        var key = new TreeGenKey(
            ctx.ViewProjectionNoJitter,
            cascades[0],
            cascades[1],
            cascades[2],
            cascades[3],
            cameraPosNear,
            ctx.ScreenProj,
            (uint)_treeCount,
            _streamGeneration,
            handoff.ActiveSide,
            features,
            detail,
            BitConverter.SingleToInt32Bits(season));

        // Reuse the persistent GPU stem/leaf/indirect buffers whenever every generation input is unchanged
        // and no streaming chunk crossfade is active (wind sway is evaluated continuously in draw shaders).
        if (_hasGenerated && handoff.ActiveSide == 0u && key == _lastGenKey)
            return;

        // With simple shading a moving camera gets new trees every other frame, unless it jumps. They reach a little past
        // the picture's sides, for the frame that keeps them.
        var viewProjection = ctx.ViewProjectionNoJitter;
        if (ctx.SimpleShading)
        {
            viewProjection *= Matrix4.CreateScale(0.9f, 0.9f, 1f);
            var isSame = _hasGenerated && (key.TreeCount, key.StreamGeneration, key.Features, key.Detail, key.SeasonBits)
                == (_lastGenKey.TreeCount, _lastGenKey.StreamGeneration, _lastGenKey.Features, _lastGenKey.Detail, _lastGenKey.SeasonBits);
            var isNear = (_lastGenKey.CameraPosNear - cameraPosNear).LengthSquared < 0.5f * 0.5f
                         && Vector3.Dot(_lastGenForward, ctx.Camera.Front) > 0.997f;
            if (isSame && isNear && !_keptTrees)
            {
                _keptTrees = true;
                return;
            }
            _keptTrees = false;
        }
        _lastGenForward = ctx.Camera.Front;

        _hasGenerated = true;
        _lastGenKey = key;

        var gen = new TreeGenUniforms
        {
            CameraVP = viewProjection,
            CascadeVP0 = cascades[0],
            CascadeVP1 = cascades[1],
            CascadeVP2 = cascades[2],
            CascadeVP3 = cascades[3],
            CameraPosNear = cameraPosNear,
            ScreenProj = ctx.ScreenProj,
            LodParams = new Vector4(detail.MinBarkRadiusPx, detail.LeafStartDist, detail.LeafMinKeep, LeafFadeBand),
            TreeCount = (uint)_treeCount,
            MaxLevel1 = MaxLevel1Stems,
            MaxLevel2 = MaxLevel2Stems,
            MaxSegments = MaxStemSegments,
            MaxLeaves = MaxLeaves,
            Features = features,
            Season = season,
            Handoff = handoff,
            Receivers = ctx.ShadowReceivers
        };

        cmd.FillBuffer(_counters, 0, CountersBytes, 0);

        cmd.SetComputePipeline(_level0);
        cmd.PushUniforms(1, in gen);
        cmd.SetStorageBuffer(2, _speciesBuffer, writable: false);
        cmd.SetStorageBuffer(3, _treesBuffer, writable: false);
        cmd.SetStorageBuffer(4, _level1Stems, writable: true);
        cmd.SetStorageBuffer(5, _segments, writable: true);
        cmd.SetStorageBuffer(7, _counters, writable: true);
        cmd.SetStorageBuffer(11, TreeArrivals, writable: false);
        cmd.Dispatch((_treeCount + 63) / 64);

        cmd.SetComputePipeline(_finalize);
        cmd.PushUniforms(1, in gen);
        cmd.SetStorageBuffer(7, _counters, writable: true);
        cmd.PushConstants(new TreeFinalizePush { Mode = 1u, NoTask = _taskShaders ? 0u : 1u });
        cmd.Dispatch(1);

        cmd.SetComputePipeline(_levelN);
        cmd.PushUniforms(1, in gen);
        cmd.SetStorageBuffer(2, _speciesBuffer, writable: false);
        cmd.SetStorageBuffer(3, _level1Stems, writable: false);
        cmd.SetStorageBuffer(4, _level2Stems, writable: true);
        cmd.SetStorageBuffer(5, _segments, writable: true);
        cmd.SetStorageBuffer(6, _leaves, writable: true);
        cmd.SetStorageBuffer(7, _counters, writable: true);
        cmd.PushConstants(1u);
        cmd.DispatchIndirect(_counters, L1IndirectOffset);

        cmd.SetComputePipeline(_finalize);
        cmd.PushUniforms(1, in gen);
        cmd.SetStorageBuffer(7, _counters, writable: true);
        cmd.PushConstants(new TreeFinalizePush { Mode = 2u, NoTask = _taskShaders ? 0u : 1u });
        cmd.Dispatch(1);

        cmd.SetComputePipeline(_levelN);
        cmd.PushUniforms(1, in gen);
        cmd.SetStorageBuffer(2, _speciesBuffer, writable: false);
        cmd.SetStorageBuffer(3, _level2Stems, writable: false);
        cmd.SetStorageBuffer(4, _level1Stems, writable: true);
        cmd.SetStorageBuffer(5, _segments, writable: true);
        cmd.SetStorageBuffer(6, _leaves, writable: true);
        cmd.SetStorageBuffer(7, _counters, writable: true);
        cmd.PushConstants(2u);
        cmd.DispatchIndirect(_counters, L2IndirectOffset);

        cmd.SetComputePipeline(_finalize);
        cmd.PushUniforms(1, in gen);
        cmd.SetStorageBuffer(7, _counters, writable: true);
        cmd.PushConstants(new TreeFinalizePush { Mode = 3u, NoTask = _taskShaders ? 0u : 1u });
        cmd.Dispatch(1);
        ListDrawn(cmd, ctx.Camera.Position);

        var readbackSlot = _statsWriteSlot % _statsReadback.Length;
        _statsWriteSlot++;
        cmd.CopyToReadback(_counters, 0, _statsReadback[readbackSlot], CountersBytes);
        _statsSlotPending[readbackSlot] = true;
    }

    private static Vector2i CameraChunk(Vector2 camXZ) => new(
        (int)MathF.Floor(camXZ.X / World.ChunkSize),
        (int)MathF.Floor(camXZ.Y / World.ChunkSize));

    private static GPUTexture CreateTwigAtlas() => new()
    {
        Width = TwigAtlasSize,
        Height = TwigAtlasSize,
        MipLevels = TwigAtlasMipLevels,
        Format = TextureFormat.Rgba16Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled
    };

    private void BakeTwigAtlas(ICommandList cmd, float season)
    {
        cmd.PushLabel("Procedural twig atlas");
        cmd.SetComputePipeline(_twigBake);
        cmd.SetStorageBuffer(2, _speciesBuffer, writable: false);
        cmd.SetStorageTexture(3, _twigColor);
        cmd.SetStorageTexture(4, _twigMaterial);
        cmd.PushConstants(new TwigBakePush { Season = season });
        cmd.Dispatch(TwigAtlasSize / 8, TwigAtlasSize / 8);

        cmd.SetComputePipeline(_twigMips);
        for (var mip = 1; mip < TwigAtlasMipLevels; mip++)
        {
            cmd.SetStorageTexture(3, _twigColor, mip);
            cmd.SetStorageTexture(4, _twigMaterial, mip);
            cmd.SetStorageTexture(5, _twigColor, mip - 1);
            cmd.SetStorageTexture(6, _twigMaterial, mip - 1);
            var groups = ((TwigAtlasSize >> mip) + 7) / 8;
            cmd.Dispatch(groups, groups);
        }

        cmd.PopLabel();
        _twigAtlasReady = true;
        _bakedTwigSeason = season;
    }

    private static bool Covers(Vector2i center, Vector2i camera) =>
        Math.Abs(center.X - camera.X) < 2 && Math.Abs(center.Y - camera.Y) < 2;

    private TreeStream StartStream(PlacementRequest request, Vector2i center)
    {
        var rev = _world.LevelRevision;
        var gen = _world.LevelGeneration;
        var radius = _world.NearTreeDistance;
        return new TreeStream(request, center, rev, gen, radius,
            Streaming.Run(() => GatherTreesAround(center, request, radius), request.Token));
    }

    internal void ResetForLevelSwitch()
    {
        _stream = null;
        _stagedStream = null;
        _residentRevision = -1;
        _residentGeneration = -1;
        _uploadedBarkRevision = -1;
        _hasGenerated = false;
        _shrubCount = 0;
        _treeCount = 0;
        _resident = new TreeWindow([], [], 0f);
        Array.Fill(_arrivals, -1f);
        TreeArrivals.SetData(_arrivals);
    }

    internal bool StagePlacement(PlacementRequest request, Vector2 camXZ)
    {
        if (((request.Features ^ _world.ActivePlacement.Features) & VistaFeatures.ForestEdges) == 0)
            return true;

        var center = CameraChunk(camXZ);
        if (_stagedStream is not { } staged || staged.Request != request
            || staged.Work.IsCompleted && (!staged.Work.IsCompletedSuccessfully || !Covers(staged.Center, center)))
            _stagedStream = StartStream(request, center);

        return _stagedStream.Work.IsCompletedSuccessfully;
    }

    internal void PublishPlacement(PlacementRequest request)
    {
        if (_stagedStream is { } staged && staged.Request == request)
            UploadStream(staged);
        _stagedStream = null;
        _stream = null;
    }

    private void UpdateStreamingWindow(Vector2 camXZ)
    {
        var request = _world.ActivePlacement;
        var wantedRev = _world.LevelRevision;
        var wantedGen = _world.LevelGeneration;
        if (_stream is { } stream)
        {
            if (!stream.Work.IsCompleted) return;
            if (stream.Request == request && stream.Work.IsCompletedSuccessfully
                && stream.LevelRevision == wantedRev && stream.LevelGeneration == wantedGen)
                UploadStream(stream);
            _stream = null;
        }

        var center = CameraChunk(camXZ);
        // Request the next window when the camera moves a chunk, the distance changes or any level edit/switch bumps the
        // revision.
        if (_streamCenter != center || _residentRevision != wantedRev || _residentGeneration != wantedGen
            || _residentRadius != _world.NearTreeDistance)
            _stream = StartStream(request, center);
    }

    private void UploadStream(TreeStream stream)
    {
        (_spareWindow, _resident) = (_resident, stream.Work.GetAwaiter().GetResult());
        UpdateTreeArrivals(stream.Center);
        _streamCenter = stream.Center;
        _residentRevision = stream.LevelRevision;
        _residentGeneration = stream.LevelGeneration;
        _residentRadius = stream.Radius;
        _completeStreamRadius = _resident.CompleteRadius;
        _treeCount = _resident.Trees.Count;
        _streamGeneration++;
        if (_treeCount > 0) _treesBuffer.SetData(ResidentTrees);
        UploadShrubs();
        StaticBytes = TreeSpecies.All.Length * Marshal.SizeOf<TreeSpeciesGpu>()
                    + Math.Max(1, _treeCount) * Marshal.SizeOf<TreeInstanceGpu>();
    }

    private void UpdateTreeArrivals(Vector2i center)
    {
        var offset = center - _streamCenter;
        var oldRadiusSq = _completeStreamRadius * _completeStreamRadius;
        for (var z = 0; z < StreamSide; z++)
        for (var x = 0; x < StreamSide; x++)
        {
            var oldX = x + offset.X;
            var oldZ = z + offset.Y;
            var dx = MathF.Max(0f, Math.Abs(oldX - StreamRadiusChunks) - 0.5f) * World.ChunkSize;
            var dz = MathF.Max(0f, Math.Abs(oldZ - StreamRadiusChunks) - 0.5f) * World.ChunkSize;
            // A region that was already resident keeps its progress even if the stream moves again.
            var overlap = (uint)oldX < StreamSide && (uint)oldZ < StreamSide && dx * dx + dz * dz < oldRadiusSq;
            _nextArrivals[z * StreamSide + x] = overlap ? _arrivals[oldZ * StreamSide + oldX] : _handoffClock;
        }

        (_arrivals, _nextArrivals) = (_nextArrivals, _arrivals);
        _lastStreamUpload = _handoffClock;
        TreeArrivals.SetData(_arrivals);
    }

    private TreeWindow GatherTreesAround(Vector2i centerChunk, PlacementRequest request, float radius)
    {
        var centerWorld = new Vector2((centerChunk.X + 0.5f) * World.ChunkSize, (centerChunk.Y + 0.5f) * World.ChunkSize);
        var maxDistSq = radius * radius;

        // Collect all chunks inside the circular streaming radius in parallel.
        var coords = new List<Vector2i>(StreamSide * StreamSide);
        for (var dz = -StreamRadiusChunks; dz <= StreamRadiusChunks; dz++)
        for (var dx = -StreamRadiusChunks; dx <= StreamRadiusChunks; dx++)
        {
            var cx = centerChunk.X + dx;
            var cz = centerChunk.Y + dz;
            var wx = (cx + 0.5f) * World.ChunkSize - centerWorld.X;
            var wz = (cz + 0.5f) * World.ChunkSize - centerWorld.Y;
            if (wx * wx + wz * wz > (radius + 24f) * (radius + 24f)) continue;
            coords.Add(new Vector2i(cx, cz));
        }

        var chunks = new Chunk[coords.Count];
        Parallel.For(0, coords.Count, Streaming.ParallelUntil(request.Token),
            i => chunks[i] = _world.GetChunk(coords[i], request.Features));

        var spare = Interlocked.Exchange(ref _spareWindow, null);
        var list = spare?.Trees ?? new List<TreeInstanceGpu>(4096);
        list.Clear();
        for (var c = 0; c < chunks.Length; c++)
        {
            var trees = chunks[c].Trees;
            for (var t = 0; t < trees.Count; t++)
            {
                if (list.Count >= MaxStreamedTrees) break;
                var tr = trees[t];
                var ddx = tr.Position.X - centerWorld.X;
                var ddz = tr.Position.Z - centerWorld.Y;
                if (ddx * ddx + ddz * ddz > maxDistSq) continue;

                var packedAge = (uint)Math.Clamp(MathF.Round(tr.Age * 255f), 0f, 255f);
                list.Add(new TreeInstanceGpu
                {
                    Position = tr.Position - Vector3.UnitY * _trunkSink,
                    Scale = tr.Scale,
                    Yaw = tr.Yaw,
                    SpeciesFlags = _speciesIndex[tr.Species] | (packedAge << 8) | (tr.IsSnag ? SnagBit : 0u),
                    Seed = tr.Seed,
                    StandCoverage = tr.StandCoverage
                });
            }
            if (list.Count >= MaxStreamedTrees)
            {
                // A capped upload can only replace impostors inside its fully gathered area.
                for (var i = c; i < coords.Count; i++)
                {
                    var delta = coords[i] - centerChunk;
                    var x = MathF.Max(0f, Math.Abs(delta.X) * World.ChunkSize - World.ChunkSize * 0.5f);
                    var z = MathF.Max(0f, Math.Abs(delta.Y) * World.ChunkSize - World.ChunkSize * 0.5f);
                    maxDistSq = MathF.Min(maxDistSq, x * x + z * z);
                }
                break;
            }
        }

        var shrubs = spare?.Shrubs ?? [];
        PlaceShrubs(list, shrubs);
        return new TreeWindow(list, shrubs, MathF.Sqrt(maxDistSq));
    }

    private void UploadShrubs()
    {
        _shrubCount = _resident.Shrubs.Count;
        if (_shrubCount > 0) _shrubBuffer.SetData(CollectionsMarshal.AsSpan(_resident.Shrubs));
    }

    private void PlaceShrubs(List<TreeInstanceGpu> trees, List<ShrubInstanceGpu> shrubs)
    {
        var counts = new Dictionary<Vector2i, int>();
        shrubs.Clear();
        foreach (ref readonly var tree in CollectionsMarshal.AsSpan(trees))
        {
            if (tree.StandCoverage < 0.045f) continue;
            uint hash = unchecked((tree.Seed ^ (tree.Seed >> 16)) * 0x45d9f3bu);
            var threshold = tree.StandCoverage < 0.28f ? 163
                : tree.StandCoverage <= 0.69f ? 68 : InteriorShrubThreshold;
            if ((hash & 255) >= threshold) continue;

            var chunk = CameraChunk(tree.Position.Xz);
            counts.TryGetValue(chunk, out var count);
            if (count >= MaxShrubsPerChunk) continue;

            var angle = (hash >> 16) * (MathHelper.TwoPi / 65536f);
            var separation = 1.1f + ((hash >> 8) & 255) * (1.7f / 255f);
            var xz = tree.Position.Xz + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * separation;
            if (_world.IsOutsideVoid(xz.X, xz.Y)) continue;
            if (_world.NormalAt(xz.X, xz.Y).Y < 0.79f) continue;

            shrubs.Add(new ShrubInstanceGpu { Position = new Vector3(xz.X, _world.HeightAt(xz.X, xz.Y), xz.Y), Seed = hash });
            counts[chunk] = count + 1;
        }
    }

    private Pipeline LeafDepthPipeline(in Render3DContext ctx) =>
        ctx.WritesNormalRoughness
            ? (ctx.Samples > 1 ? _leafDepth : _leafDepthSingle)
            : (ctx.Samples > 1 ? _leafDepthOnly : _leafDepthOnlySingle);

    public void DrawDepth(ICommandList cmd, in Render3DContext ctx)
    {
        DrawAll(cmd, ctx, ctx.WritesNormalRoughness ? _stemDepth : _stemDepthOnly,
            LeafDepthPipeline(ctx), NoCascade,
            occlusion: OcclusionCulling && CullsDepth(ctx) ? OcclusionEarly : OcclusionOff);
        DrawShrubs(cmd, ctx.WritesNormalRoughness ? _shrubDepth : _shrubDepthOnly);
    }

    public void DrawDepthLate(ICommandList cmd, in Render3DContext ctx)
    {
        if (!OcclusionCulling || !CullsDepth(ctx)) return;
        DrawAll(cmd, ctx, ctx.WritesNormalRoughness ? _stemDepth : _stemDepthOnly,
            LeafDepthPipeline(ctx), NoCascade, occlusion: OcclusionLate);
    }

    public void DrawShadow(ICommandList cmd, in Render3DContext ctx, int cascade) =>
        DrawAll(cmd, ctx, _stemShadow, _leafShadow, (uint)cascade);

    public void DrawForward(ICommandList cmd, in Render3DContext ctx)
    {
        DrawAll(cmd, ctx, _stemForward.For(ctx), _leafForward.For(ctx), NoCascade, bindHeightAtlas: true,
            occlusion: OcclusionCulling && ctx.OcclusionFinalDepth is not null ? OcclusionFinal : OcclusionOff);
        DrawShrubs(cmd, _shrubForward.For(ctx), forward: true);
    }

    /// <summary>Whether the visibility buffer takes the stems, for tests and timings. The leaves and shrubs aren't in it.</summary>
    internal bool VisBuffer { get; set; } = true;

    bool ICustomGeometry3D.SupportsVisBuffer => VisBuffer;

    // In two phases, it comes last, and what is hidden behind the early depth stays so.
    public void DrawVisBuffer(ICommandList cmd, in Render3DContext ctx) =>
        DrawAll(cmd, ctx, _stemVis, null, NoCascade, occlusion: OcclusionCulling && CullsDepth(ctx) ? OcclusionFinal : OcclusionOff, finalDepth: ctx.OcclusionDepth);

    public void DrawRestDepth(ICommandList cmd, in Render3DContext ctx)
    {
        DrawAll(cmd, ctx, null, LeafDepthPipeline(ctx), NoCascade);
        DrawShrubs(cmd, ctx.WritesNormalRoughness ? _shrubDepth : _shrubDepthOnly);
    }

    public void DrawRestForward(ICommandList cmd, in Render3DContext ctx)
    {
        DrawAll(cmd, ctx, null, _leafForward.For(ctx), NoCascade, bindHeightAtlas: true,
            occlusion: OcclusionCulling && ctx.OcclusionFinalDepth is not null ? OcclusionFinal : OcclusionOff);
        DrawShrubs(cmd, _shrubForward.For(ctx), forward: true);
    }

    public void EmitVisNormals(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels) => DispatchVis(cmd, ctx, pixels, emit: true);

    public void ShadeVisBuffer(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels) => DispatchVis(cmd, ctx, pixels, emit: false);

    private void DispatchVis(ICommandList cmd, in Render3DContext ctx, in VisBufferContext pixels, bool emit)
    {
        if (_treeCount == 0) return;
        var drawUniforms = DrawUniforms(ctx, NoCascade);
        var multisampled = pixels.EdgeWorklist is not null;
        for (var edges = 0; edges < (multisampled ? 2 : 1); edges++)
        {
            cmd.SetComputePipeline(_stemVisCompute.Get(emit, multisampled, edges == 1, ctx.Scene.Probes.Count > 0));
            cmd.SetStorageBuffer(10, _speciesBuffer, writable: false);
            cmd.SetStorageBuffer(11, _segments, writable: false);
            cmd.PushUniforms(13, in drawUniforms);
            if (!emit)
            {
                cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
                cmd.SetStorageBuffer(LevelGpu.MaterialTableBinding, _terrain.LevelGpu.MaterialBuffer, writable: false);
            }
            _bark.Bind(cmd, shaded: !emit);
            cmd.SetStorageTexture(15, (emit ? pixels.NormalRoughness : pixels.Color)!);
            cmd.SetStorageTexture(21, pixels.Velocity);
            cmd.SetTexture(28, pixels.Ids, Sampler.NearestClamp);
            cmd.SetStorageBuffer(29, edges == 1 ? pixels.EdgeWorklist! : pixels.Worklist, writable: false);
            cmd.SetStorageBuffer(30, pixels.Dispatches, writable: false);
            if (multisampled && emit) cmd.SetStorageTexture(31, pixels.DominantDepth!);
            else if (multisampled) cmd.SetStorageBuffer(31, pixels.EdgePool!, writable: true);
            cmd.PushConstants(ctx.ViewProjection);
            pixels.Dispatch(cmd, VisKind.TreeStem, edges == 1);
        }
    }

    // Reads back last frame's occlusion counts and clears them for this frame's passes.
    private void PrepareOcclusionStats(ICommandList cmd)
    {
        Span<byte> bytes = stackalloc byte[OcclusionStatsBytes];
        for (var i = 0; i < _occlusionReadback.Length; i++)
        {
            if (!_occlusionSlotPending[i]) continue;
            if (!_occlusionReadback[i].TryRead(bytes, out var readyFrame)) continue;
            _occlusionSlotPending[i] = false;
            if (readyFrame < _lastOcclusionReadFrame) continue;
            _lastOcclusionReadFrame = readyFrame;
            var w = MemoryMarshal.Cast<byte, uint>(bytes);
            LastOcclusionStats = new TreeOcclusionStats(w[0], w[1], w[2], w[3], w[4], w[5], w[6], w[7], w[8], w[9], w[10], w[11]);
        }

        // Last frame's buffer holds its counts, except on the first frame.
        if (!_occlusionStatsDirty)
        {
            var slot = _occlusionWriteSlot++ % _occlusionReadback.Length;
            cmd.CopyToReadback(_occlusionStats[_occlusionStatsFrame & 1], 0, _occlusionReadback[slot], OcclusionStatsBytes);
            _occlusionSlotPending[slot] = true;
        }
        _occlusionStatsDirty = false;
        _occlusionStatsFrame++;
        cmd.FillBuffer(_occlusionStats[_occlusionStatsFrame & 1], 0, OcclusionStatsBytes, 0);

        // An empty late list: zero records, but one group in each dimension. An indirect task dispatch of zero
        // groups hangs the GPU on RADV, and the task shader's own count check leaves the extra group idle.
        cmd.FillBuffer(_lateList, 0, LateListHeader * sizeof(uint), 0);
        cmd.FillBuffer(_lateList, LateStemArgsOffset, 3 * sizeof(uint), 1);
        cmd.FillBuffer(_lateList, LateLeafArgsOffset, 3 * sizeof(uint), 1);
    }

    private void DrawShrubs(ICommandList cmd, Pipeline pipeline, bool forward = false)
    {
        if (ShrubCount == 0) return;
        var shrubUniforms = new ShrubDrawUniforms
        {
            Seed = _world.Seed,
            Features = _world.FrameFeatures,
            Season = _world.Season
        };
        cmd.SetPipeline(pipeline);
        cmd.SetStorageBuffer(10, _shrubBuffer, writable: false);
        cmd.PushUniforms(11, in shrubUniforms);
        if (forward)
        {
            cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
            cmd.SetTexture(19, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        }
        _terrain.Groups.Shrub.Draw(cmd, _shrubCount);
    }

    /// <summary>The wind that TreeWindSway in tree_common.slang takes.</summary>
    private (Vector4 AxisAmp, Vector4 PhaseTime) Sway(float time)
    {
        var windParams = _wind.CurrentParams;
        var windDir = windParams.GlobalWindDir;
        var windSpeed = windDir.Length;
        if (WindStrength <= 1e-5f || windSpeed <= 1e-5f) return default;
        var invSpeed = 1f / windSpeed;
        var baseAmp = WindStrength * MathF.Min(windSpeed * 0.38f, 2.2f) * (0.55f + 0.65f * windParams.GustStrength);
        return (new Vector4(windDir.X * invSpeed, windDir.Y * invSpeed, baseAmp * 0.18f, baseAmp * 0.035f),
            new Vector4(time * (1.35f + windSpeed * 0.55f), time * (3.6f + windSpeed * 0.6f), 0f, 0f));
    }

    /// <summary>
    ///     How far a traced tree leans along x and z per meter of height, so that its top is where TreeWindSway in
    ///     tree_common.slang draws it.
    /// </summary>
    /// ponytail: a straight lean, though the drawn trunk bends, so half-way up it is off by a quarter of the top's sway. If
    /// trees sway by meters, refit a BLAS per tree near the lamps instead.
    internal static Vector2 SwayLean(Vector2 basePosition, float height, Vector4 windAxisAmp, float phase)
    {
        var axis = windAxisAmp.Xy;
        var perp = new Vector2(-axis.Y, axis.X);
        var (s, c) = MathF.SinCos(Vector2.Dot(basePosition, axis) * 0.22f - phase + Vector2.Dot(basePosition, perp) * 0.11f);
        var h = MathF.Min(height, 28f);
        return (axis * (0.35f + 0.65f * s) + perp * (c * 0.22f)) * (windAxisAmp.Z * h * h / (18f * 18f) / MathF.Max(height, 1e-4f));
    }

    private TreeDrawUniforms DrawUniforms(in Render3DContext ctx, uint cascade)
    {
        Vector4 windAxisAmp = Vector4.Zero;
        Vector4 windPhaseTime = Vector4.Zero;
        // Camera pass and near/mid shadow cascades (0..2, 0..55 m) evaluate draw-time wind sway;
        // far cascade 3 (55..130 m, ~13 cm/texel) skips sub-texel sway to keep far shadow cost flat.
        if (cascade == NoCascade || cascade < 3u)
        {
            (windAxisAmp, windPhaseTime) = Sway(ctx.Time);
            // Enable 2 cm leaf-tip flutter for the camera pass; shadows keep macro crown sway while skipping sub-texel flutter.
            if (cascade != NoCascade) windAxisAmp.W = 0f;
        }

        // Last frame's camera-pass phases ride in zw, so the forward shaders can sway a second time for motion vectors.
        // ponytail: last frame's sway axis and amplitude are taken as this frame's; gusts change them slowly.
        // Shadow cascades may skip sway, so only the camera passes track it.
        if (cascade == NoCascade && ctx.Time != _swayTime)
        {
            _prevSwayPhase = float.IsNaN(_swayTime) ? windPhaseTime.Xy : _swayPhase;
            _swayPhase = windPhaseTime.Xy;
            _swayTime = ctx.Time;
        }
        windPhaseTime.Zw = _prevSwayPhase;

        return new TreeDrawUniforms
        {
            PixelsPerTri = _world.TreeDetail.PixelsPerTri,
            Features = _world.Vegetation,
            MaxSegments = MaxStemSegments,
            MaxLeaves = MaxLeaves,
            TerrainSeed = _world.Seed,
            Samples = cascade == NoCascade ? (uint)ctx.Samples : 1u,
            Season = _world.Season,
            WindAxisAmp = windAxisAmp,
            WindPhaseTime = windPhaseTime
        };
    }

    // Leaves out the stems or the leaves without a pipeline for them. finalDepth takes the place of the finished depth's pyramid.
    private void DrawAll(ICommandList cmd, in Render3DContext ctx, Pipeline? stemPipeline, Pipeline? leafPipeline, uint cascade,
        bool bindHeightAtlas = false, uint occlusion = OcclusionOff, GPUTexture? finalDepth = null)
    {
        if (_treeCount == 0) return;

        var drawUniforms = DrawUniforms(ctx, cascade);
        drawUniforms.OcclusionPhase = occlusion;
        // The early cull tests last frame's Hi-Z, the late and forward ones this frame's, all of them the frozen
        // history while it's frozen.
        GPUTexture? hiz = null;
        var hizViewProj = ctx.ViewProjection;
        if (occlusion == OcclusionEarly || (occlusion != OcclusionOff && ctx.OcclusionFrozen))
        {
            hiz = ctx.OcclusionHistory;
            hizViewProj = ctx.OcclusionHistoryViewProjection;
        }
        else if (occlusion == OcclusionLate) hiz = ctx.OcclusionDepth;
        else if (occlusion == OcclusionFinal) hiz = finalDepth ?? ctx.OcclusionFinalDepth;
        if (hiz is not null)
        {
            drawUniforms.OcclusionViewProj = hizViewProj;
            drawUniforms.OcclusionInfo = new Vector4(hiz.Width, hiz.Height, hiz.MipLevels, 0f);
        }
        var push = new DrawPush { FirstBatch = 0u, Cascade = cascade };
        var cameraPass = cascade == NoCascade;

        var groups = _terrain.Groups;

        if (stemPipeline is not null)
        {
            cmd.SetPipeline(stemPipeline);
            cmd.SetStorageBuffer(10, _speciesBuffer, writable: false);
            cmd.SetStorageBuffer(11, _segments, writable: false);
            cmd.SetStorageBuffer(12, _counters, writable: false);
            cmd.PushUniforms(13, in drawUniforms);
            if (bindHeightAtlas)
            {
                cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
                cmd.SetStorageBuffer(LevelGpu.MaterialTableBinding, _terrain.LevelGpu.MaterialBuffer, writable: false);
            }
            if (cameraPass) _bark.Bind(cmd, shaded: bindHeightAtlas);
            if (cameraPass) BindOcclusion(cmd, hiz, occlusion);
            cmd.PushConstants(in push);
            DrawRecords(cameraPass ? groups.Stem : groups.StemShadow, isLeaves: false, LateStemArgsOffset, StemIndirectOffset);
        }
        if (leafPipeline is null) return;

        cmd.SetPipeline(leafPipeline);
        cmd.SetStorageBuffer(11, _leaves, writable: false);
        cmd.SetStorageBuffer(12, _counters, writable: false);
        cmd.PushUniforms(13, in drawUniforms);
        if (bindHeightAtlas) cmd.SetTexture(16, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(17, _twigColor, cascade == NoCascade ? Sampler.AnisotropicRepeat : Sampler.LinearMipmapClamp);
        if (bindHeightAtlas) cmd.SetTexture(18, _twigMaterial, Sampler.AnisotropicRepeat);
        if (cameraPass) BindOcclusion(cmd, hiz, occlusion);
        cmd.PushConstants(in push);
        DrawRecords(groups.Leaves, isLeaves: true, LateLeafArgsOffset, LeafIndirectOffset);

        void DrawRecords(GroupShape shape, bool isLeaves, int lateOffset, int offset)
        {
            if (_drawnArgs is not null)
            {
                cmd.SetStorageBuffer(14, _drawn!, writable: false);
                cmd.SetStorageBuffer(15, _drawnArgs, writable: false);
                shape.DrawInstances(cmd, _drawnArgs, DrawnArgsOffset(cameraPass ? 0 : (int)cascade + 1, isLeaves));
            }
            else if (occlusion == OcclusionLate) cmd.DrawMeshTasksIndirect(_lateList, lateOffset);
            else cmd.DrawMeshTasksIndirect(_counters, offset);
        }
    }

    // Lists what each view draws, for the instances that stand in for mesh groups.
    private void ListDrawn(ICommandList cmd, Vector3 camera)
    {
        if (_drawnArgs is null) return;
        var groups = _terrain.Groups;
        cmd.FillBuffer(_drawnArgs, 0, DrawnArgsBytes, 0);
        for (var view = 0; view < DrawnViews; view++)
        {
            cmd.FillBuffer(_drawnArgs, DrawnArgsOffset(view, isLeaves: false), sizeof(uint), (uint)(view == 0 ? groups.Stem : groups.StemShadow).IndexCount);
            cmd.FillBuffer(_drawnArgs, DrawnArgsOffset(view, isLeaves: true), sizeof(uint), (uint)groups.Leaves.IndexCount);
        }
        List(_listStems!, _segments, StemIndirectOffset);
        List(_listLeaves!, _leaves, LeafIndirectOffset);

        void List(ComputePipeline pipeline, GpuBuffer records, int groupsOffset)
        {
            cmd.SetComputePipeline(pipeline);
            cmd.SetStorageBuffer(11, records, writable: false);
            cmd.SetStorageBuffer(12, _counters, writable: false);
            cmd.SetStorageBuffer(14, _drawn!, writable: true);
            cmd.SetStorageBuffer(15, _drawnArgs, writable: true);
            cmd.PushConstants(new DrawnListPush { Camera = new Vector4(camera, 0f), MaxSegments = MaxStemSegments, MaxLeaves = MaxLeaves });
            cmd.DispatchIndirect(_counters, groupsOffset);
        }
    }

    private static int DrawnArgsOffset(int view, bool isLeaves) => (view * 2 + (isLeaves ? 1 : 0)) * 5 * sizeof(uint);

    // The camera passes' shaders read these bindings; a pass that tests nothing gets a stand-in texture.
    private void BindOcclusion(ICommandList cmd, GPUTexture? hiz, uint occlusion)
    {
        if (hiz is not null) cmd.SetTexture(24, hiz, Sampler.MinReduction);
        else cmd.SetTexture(24, _twigColor, Sampler.NearestClamp);
        cmd.SetStorageBuffer(25, _occlusionStats[_occlusionStatsFrame & 1], writable: occlusion != OcclusionOff);
        cmd.SetStorageBuffer(26, _lateList, writable: occlusion == OcclusionEarly);
    }

    private Vector3 ResolveBarkColor(int speciesIndex, Vector3 fallback)
    {
        var lvl = _world.Level;
        if (lvl is null || (uint)speciesIndex >= 3u) return fallback;
        var matId = lvl.TreeBark[speciesIndex];
        return lvl.Materials[matId] is { } mat ? mat.High : fallback;
    }

    private void UploadSpecies()
    {
        var lvl = _world.Level;
        var data = new TreeSpeciesGpu[TreeSpecies.All.Length];
        for (var i = 0; i < TreeSpecies.All.Length; i++)
        {
            var s = TreeSpecies.All[i];
            var barkId = lvl is not null && i < 3 ? lvl.TreeBark[i] : (byte)(SurfaceMaterialTable.BuiltInOakBark + i);
            var barkMat = lvl?.Materials[barkId];
            var barkVariant = barkMat is not null
                ? barkMat.Variant switch
                {
                    SurfaceMaterialVariant.PaperyBark => 1u,
                    SurfaceMaterialVariant.PlatedBark => 2u,
                    _ => 0u
                }
                : (uint)i;
            var barkColor = barkMat is not null && barkId >= SurfaceMaterialTable.FirstCustomId
                ? new Vector4(barkMat.High, barkMat.Roughness)
                : new Vector4(s.BarkColor, 0.9f);
            var barkSettings = barkMat is not null && barkId >= SurfaceMaterialTable.FirstCustomId
                ? barkMat.Settings
                : s.BarkMaterial;

            data[i] = new TreeSpeciesGpu
            {
                Shape = (uint)s.Shape,
                Height = s.Height,
                HeightV = s.HeightV,
                BaseSize = s.BaseSize,
                Ratio = s.Ratio,
                RatioPower = s.RatioPower,
                AttractionUp = s.AttractionUp,
                LevelCount = (uint)s.Levels.Length,
                Leaves = (uint)s.Leaves,
                LeafLength = s.LeafLength,
                LeafWidth = s.LeafWidth,
                SeasonOffset = s.SeasonOffset,
                BarkColor = barkColor,
                LeafColor = new Vector4(s.LeafColor, 0.78f),
                BarkMaterial = barkSettings,
                BarkMaterialId = barkId,
                BarkVariant = barkVariant,
                Level0 = ConvertLevel(s.Levels[0]),
                Level1 = s.Levels.Length > 1 ? ConvertLevel(s.Levels[1]) : default,
                Level2 = s.Levels.Length > 2 ? ConvertLevel(s.Levels[2]) : default
            };
        }
        _speciesBuffer.SetData(data);
    }

    private static StemLevelGpu ConvertLevel(StemLevel l) => new()
    {
        Length = l.Length,
        LengthV = l.LengthV,
        Taper = l.Taper,
        Segments = (uint)l.Segments,
        Curve = MathHelper.DegreesToRadians(l.Curve),
        CurveV = MathHelper.DegreesToRadians(l.CurveV),
        Branches = (uint)l.Branches,
        DownAngle = MathHelper.DegreesToRadians(l.DownAngle),
        DownAngleV = MathHelper.DegreesToRadians(l.DownAngleV),
        Rotate = MathHelper.DegreesToRadians(l.Rotate),
        RotateV = MathHelper.DegreesToRadians(l.RotateV),
        Sides = (uint)l.Sides
    };

    private void TryReadStats()
    {
        Span<byte> bytes = stackalloc byte[CountersBytes];
        for (var i = 0; i < _statsReadback.Length; i++)
        {
            if (!_statsSlotPending[i]) continue;
            if (!_statsReadback[i].TryRead(bytes, out var readyFrame)) continue;
            _statsSlotPending[i] = false;
            if (readyFrame < _lastReadStatsFrame) continue;
            _lastReadStatsFrame = readyFrame;
            var words = MemoryMarshal.Cast<byte, uint>(bytes);
            LastStats = new GpuTreeStats(
                VisibleTrees: words[16],
                Level1Stems: words[0],
                Level2Stems: words[1],
                StemSegments: words[2],
                Leaves: words[3],
                OverflowFlags: words[17],
                StreamedTrees: _treeCount,
                FarCascadeCasters: words[18]);
            LastReceiverCulled = words[19];
        }
    }

    public void Dispose()
    {
        _drawn?.Dispose();
        _drawnArgs?.Dispose();
        _speciesBuffer.Dispose();
        _treesBuffer.Dispose();
        TreeArrivals.Dispose();
        _shrubBuffer.Dispose();
        _level1Stems.Dispose();
        _level2Stems.Dispose();
        _segments.Dispose();
        _leaves.Dispose();
        _counters.Dispose();
        foreach (var b in _occlusionStats) b.Dispose();
        _lateList.Dispose();
        foreach (var rb in _occlusionReadback) rb.Dispose();
        _bark.Dispose();
        _twigColor.Dispose();
        _twigMaterial.Dispose();
        foreach (var rb in _statsReadback) rb.Dispose();
        _twigCutouts?.Dispose();
        _rtDummyLeafVerts?.Dispose();
        _rtFullLeafIndices?.Dispose();
        _rtLampLeafIndices?.Dispose();
        _rtCoarseLeafIndices?.Dispose();
        if (_rtArchetypes is not null)
        {
            foreach (var arch in _rtArchetypes)
                arch.Dispose();
        }
    }
}
