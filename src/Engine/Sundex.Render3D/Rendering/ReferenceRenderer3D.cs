using OpenTK.Mathematics;
using Serilog;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;

namespace Sundex.Render3D;

/// <summary>The curves <see cref="ReferenceRenderer3D" /> can tonemap with.</summary>
public enum Tonemapper : uint
{
    /// <summary>Krzysztof Narkowicz's fit of the ACES filmic curve.</summary>
    Aces,

    /// <summary>Troy Sobotka's AgX view, which bleaches bright saturated light towards white.</summary>
    AgX,

    /// <summary>AgX with its Punchy look: more contrast and saturation.</summary>
    AgXPunchy,

    /// <summary>Tomasz Stachowiak's Tony McMapface, which compresses brightness and keeps hues, without adding contrast.</summary>
    TonyMcMapface
}

/// <summary>What the lit shaders output: the shaded frame, or one of the surface terms for debugging.</summary>
public enum ShadingView : uint
{
    Lit,
    Albedo,
    Normals,
    Roughness,

    /// <summary>The surface tinted by the shadow cascade it reads: red, green, blue, yellow, and grey past them.</summary>
    ShadowCascades
}

/// <summary>
///     A GPU-driven clustered forward renderer. Each frame: two-phase occlusion culling around a depth prepass and
///     a Hi-Z pyramid, light clustering and particle simulation (on the async compute queue when asked), four
///     shadow cascades, metallic-roughness shading into HDR color and velocity, sky, transparency and particles,
///     dual Kawase bloom, and ACES or AgX tonemapping. Geometry draws through task and mesh shaders when the device
///     has them, otherwise through indirect-count draws with vertex pulling.
/// </summary>
public sealed partial class ReferenceRenderer3D : IDisposable
{
    private const uint NoCascade = uint.MaxValue;
    private const int BloomLevels = 5;
    private const float BloomOffset = 1.5f;

    private readonly IGraphicsDevice _device;
    private readonly Render3DShaders _shaders;
    private readonly CullingPipeline3D _culling;
    private readonly ShadowCascades _cascades = new();
    private readonly AtmosphereSystem _atmosphere;
    private NightSky? _nightSky;
    private readonly bool _rtSupported;
    private readonly RtSceneManager? _rtScene;
    private readonly RtRadianceCache? _rtCache;
    private RtFinalGather? _rtFinalGather;
    private readonly ComputePipeline? _rtDebug;
    private readonly ComputePipeline? _rtPathTracer;
    private RtGiQuality _rtGiQuality;
    private bool _rtUseShadowMapForBounceSun = true;
    private bool _rtUseShadowMapExplicit;
    private GPUTexture? _rtPathAccum;
    private uint _rtPathFrameCount;
    private Matrix4 _rtPathLastVP;
    private Vector3 _rtPathLastSunDir;
    private int _rtPathLastRecordCount;
    private long _rtPathLastOpaqueChangeVersion = -1;
    private long _rtPathLastTransparentChangeVersion = -1;
    private int _rtPathLastLightCount;
    private uint _rtPathLastMacroShadowTexture;
    private Matrix4 _unjitteredVP = Matrix4.Identity;
    private Matrix4 _unjitteredInvViewProj = Matrix4.Identity;
    private readonly RenderGraph _graph = new();
    private readonly Pipeline[] _depth = new Pipeline[2];
    private readonly Pipeline[] _depthNormal = new Pipeline[2];
    private readonly Pipeline[] _shadow = new Pipeline[2];
    private readonly LitPipeline[] _forward = new LitPipeline[2];
    private readonly LitPipeline _transparent;
    private readonly Pipeline _sky;
    private readonly Pipeline _particles;
    private readonly Pipeline _bloomPrefilter;
    private readonly Pipeline _kawase;
    private readonly Pipeline _tonemap;
    private GPUTexture? _tonyMcMapfaceLut;
    private readonly ComputePipeline _cluster;
    private readonly ComputePipeline _clusterDepthBounds;
    private readonly ComputePipeline _skinning;
    private readonly ComputePipeline _particleSim;
    private readonly GpuBuffer<SkinMatrix3x4> _jointPaletteBuffer =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly List<SkinMatrix3x4> _jointPaletteScratch = [];
    private readonly List<(SkinnedInstanceEntry Entry, uint JointOffset)> _skinningDispatches = [];
    private ComputePipeline? _msaaResolve;
    private ComputePipeline? _depthCopy;
    private readonly GpuBuffer<float> _quadPositions = new(BufferUsage.Vertex);
    private readonly GpuBuffer<int> _quadIndices = new(BufferUsage.Index);

    // This frame's inputs, read by the pass callbacks.
    private Scene3DData _scene = null!;
    private FrameData _frameData;
    private Render3DContext _customContext;
    private CullingPipeline3D.CullData _cullCamera;
    private readonly CullingPipeline3D.CullData[] _cullCascades = new CullingPipeline3D.CullData[ShadowCascades.CascadeCount];
    private Matrix4 _viewProj;
    private Matrix4 _invViewProj;
    private Matrix4 _clipToWorldDirection;
    private Matrix4 _view;
    private Vector4 _proj;
    private Vector3 _cameraRight;
    private Vector3 _cameraUp;
    private GPUTexture? _target;
    private float _dt;
    private float _rtDt = 1f / 60f; // _dt without its jumps, for how fast ray-traced light adapts
    private bool _hasOpaqueGeometry;
    private bool _hasTransparentGeometry;
    private bool _needsSceneColor;
    private bool _needsSceneDepth;
    private int _customPostProcessCount;
    private TextureHandle _hMacroShadow;
    private TextureHandle _hDepth, _hHdr, _hVelocity, _hShadow;
    // What the multisampled targets resolve into. Without MSAA they are the targets themselves.
    private TextureHandle _hHiZDepth, _hHdrResolved, _hVelocityResolved;
    private TextureHandle _hSceneDepthCopy, _hHdrPostPing, _hHdrPostPong, _hHdrShaded;
    private TextureHandle _hNormalRoughness, _hNormalRoughnessResolved, _hIndirectGi;
    private readonly TextureHandle[] _hBloom = new TextureHandle[BloomLevels];
    private BufferHandle _hClusterCounts, _hClusterIndices, _hClusterDepthBounds, _hParticles, _hPrevVisible, _hNewlyVisible, _hTransparent, _hTransparentVisible;
    private BufferHandle _hDecalClusterCounts, _hDecalClusterIndices, _hProbeClusterCounts, _hProbeClusterIndices;
    private BufferHandle _hMeshPositions, _hMeshPrevPositions, _hMeshAttributes;
    private readonly BufferHandle[] _hCascades = new BufferHandle[ShadowCascades.CascadeCount];
    private AccelerationStructureHandle _hRtTlas, _hRtLightTlas;
    private BufferHandle _hRtInstances, _hRtLightInstances, _hRtRecords;
    private BufferHandle _hRtCacheKeyLo, _hRtCacheKeyHi, _hRtCacheCells, _hRtCacheCoords, _hRtCacheLastUsed;
    private BufferHandle _hRtCacheAccumBounce, _hRtCacheMsme, _hRtCacheAccumDirect;
    private BufferHandle _hRtCacheGuides, _hRtCacheAccumGuides, _hRtCacheAccumGradients;

    private Matrix4 _prevUnjitteredVP = Matrix4.Identity;
    // With its jitter, as last frame's depth and all that was made from it were drawn. Motion vectors take the one above.
    private Matrix4 _prevViewProj = Matrix4.Identity;
    private Matrix4 _prevRelativeVP = Matrix4.Identity;
    private Matrix4 _clipToPrevClip = Matrix4.Identity;
    private Vector3 _prevCameraPosition;
    private bool _hasPrevVP;
    private int _frameIndex;
    private float _time;
    private const uint AllCascades = (1u << ShadowCascades.CascadeCount) - 1;
    // A bit per cascade to cull and render this frame: none while the sun light is off, once the map exists.
    private uint _drawnCascades = AllCascades;
    private const uint LastCascade = 1u << (ShadowCascades.CascadeCount - 1);
    // How many cascades, from the first, are drawn for one frame only. The last one is never among them.
    private int _unsharedCascades;
    private readonly int[] _cascadeSkippedFrames = new int[ShadowCascades.CascadeCount];
    private readonly Vector3[] _cascadeCenters = new Vector3[ShadowCascades.CascadeCount];
    private bool _shadowMapRendered;
    // What the last cascade was drawn with. The others are drawn again whenever any of it changes, as it is.
    private bool _cascadesCached;
    private Scene3DData? _cascadeScene;
    private long _cascadeOpaqueVersion = -1;
    private int _cascadeCustomCount;
    private int _cascadeWidth;
    private int _cascadeHeight;
    private Vector3 _cascadeSunDir;
    private (Scene3DData? Scene, int CustomCount, bool Probes, int Samples, bool ShadingRate, bool Simple, bool Upscaling, bool VisBuffer) _warmedPipelines;

    /// <param name="sharesMeshesWith">Another renderer of the same meshes, which must outlive this one, to share their ray tracing data with.</param>
    public ReferenceRenderer3D(IGraphicsDevice device, ReferenceRenderer3D? sharesMeshesWith = null)
    {
        _shaders = new Render3DShaders(device.Capabilities.SupportsTaskShaders);
        _device = device;
        _rtSupported = device.Capabilities.SupportsRayQuery && device.Capabilities.SupportsAccelerationStructure;
        if (_rtSupported)
        {
            _rtScene = new RtSceneManager(sharesMeshesWith?._rtScene);
            _rtCache = new RtRadianceCache(_shaders);
            _rtFinalGather = new RtFinalGather(_shaders);
            _rtDebug = new ComputePipeline(_shaders.RtDebug);
            _rtPathTracer = new ComputePipeline(_shaders.RtPathTracer) { FixedSubgroupSize = true };
        }
        if (SundexEnvironment.RtGi is { } rtGi) RtGiQuality = ParseRtGiQualityEnv(rtGi, _rtSupported);
        if (SundexEnvironment.RtPath is { } rtPath) RtPath = RtPathSettings.Parse(rtPath);
        if (SundexEnvironment.RtGiFinalGatherDistance is { } fgDist) RtFinalGatherMaxDistance = (float)fgDist;
        if (SundexEnvironment.RtGiFinalGatherRayMax is { } fgTMax) RtFinalGatherRayMaxDistance = (float)fgTMax;
        if (SundexEnvironment.RtGiShadowMap is { } shadowMap) RtUseShadowMapForBounceSun = shadowMap;
        if (SundexEnvironment.OpaquePipeline == "forward") OpaquePipeline = OpaquePipelineMode.ForwardPlus;
        else if (SundexEnvironment.OpaquePipeline == "visbuf") OpaquePipeline = OpaquePipelineMode.VisibilityBuffer;
        if (SundexEnvironment.Upscaler is { } upscaler) Upscaler = ParseUpscalerEnv(upscaler);
        if (SundexEnvironment.RenderScale is { } renderScale) RenderScale = (float)renderScale;
        if (SundexEnvironment.RtDebug is { } rtDebug)
        {
            RtDebugMode = rtDebug switch
            {
                "normals" or "normal" or "primarynormals" => RtDebugMode.PrimaryNormals,
                "kind" or "geometrykind" => RtDebugMode.GeometryKind,
                "pathtracer" or "referencepathtracer" => RtDebugMode.ReferencePathTracer,
                "average" or "averagedpaths" => RtDebugMode.AveragedPaths,
                _ => RtDebugMode.Off
            };
        }
        _culling = new CullingPipeline3D(_shaders, device.Capabilities.SupportsMeshShaders, device.Capabilities.SupportsTaskShaders);
        _atmosphere = new AtmosphereSystem(_shaders);
        var mask = default(ShaderConstants).With("AlphaMask", true);
        var depthOpaqueShader = _culling.MeshShaders ? _shaders.DepthOpaqueMesh : _shaders.DepthOpaque;
        var depthMaskedShader = _culling.MeshShaders ? _shaders.DepthMesh : _shaders.Depth;
        var geometryNormalShader = _culling.MeshShaders ? _shaders.DepthNormalMesh : _shaders.DepthNormal;
        var forwardShader = _culling.MeshShaders ? _shaders.ForwardMesh : _shaders.Forward;
        for (var bucket = 0; bucket < 2; bucket++)
        {
            var constants = bucket == 1 ? mask : default;
            var depthShader = bucket == 1 ? depthMaskedShader : depthOpaqueShader;
            // Alpha-tested materials are usually foliage and cloth, drawn from both sides.
            var cull = bucket == 1 ? CullMode.None : CullMode.Back;
            _depth[bucket] = new Pipeline(new PipelineDescription(depthShader, [], BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(cull),
                Constants = constants
            });
            _depthNormal[bucket] = new Pipeline(new PipelineDescription(geometryNormalShader, [], BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(cull),
                Constants = constants
            });
            _shadow[bucket] = new Pipeline(new PipelineDescription(depthShader, [], BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true),
                Constants = constants
            });
            _forward[bucket] = new LitPipeline(new PipelineDescription(forwardShader, [], BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(cull),
                Constants = constants,
                // The alpha test would cut whole groups of pixels.
                CoarseShading = bucket == 0
            });
        }

        _transparent = new LitPipeline(new PipelineDescription(_shaders.Transparent, [], BlendMode.Alpha)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual)
        });
        _sky = new Pipeline(new PipelineDescription(_shaders.Sky, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual)
        });
        _particles = new Pipeline(new PipelineDescription(_shaders.ParticleDraw, [], BlendMode.Additive)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual)
        });
        _bloomPrefilter = new Pipeline(new PipelineDescription(_shaders.BloomPrefilter, [], BlendMode.Opaque));
        _kawase = new Pipeline(new PipelineDescription(_shaders.Kawase, [new VertexBufferLayout().Push(VertexFormat.Float, 3)], BlendMode.Opaque));
        _tonemap = new Pipeline(new PipelineDescription(_shaders.Tonemap, [], BlendMode.Opaque));
        _cluster = new ComputePipeline(_shaders.Cluster);
        _clusterDepthBounds = new ComputePipeline(_shaders.ClusterDepthBounds);
        _skinning = new ComputePipeline(_shaders.Skinning);
        _particleSim = new ComputePipeline(_shaders.ParticleSim);
        _quadPositions.SetData([0f, 0f, 0f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 0f]);
        _quadIndices.SetData([0, 1, 2, 0, 2, 3]);
    }

    // Off by default until the GPU hang on the RX 9070 XT (Mesa 26.3.2) is understood. It isn't the cause: the GPU
    // hangs with this off too.
    // On, it also needs SUNDEX_ASYNC_COMPUTE. The overlap of the two queues was never run, only reasoned out and tested on
    // the CPU.
    public bool UseAsyncCompute { get; set; }

    /// <summary>For tests: the passes and order of async compute without a compute queue.</summary>
    internal bool ForceComputeOrder { get; set; }

    private bool OrdersForCompute => UseAsyncCompute || ForceComputeOrder;
    public bool UseDepthBoundedClustering { get; set; } = true;

    // Simple shading draws some geometry without a depth prepass, so the depth doesn't have everything that is lit.
    private bool ClustersByDepth => UseDepthBoundedClustering && !SimpleShading;

    /// <summary>
    ///     Gives custom geometry the depth pyramids it needs to cull itself by occlusion
    ///     (<see cref="Render3DContext.OcclusionDepth" /> and the rest).
    /// </summary>
    public CustomOcclusion CustomOcclusionCulling { get; set; }

    /// <summary>
    ///     With <see cref="CustomOcclusion.TwoPhase" />, keeps the occlusion history as it is, so what it hid stays hidden
    ///     while the camera moves.
    /// </summary>
    public bool FreezeOcclusion
    {
        get => _culling.FreezeHistory;
        set => _culling.FreezeHistory = value;
    }

    private bool _customOcclusion, _customTwoPhase;

    /// <summary>
    ///     Leaves out of the first three sun cascades the opaque and custom casters whose shadow, swept the way the
    ///     light travels, can't reach the camera's view (<see cref="Render3DContext.ShadowReceivers" />). Ray-traced GI
    ///     then reads those cascades only inside that space, and the last cascade, or a traced ray, elsewhere.
    /// </summary>
    public bool ShadowReceiverCulling { get; set; }

    /// <summary>
    ///     After the sun cascades, keeps the nearest and farthest caster depth of each 32x32 texel tile, widened over its
    ///     neighbours, so the lit shaders take one read instead of the nine-tap filter where a tile settles it: fully lit
    ///     or fully shadowed (after s&amp;box's shadow tiles, MIT). The picture doesn't change.
    /// </summary>
    public bool ShadowTiles { get; set; }

    private GPUTexture? _shadowTilesRaw, _shadowTiles;
    private TextureHandle _hShadowTiles;
    private ComputePipeline? _shadowTilesPipeline, _shadowTilesWidenPipeline;
    private int _shadowTilesIndex = -1;
    // Every cascade's tiles were built since the textures were made, and each since its cascade was drawn.
    private bool _shadowTilesReady, _buildShadowTiles;

    /// <summary>Margin around the camera's view for <see cref="ShadowReceiverCulling" />, in meters.</summary>
    public float ShadowReceiverMarginMeters { get; set; } = 1f;
    public bool UseParallelShadows { get; set; } = true;

    /// <summary>Runtime quality tier for ray-traced global illumination (overridable via <c>SUNDEX_RTGI</c>).</summary>
    public RtGiQuality RtGiQuality
    {
        get => _rtGiQuality;
        set
        {
            _rtGiQuality = value;
            if (!_rtUseShadowMapExplicit)
                _rtUseShadowMapForBounceSun = value != RtGiQuality.PathTraced;
        }
    }

    /// <summary>
    ///     Maximum distance in meters for per-pixel Final Gather before seamlessly cross-fading into the Phase 5
    ///     world-space radiance cache across <c>[0.75 * max, max]</c> (overridable via <c>SUNDEX_RTGI_FG_DIST</c>).
    /// </summary>
    public float RtFinalGatherMaxDistance { get; set; } = 32f;

    /// <summary>
    ///     Maximum ray traversal distance (<c>TMax</c>) in meters for Final Gather primary hemisphere rays
    ///     before falling back to sky miss radiance (overridable via <c>SUNDEX_RTGI_FG_TMAX</c>).
    /// </summary>
    public float RtFinalGatherRayMaxDistance { get; set; } = 180f;

    /// <inheritdoc cref="Sundex.Render3D.RtGatherMode" />
    public RtGatherMode RtGatherMode { get; set; } = RtGatherMode.Rays2;

    /// <summary>
    ///     Uses the 4-cascade shadow map for real-time RTGI bounce-hit sun visibility with automatic ray fallback
    ///     outside the cascades (overridable via <c>SUNDEX_RTGI_SHADOWMAP=0|1</c>). Defaults to <see langword="false" />
    ///     when <see cref="RtGiQuality" /> is <see cref="RtGiQuality.PathTraced" />. Reference path tracer always rays.
    /// </summary>
    public bool RtUseShadowMapForBounceSun
    {
        get => _rtUseShadowMapForBounceSun;
        set
        {
            _rtUseShadowMapForBounceSun = value;
            _rtUseShadowMapExplicit = true;
        }
    }

    /// <summary>
    ///     Bounced light takes the sun and lamp light on what it bounces off from the radiance cache instead of tracing
    ///     shadow rays for it. That is faster, and makes the shadows in bounced light as coarse as the cache's cells.
    /// </summary>
    public bool RtCacheDirectLight { get; set; } = true;

    /// <inheritdoc cref="RtRadianceCache.Gradients" />
    public bool RtCacheGradients
    {
        get => _rtCache is { Gradients: true };
        set
        {
            if (_rtCache is not null) _rtCache.Gradients = value;
        }
    }

    /// <summary>Enables building and maintaining the unified RT TLAS and radiance cache when supported by the GPU.</summary>
    public bool RtGiEnabled
    {
        get => _rtGiQuality != RtGiQuality.Off;
        set => _rtGiQuality = value
            ? (_rtGiQuality == RtGiQuality.Off ? RtGiQuality.CacheOnly : _rtGiQuality)
            : RtGiQuality.Off;
    }

    /// <summary>Optional ray-tracing debug visualization mode (overridable via <c>SUNDEX_RT_DEBUG</c>).</summary>
    public RtDebugMode RtDebugMode
    {
        get;
        set
        {
            if (field != value) _rtPathFrameCount = 0;
            field = value;
        }
    }

    /// <summary>Unified ray-tracing scene manager, or null when the device lacks RayQuery/AS support.</summary>
    public RtSceneManager? RtScene => _rtScene;

    /// <summary>Whether ray-traced lighting is off or its rays see everything there is, which takes some frames after a change.</summary>
    public bool IsRtSettled => !RtActive || _rtScene!.IsSettled;

    /// <summary>World-space spatial-hash radiance cache (Phase 5), or null when the device lacks RayQuery/AS support.</summary>
    public RtRadianceCache? RtCache => _rtCache;

    /// <summary>
    ///     Per-pixel final gather + spatiotemporal denoiser (Phase 6), or null when the device lacks RayQuery/AS support, until
    ///     <see cref="ScreenSpaceGi" /> needs the denoiser.
    /// </summary>
    public RtFinalGather? RtFinalGather => _rtFinalGather;

    public bool SupportsRayTracing => _rtSupported;
    public uint RtPathAccumulatedFrames => _rtPathFrameCount;
    private bool RtActive => _rtSupported && (_rtGiQuality != RtGiQuality.Off || RtDebugMode != RtDebugMode.Off);
    private bool RtDebugActive => _rtSupported && RtDebugMode is RtDebugMode.PrimaryNormals or RtDebugMode.GeometryKind;
    private bool RtPathTracerActive => _rtSupported && RtDebugMode == RtDebugMode.ReferencePathTracer;
    private bool RtOverridesHdr => RtDebugActive || RtPathTracerActive;
    private bool RtCacheActive => _rtSupported && _rtGiQuality != RtGiQuality.Off && !RtOverridesHdr;
    private bool RtFinalGatherActive => _rtSupported &&
        _rtGiQuality >= RtGiQuality.FinalGatherHalfRes && !RtOverridesHdr;
    private bool RtFinalGatherHalfRes => _rtGiQuality == RtGiQuality.FinalGatherHalfRes;

    private static RtGiQuality ParseRtGiQualityEnv(string value, bool rtSupported)
    {
        if (!rtSupported) return RtGiQuality.Off;
        return value.Trim().ToLowerInvariant() switch
        {
            "0" or "off" or "false" => RtGiQuality.Off,
            "1" or "true" or "cache" or "cacheonly" => RtGiQuality.CacheOnly,
            "2" or "half" or "halfres" or "finalgatherhalfres" => RtGiQuality.FinalGatherHalfRes,
            "3" or "full" or "fullres" or "finalgatherfullres" => RtGiQuality.FinalGatherFullRes,
            "4" or "path" or "pathtraced" => RtGiQuality.PathTraced,
            _ => RtGiQuality.Off
        };
    }

    /// <summary>
    ///     MSAA samples per pixel in the main view: 1, 2, 4 or 8. Shadows stay single-sampled, and an upscaler
    ///     turns MSAA off while it runs.
    /// </summary>
    public int Samples { get; set; } = 1;

    // The samples this frame renders with.
    private int MsaaSamples => Upscaling ? 1 : Samples;
    private bool Multisampled => MsaaSamples > 1;

    /// <summary>Offsets the projection by a Halton sub-pixel pattern each frame, for a temporal resolve to consume.</summary>
    public bool UseJitter { get; set; }

    /// <summary>
    ///     What the lit shaders output. Anything but <see cref="ShadingView.Lit" /> skips exposure, bloom and the
    ///     tonemap curve, so the frame shows the term itself.
    /// </summary>
    public ShadingView ShadingView { get; set; }

    /// <summary>
    ///     How finely meshes are drawn, up to 1. Below 1 they change to coarser levels of detail as if they were that much
    ///     smaller, and the smallest objects on screen are left out.
    /// </summary>
    public float MeshDetail { get; set; } = 1f;

    /// <summary>
    ///     Whether surfaces are shaded with as little work as possible: hard-edged sun shadows, flat ground materials, and no
    ///     ray-traced light. For GPUs of phones.
    /// </summary>
    public bool SimpleShading { get; set; }

    /// <summary>The curve that maps the HDR frame to the display.</summary>
    public Tonemapper Tonemapper { get; set; } = Tonemapper.Aces;

    /// <summary>
    ///     How many times brighter than white the brightest highlights get on an HDR window
    ///     (<see cref="DeviceCapabilities.HdrOutput" />). Below white the picture is the same as without HDR.
    /// </summary>
    public float HdrHeadroom { get; set; } = 4f;

    /// <summary>When true, skips exposure/bloom/tonemap/sRGB encode and writes linear HDR radiance directly to the target (for cubemap probe baking).</summary>
    public bool LinearHdrOutput { get; set; }

    public float Exposure { get; set; } = 1f;
    public float BloomIntensity { get; set; } = 0.5f;
    public float BloomThreshold { get; set; } = 1.5f;

    /// <summary>Physical sky scattering, volumetric clouds, cloud shadows, and aerial perspective settings.</summary>
    public AtmosphereSettings Atmosphere { get; } = new();

    /// <summary>
    ///     How far from the camera the sun casts cascaded shadows, in meters, up to 130. A shorter distance draws fewer
    ///     casters, and 0 turns these shadows off.
    /// </summary>
    public float SunShadowDistance
    {
        get => _cascades.Distance;
        set
        {
            _cascades.Distance = value;
            _cascadesCached = false;
        }
    }

    /// <summary>
    ///     Makes the sun's shadows sharp where they touch what casts them and softer further away. 1 is as soft as the real
    ///     sun, up to 2 is softer, and 0 gives all edges the same width. Does nothing with <see cref="SimpleShading" />.
    /// </summary>
    public float SunShadowSoftness { get; set; }

    /// <summary>
    ///     The cascades to draw this frame, a bit for each. A cascade is kept for a few frames, and drawn again sooner when
    ///     the camera moves too far from where it was drawn.
    /// </summary>
    private uint ChooseCascades(PerspectiveCamera camera, float sunIntensity, bool refresh)
    {
        var lastInterval = Math.Max(1, LastCascadeUpdateInterval);
        var rarer = SimpleShading ? RenderRates.SimpleCascadeFrames : 1;
        var middleInterval = Math.Min(RenderRates.MiddleCascadeFrames * rarer, lastInterval);
        var nearInterval = Math.Min((sunIntensity <= RenderRates.DimSunIntensity ? RenderRates.DimNearCascadeFrames : 1) * rarer, lastInterval);
        ReadOnlySpan<int> intervals = [nearInterval, nearInterval, middleInterval, lastInterval];
        _unsharedCascades = 0;
        while (_unsharedCascades < ShadowCascades.CascadeCount - 1 && intervals[_unsharedCascades] == 1) _unsharedCascades++;

        var drawn = 0u;
        for (var i = 0; i < ShadowCascades.CascadeCount; i++)
        {
            var center = camera.Position + camera.Front * (_cascades.SplitDistances[i] * 0.5f);
            var maxDrift = Math.Max(0f, LastCascadeMaxDriftMeters) * ShadowCascades.RelativeSize(i) * rarer;
            if (!refresh && (center - _cascadeCenters[i]).LengthSquared <= maxDrift * maxDrift
                         && _cascadeSkippedFrames[i] + 1 < intervals[i])
            {
                _cascadeSkippedFrames[i]++;
                continue;
            }
            drawn |= 1u << i;
            _cascadeCenters[i] = center;
            // After a frame that drew them all, they take turns.
            _cascadeSkippedFrames[i] = refresh ? intervals[i] - 1 - i % intervals[i] : 0;
        }
        return drawn;
    }

    public float LastCascadeFadeFraction { get; set; }
    public float LastCascadePlaneBiasMeters { get; set; }

    /// <summary>
    ///     Frame interval for refreshing the farthest shadow cascade (Cascade 3, 130 m) when sun direction
    ///     is steady and cascade-center displacement is within <see cref="LastCascadeMaxDriftMeters" />.
    ///     Set to 1 to render Cascade 3 every frame.
    /// </summary>
    public int LastCascadeUpdateInterval { get; set; } = 2;

    /// <summary>
    ///     Maximum allowed displacement (meters) of the Cascade 3 ortho center before forcing an immediate refresh.
    /// </summary>
    public float LastCascadeMaxDriftMeters { get; set; } = 6f;

    public float CloudShadowContrast { get; set; }
    public uint CustomLightingFeatures { get; set; }

    /// <summary>Strength multiplier for world-space macro roughness and weathering breakup on opaque surfaces (0 disables).</summary>
    public float SurfaceWeatheringStrength { get; set; } = 1f;

    /// <summary>Receives the culling statistics each frame in development builds.</summary>
    public ILogger? Logger { get; set; }

    public bool UsesMeshShaders => _culling.MeshShaders;
    public GPUTexture? LastVelocityTexture { get; private set; }

    /// <summary>The most recent culling statistics the GPU has finished; they trail the frame by the frames in flight.</summary>
    public CullingStats LastCullingStats => _culling.LastStats;

    /// <summary>
    ///     Renders the scene into <paramref name="target" />, or into the frame's swapchain image when it's null.
    ///     <paramref name="width" /> and <paramref name="height" /> are the output size; the scene renders at
    ///     <see cref="RenderScale" /> of it.
    /// </summary>
    public void RenderFrame(ICommandList commands, Scene3DData scene, PerspectiveCamera camera, int width, int height,
        float dt = 1f / 60f, GPUTexture? target = null)
    {
        BeginUpscaleFrame(ref width, ref height);
        _frameIndex++;
        _time += dt;
        _dt = dt;
        _rtDt += (Math.Clamp(dt, 1f / 240f, 0.1f) - _rtDt) * 0.1f;
        UpdateAutoExposure(dt);
        _scene = scene;
        _target = target;

        camera.Jitter = Vector2.Zero;
        var unjitteredVP = camera.GetVPMatrix();
        _unjitteredVP = unjitteredVP;
        _unjitteredInvViewProj = camera.GetInverseVPMatrix();
        var relativeVP = camera.GetRelativeVPMatrix();
        var firstView = !_hasPrevVP;
        if (firstView)
        {
            _prevUnjitteredVP = unjitteredVP;
            _prevRelativeVP = relativeVP;
            _prevCameraPosition = camera.Position;
            _hasPrevVP = true;
        }
        _clipToPrevClip = relativeVP.Inverted() * Matrix4.CreateTranslation(camera.Position - _prevCameraPosition) * _prevRelativeVP;
        JitterCamera(camera, width, height);
        _viewProj = camera.GetVPMatrix();
        if (firstView) _prevViewProj = _viewProj;
        _invViewProj = camera.GetInverseVPMatrix();
        _view = camera.GetViewMatrix();
        var projection = camera.GetProjectionMatrix();
        var viewRotation = _view;
        viewRotation.Row3 = Vector4.UnitW;
        _clipToWorldDirection = (viewRotation * projection).Inverted();
        _proj = new Vector4(projection.M11, projection.M22, camera.NearPlane, scene.Lights.ClusterFar);
        _cameraRight = Vector3.Normalize(Vector3.Cross(camera.Front, camera.Up));
        _cameraUp = Vector3.Cross(_cameraRight, camera.Front);

        if (LastVelocityTexture is null || LastVelocityTexture.Width != width || LastVelocityTexture.Height != height)
        {
            // A turned screen has as many pixels as before, so the size of these buffers doesn't tell.
            _softShadowHistoryFrame = -2;
            _ptRestirFrame = -2;
            LastVelocityTexture?.Dispose();
            LastVelocityTexture = new GPUTexture
            {
                Width = width,
                Height = height,
                Format = TextureFormat.Rg16Float,
                // Storage so the upscaler's input pass can give the sky camera motion.
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.Storage,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
        }

        if (RtPathTracerActive)
        {
            if (_rtPathAccum is null || _rtPathAccum.Width != width || _rtPathAccum.Height != height)
            {
                _rtPathAccum?.Dispose();
                _rtPathAccum = new GPUTexture
                {
                    Width = width,
                    Height = height,
                    Format = TextureFormat.Rgba32Float,
                    Usage = TextureUsage.Storage | TextureUsage.Sampled,
                    MipLevels = 1,
                    MipmapMode = MipmapMode.Disabled
                };
                _rtPathFrameCount = 0;
            }
        }
        else if (!RtPathsAveraged)
        {
            _rtPathFrameCount = 0;
        }

        scene.MeshPool.SyncToGpu(commands);
        PrepareSkinning(commands, scene);
        scene.OpaqueScene.SyncToGpu(commands);
        scene.TransparentScene.SyncToGpu(commands);
        scene.Materials.SyncToGpu(commands);
        if ((RtCacheActive || ScreenSpaceGiWanted) && scene.Lights.TrackChanges(camera.Position, dt) && RtCacheActive)
            _rtCache!.RequestRefresh();
        scene.Lights.SyncToGpu(commands);
        scene.Decals.SyncToGpu(commands);
        scene.Probes.SyncToGpu(commands);
        if (scene.Particles is { Cleared: false } particles)
        {
            commands.FillBuffer(particles.ParticleBuffer, 0, particles.ParticleBuffer.Capacity, 0);
            particles.Cleared = true;
        }
        if (RtCacheActive)
        {
            _rtCache!.Guiding = PathGuideChance > 0f;
            _rtCache.EnsureInitialized(commands, RtCacheDirectLight, _rtCache.Guiding, _rtCache.Gradients);
        }
        PrepareAmbientOcclusion(width, height);
        PrepareIndirectGi(width, height);
        PreparePathRestir(width, height);
        PrepareReflections(width, height);
        PrepareGlossyReflections();
        PrepareScreenSpaceReflections(width, height);
        _customOcclusion = CustomOcclusionCulling != CustomOcclusion.Off && scene.CustomGeometry.Count > 0;
        _customTwoPhase = _customOcclusion && CustomOcclusionCulling == CustomOcclusion.TwoPhase;
        VisBufferActive = CanUseVisBuffer(scene);
        PrepareVisNormals(width, height);
        _culling.Prepare(commands, scene, width, height, _customTwoPhase, VisBufferActive);
        BeginVisBufferFrame(commands);
        _atmosphere.BeginFrame(width, height, dt, Atmosphere);
        if (Atmosphere.Celestial is { } celestial)
        {
            _nightSky ??= new NightSky(_shaders);
            _nightSky.SetPlanets(celestial.Planets);
        }

        var sunDir = scene.Lights.SunDirection;
        var refreshCascades = !_cascadesCached
                              || !ReferenceEquals(scene, _cascadeScene)
                              || scene.OpaqueScene.ChangeVersion != _cascadeOpaqueVersion
                              || _skinningDispatches.Count > 0
                              || scene.CustomGeometry.Count != _cascadeCustomCount
                              || width != _cascadeWidth
                              || height != _cascadeHeight
                              // 0.06°: a running day-night clock moves the sun a little every frame.
                              || (sunDir - _cascadeSunDir).LengthSquared > 1e-6f;
        var drawnCascades = ChooseCascades(camera, scene.Lights.SunIntensity, refreshCascades);
        if ((drawnCascades & LastCascade) != 0)
        {
            _cascadesCached = true;
            _cascadeScene = scene;
            _cascadeOpaqueVersion = scene.OpaqueScene.ChangeVersion;
            _cascadeCustomCount = scene.CustomGeometry.Count;
            _cascadeWidth = width;
            _cascadeHeight = height;
            _cascadeSunDir = sunDir;
        }

        // Nothing reads the shadows of a light with no intensity. The map is still rendered once, as passes read it.
        var sunOff = scene.Lights.SunIntensity <= 0f && _shadowMapRendered;
        var noCascades = sunOff || (SunShadowDistance <= 0f && _shadowMapRendered);
        if (noCascades) _cascadesCached = false;
        _drawnCascades = noCascades ? 0u : drawnCascades;
        PrepareShadowTiles();
        PrepareContactShadows(width, height, scene.Lights.SunDirection, sunOff);
        PrepareLightShadows(commands, camera.Position, width, height);
        PrepareShadingRate(width, height);
        PrepareFog();
        _shadowMapRendered = true;
        _cascades.Update(camera.Position, camera.Front, sunDir, drawnCascades);
        BuildFrameData(scene, camera, width, height);
        var lightShadowDistance = _lightShadowsTraced ? RtLightShadowDistance : 0f;
        if (FogLampsTraced)
        {
            var invP00 = _frameData.ScreenProj.Z > 1e-4f ? 1f / _frameData.ScreenProj.Z : 1f;
            var invP11 = _frameData.ScreenProj.W > 1e-4f ? 1f / _frameData.ScreenProj.W : 1f;
            var fogReach = 160f * MathF.Sqrt(1f + invP00 * invP00 + invP11 * invP11);
            lightShadowDistance = MathF.Max(lightShadowDistance, fogReach);
        }
        _customContext = new Render3DContext
        {
            Camera = camera,
            Scene = scene,
            View = _view,
            ViewProjection = _viewProj,
            PrevViewProjection = _prevUnjitteredVP,
            ViewProjectionNoJitter = unjitteredVP,
            ScreenProj = _frameData.ScreenProj,
            CascadeViewProjections = _cascades.LightViewProjections,
            Time = _time,
            DeltaTime = _dt,
            FrameIndex = _frameIndex,
            Samples = MsaaSamples,
            WritesNormalRoughness = IndirectGiActive,
            VisBuffer = VisBufferActive,
            LightShadowDistance = lightShadowDistance,
            LightShadowMaps = _lightMapsActive,
            RtReflections = RtReflectionsActive,
            Upscaling = Upscaling,
            SimpleShading = SimpleShading,
            OcclusionHistory = _customTwoPhase ? _culling.HistoryHiZ : null,
            OcclusionHistoryViewProjection = _culling.HistoryViewProjection,
            OcclusionFrozen = _customTwoPhase && _culling.HistoryFrozen,
            ShadowReceivers = _frameData.Receivers,
            OcclusionDepth = _customOcclusion ? _culling.HiZ : null,
            // Without a late prepass, the early prepass's depth is as finished as custom geometry gets.
            OcclusionFinalDepth = _customTwoPhase ? _culling.FinalHiZ : _customOcclusion ? _culling.HiZ : null,
            SkyLut = _atmosphere.SkyLut,
            Clouds = _atmosphere.NextClouds
        };
        if (_customTwoPhase) _culling.MarkFinalHiZ(unjitteredVP);

        if (_culling.TryUpdateStats() && Logger is not null && SundexDevelopment.Enabled)
        {
            var s = _culling.LastStats;
            Logger.Debug("Culling: {Tested} tested, {Frustum} frustum-culled, {Occlusion} occlusion-culled, {Drawn} drawn ({PrevVisible} + {NewlyVisible})",
                s.Tested, s.FrustumCulled, s.OcclusionCulled, s.PrevVisibleDrawn + s.NewlyVisibleDrawn, s.PrevVisibleDrawn, s.NewlyVisibleDrawn);
        }

        WarmCustomPipelines(scene);
        AddPasses(width, height);
        _graph.Execute(commands);
        ReadVisBufferStats(commands);
        _prevUnjitteredVP = unjitteredVP;
        _prevViewProj = _viewProj;
        _prevRelativeVP = relativeVP;
        _prevCameraPosition = camera.Position;
    }

    private void WarmCustomPipelines(Scene3DData scene)
    {
        var key = (scene, scene.CustomGeometry.Count, scene.Probes.Count > 0, MsaaSamples, _shadingRateActive, SimpleShading, Upscaling, VisBufferActive);
        if (_warmedPipelines == key) return;
        _warmedPipelines = key;
        var warmer = new PipelineWarmer3D(_device, scene, MsaaSamples, _shadingRateActive, SimpleShading, Upscaling, VisBufferActive);
        foreach (var custom in scene.CustomGeometry) custom.WarmPipelines(in warmer);
    }

    private void BuildFrameData(Scene3DData scene, PerspectiveCamera camera, int width, int height)
    {
        var lights = scene.Lights;
        var near = camera.NearPlane;
        var far = Math.Max(near * 2f, lights.ClusterFar);
        var cascades = _cascades.LightViewProjections;
        var (horizonCol, zenithCol) = AtmosphereSystem.EstimateSkyColors(
            lights.SunDirection, lights.SunColor, lights.SunIntensity, Atmosphere.SkyIntensity);
        var atmoEnabled = Atmosphere.Enabled;
        // The celestial sky's ambient follows how bright the sky is, so nights go dark.
        var ambientIntensity = lights.AmbientIntensity;
        // The haze's glow around the key light was tuned for a high sun; the celestial sky scales it with the key.
        var hazeGlow = 1f;
        if (atmoEnabled && Atmosphere.Celestial is { } celestial)
        {
            var sun = celestial.SunRadiance;
            hazeGlow = lights.SunIntensity / MathF.Max(sun.X, MathF.Max(sun.Y, sun.Z));
            (horizonCol, zenithCol) = AtmosphereSystem.EstimateSkyColors(celestial, Atmosphere.SkyIntensity);
            ambientIntensity *= AtmosphereSystem.EstimateSkyBrightness(celestial, Atmosphere.SkyIntensity, horizonCol, zenithCol);
        }

        var cacheValid = RtCacheActive && _rtCache is { IsInitialized: true } && _rtCache.HashKeyLo.DeviceAddress != 0;
        var fgValid = IndirectGiActive && _rtFinalGather is
            { IsAllocated: true, IndirectGiBindlessIndex: >= 0, NormalRoughnessBindlessIndex: >= 0 };

        var fgFadeEnd = _ssgiActive ? SsgiFadeEnd : Math.Clamp(RtFinalGatherMaxDistance, 4f, 125f);
        var fgFadeStart = fgFadeEnd * 0.75f;

        _frameData = new FrameData
        {
            PrevViewProj = _prevUnjitteredVP,
            ViewProjNoJitter = _unjitteredVP,
            Receivers = ShadowReceivers3D.For(_unjitteredVP, camera.Position, camera.Front, near, cascades,
                lights.SunDirection,
                // A cascade kept for the next frame has to hold the casters that frame's view needs.
                ShadowReceiverCulling ? _unsharedCascades : 0, ShadowReceiverMarginMeters),
            ViewMatrix = _view,
            CascadeVP0 = cascades[0],
            CascadeVP1 = cascades[1],
            CascadeVP2 = cascades[2],
            CascadeVP3 = cascades[3],
            CascadeBias = _cascades.DepthBias,
            CameraPosNear = new Vector4(camera.Position, near),
            SunDirIntensity = new Vector4(lights.SunDirection, lights.SunIntensity),
            SunColor = new Vector4(lights.SunColor, hazeGlow),
            AmbientSky = new Vector4(atmoEnabled ? Vector3.Lerp(lights.AmbientSky, horizonCol * 0.55f + zenithCol * 0.55f, 0.25f) : lights.AmbientSky, ambientIntensity),
            AmbientGround = new Vector4(lights.AmbientGround, Math.Clamp(SurfaceWeatheringStrength, 0f, 2f)),
            ScreenProj = new Vector4(width, height, _proj.X, _proj.Y),
            Cluster = new Vector4(far, 1f / MathF.Log(far / near), Math.Clamp(SunShadowSoftness, 0f, 2f) * ShadowCascades.SunRadius, FogTexture),
            LightCount = (uint)lights.Count,
            ShadingView = (uint)ShadingView,
            LightShadowPixels = RenderRates.LightShadowPixels,
            SkyReflectionTexture = _skyReflection is { BindlessIndex: >= 0 } ? (uint)_skyReflection.BindlessIndex + 1u : 0u,
            AtmosphereFog = atmoEnabled
                ? new Vector4(Atmosphere.HazeDensity, Atmosphere.HazeHeightFalloff, Atmosphere.HazeBaseHeight, 0.75f)
                : Vector4.Zero,
            CloudShadowInfo = atmoEnabled
                ? new Vector4(_atmosphere.WindOffset.X, _atmosphere.WindOffset.Y, Atmosphere.CloudCoverage, Atmosphere.CloudShadowStrength)
                : Vector4.Zero,
            HorizonColor = new Vector4(horizonCol, Atmosphere.CloudAltitude),
            ZenithColor = new Vector4(zenithCol, _time),
            ValleyHaze = atmoEnabled ? Atmosphere.ValleyHaze : Vector4.Zero,
            CustomLightingFeatures = CustomLightingFeatures,
            LastCascadeFadeFraction = Math.Clamp(LastCascadeFadeFraction, 0f, 1f),
            LastCascadePlaneBias = Math.Max(0f, LastCascadePlaneBiasMeters) / (4f * _cascades.SplitDistances[^1] - 0.1f),
            CloudShadowContrast = Math.Clamp(CloudShadowContrast, 0f, 1f),
            RtCacheKeyLoAddr = cacheValid ? _rtCache!.HashKeyLo.DeviceAddress : 0UL,
            RtCacheKeyHiAddr = cacheValid ? _rtCache!.HashKeyHi.DeviceAddress : 0UL,
            RtCacheCellAddr = cacheValid ? _rtCache!.CellData.DeviceAddress : 0UL,
            RtGiFlags = (cacheValid ? 1u : 0u) | (fgValid ? 2u : 0u) | (fgValid && _ssgiActive ? 4u : 0u) | (SsrActive ? 8u : 0u) | (RtGlossyActive ? 16u : 0u),
            RtFrameIndex = (uint)_frameIndex,
            RtIndirectGiTex = fgValid ? (uint)_rtFinalGather!.IndirectGiBindlessIndex : 0u,
            RtNormalRoughnessTex = fgValid ? (uint)_rtFinalGather!.NormalRoughnessBindlessIndex : 0u,
            RtFgFadeStart = fgFadeStart,
            RtFgFadeEnd = fgFadeEnd,
            ShadowTilesTexture = _shadowTilesReady && _drawnCascades != 0 ? (uint)_shadowTilesIndex + 1u : 0u,
            ContactShadowTexture = _contactShadowsActive ? (uint)_contactShadows!.BindlessIndex + 1u : 0u,
            AmbientOcclusionTexture = _gtaoActive ? (uint)_gtaoFinal!.BindlessIndex + 1u : 0u,
            // XeGTAO looks for occluders this far out, so its occlusion holds about as far.
            AmbientOcclusionReach = AmbientOcclusionRadius,
            BentNormalTexture = _gtaoActive && _gtaoBentNormal is { BindlessIndex: >= 0 } bent ? (uint)bent.BindlessIndex + 1u : 0u,
            RtLightSourceRadius = MathF.Max(0.02f, RtLightSourceRadius),
            DecalTableAddr = scene.Decals.Count > 0 ? scene.Decals.RecordsBuffer.DeviceAddress : 0UL,
            DecalClusterCountsAddr = scene.Decals.Count > 0 ? scene.Decals.ClusterCountsBuffer.DeviceAddress : 0UL,
            DecalClusterIndicesAddr = scene.Decals.Count > 0 ? scene.Decals.ClusterIndicesBuffer.DeviceAddress : 0UL,
            ProbeTableAddr = scene.Probes.Count > 0 ? scene.Probes.RecordsBuffer.DeviceAddress : 0UL,
            ProbeClusterCountsAddr = scene.Probes.Count > 0 ? scene.Probes.ClusterCountsBuffer.DeviceAddress : 0UL,
            ProbeClusterIndicesAddr = scene.Probes.Count > 0 ? scene.Probes.ClusterIndicesBuffer.DeviceAddress : 0UL,
            DecalCount = (uint)scene.Decals.Count,
            ProbeCount = (uint)scene.Probes.Count,
            RtReflectionTex = _reflections is { BindlessIndex: >= 0 } ? (uint)_reflections.BindlessIndex + 1u : 0u,
            LightShadowsAddr = _lightShadowsActive ? _lightShadows!.DeviceAddress : 0UL,
            LightShadowFadeStart = _lightShadowReach * 0.8f,
            LightShadowFadeEnd = _lightShadowReach,
            PrevCameraPos = new Vector4(_prevCameraPosition, 0f),
            SoftLights = _softLights.Lights,
            SoftShadowsAddr = _softShadowsActive ? _softShadows!.DeviceAddress : 0UL,
            MipLodBiasScale = float.Exp2(_device.MipLodBias),
            DominantDepthTexture = _dominantDepth is { BindlessIndex: >= 0 } ? (uint)_dominantDepth.BindlessIndex + 1u : 0u
        };

        if (scene.SunShadowHeight is { } macro)
        {
            var index = macro.Texture.BindlessIndex;
            if (index < 0) index = _device.RegisterBindless(macro.Texture);
            if (index >= 0)
            {
                _frameData.MacroShadowAxes = new Vector4(macro.WorldToU.X, macro.WorldToU.Y,
                    macro.WorldToV.X, macro.WorldToV.Y);
                _frameData.MacroShadowOrigin = macro.OriginXZ;
                _frameData.MacroShadowTexture = (uint)index + 1u;
            }
        }

        var hiz = _culling.HiZ!;
        var hizInfo = new Vector4(hiz.Width, hiz.Height, hiz.MipLevels, 0f);
        var detail = Math.Clamp(MeshDetail, 0.05f, 1f);
        var lodCamera = new Vector4(camera.Position, _proj.Y * detail);
        var smallest = detail < 1f ? RenderRates.SmallestObjectPixels / detail * 2f / height : 0f;
        _cullCamera = new CullingPipeline3D.CullData
        {
            View = _view, Proj = new Vector4(_proj.X, _proj.Y, near, smallest), HiZ = hizInfo, LodCamera = lodCamera
        };
        CullingPipeline3D.ExtractPlanes(_viewProj, ref _cullCamera);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            var texel = _cascades.SplitDistances[c] * 2f / ShadowCascades.Resolution;
            // Far cascades step down LODs whose error is below a shadow texel; when MeshDetail < 1 all cascades scale too.
            var cascadeInfo = detail < 1f || c >= 2 ? hizInfo with { W = texel / detail } : hizInfo;
            _cullCascades[c] = new CullingPipeline3D.CullData
            {
                Proj = new Vector4(0f, 0f, 0f, RenderRates.SmallestCasterTexels * texel / detail),
                HiZ = cascadeInfo,
                LodCamera = lodCamera,
                Receivers = _frameData.Receivers
            };
            CullingPipeline3D.ExtractPlanes(cascades[c], ref _cullCascades[c]);
        }
    }

    private static float Halton(int index, int radix)
    {
        var f = 1f;
        var r = 0f;
        var i = index;
        while (i > 0)
        {
            f /= radix;
            r += f * (i % radix);
            i /= radix;
        }
        return r;
    }

    public void Dispose()
    {
        _graph.Dispose();
        DisposeUpscalers();
        _rtFinalGather?.Dispose();
        _rtCache?.Dispose();
        _rtScene?.Dispose();
        _rtPathAccum?.Dispose();
        _culling.Dispose();
        DisposeVisBufferStats();
        _dominantDepth?.Dispose();
        _cascades.Dispose();
        _shadowTilesRaw?.Dispose();
        _contactShadows?.Dispose();
        _reflections?.Dispose();
        _lightShadows?.Dispose();
        DisposeSoftShadows();
        _lightMaps?.Dispose();
        DisposeAmbientOcclusion();
        _sceneHistory?.Dispose();
        DisposeScreenSpaceReflections();
        DisposeGlossyReflections();
        DisposePathRestir();
        DisposeFog();
        _shadowTiles?.Dispose();
        _atmosphere.Dispose();
        _nightSky?.Dispose();
        DisposeExposure();
        DisposeShadingRate();
        LastVelocityTexture?.Dispose();
        _tonyMcMapfaceLut?.Dispose();
        _quadPositions.Dispose();
        _quadIndices.Dispose();
        _jointPaletteBuffer.Dispose();
        _shaders.Dispose();
    }
}
