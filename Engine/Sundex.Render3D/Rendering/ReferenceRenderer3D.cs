using OpenTK.Mathematics;
using Serilog;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;

namespace Sundex.Render3D;

/// <summary>
///     A GPU-driven clustered forward renderer. Each frame: two-phase occlusion culling around a depth prepass and
///     a Hi-Z pyramid, light clustering and particle simulation (on the async compute queue when asked), four
///     shadow cascades, metallic-roughness shading into HDR color and velocity, sky, transparency and particles,
///     dual Kawase bloom, and ACES tonemapping. Geometry draws through task and mesh shaders when the device has
///     them, otherwise through indirect-count draws with vertex pulling.
/// </summary>
public sealed partial class ReferenceRenderer3D : IDisposable
{
    private const uint NoCascade = uint.MaxValue;
    private const int BloomLevels = 5;
    private const float BloomOffset = 1.5f;

    private readonly Render3DShaders _shaders = new();
    private readonly CullingPipeline3D _culling;
    private readonly ShadowCascades _cascades = new();
    private readonly RenderGraph _graph = new();
    private readonly Pipeline[] _depth = new Pipeline[2];
    private readonly Pipeline[] _shadow = new Pipeline[2];
    private readonly Pipeline[] _forward = new Pipeline[2];
    private readonly Pipeline _transparent;
    private readonly Pipeline _sky;
    private readonly Pipeline _particles;
    private readonly Pipeline _bloomPrefilter;
    private readonly Pipeline _kawase;
    private readonly Pipeline _tonemap;
    private readonly ComputePipeline _cluster;
    private readonly ComputePipeline _particleSim;
    private readonly GpuBuffer<float> _quadPositions = new(BufferUsage.Vertex);
    private readonly GpuBuffer<int> _quadIndices = new(BufferUsage.Index);

    // This frame's inputs, read by the pass callbacks.
    private Scene3DData _scene = null!;
    private FrameData _frameData;
    private CullingPipeline3D.CullData _cullCamera;
    private readonly CullingPipeline3D.CullData[] _cullCascades = new CullingPipeline3D.CullData[ShadowCascades.CascadeCount];
    private Matrix4 _viewProj;
    private Matrix4 _invViewProj;
    private Matrix4 _view;
    private Vector4 _proj;
    private Vector3 _cameraRight;
    private Vector3 _cameraUp;
    private GPUTexture? _target;
    private float _dt;
    private TextureHandle _hDepth, _hHdr, _hVelocity, _hShadow;
    private readonly TextureHandle[] _hBloom = new TextureHandle[BloomLevels];
    private BufferHandle _hClusterCounts, _hClusterIndices, _hParticles, _hPhase1, _hPhase2, _hTransparent;
    private readonly BufferHandle[] _hCascades = new BufferHandle[ShadowCascades.CascadeCount];

    private Matrix4 _prevUnjitteredVP = Matrix4.Identity;
    private bool _hasPrevVP;
    private int _frameIndex;
    private float _time;

    public ReferenceRenderer3D(IGraphicsDevice device)
    {
        _culling = new CullingPipeline3D(_shaders, device.Capabilities.SupportsMeshShaders);
        var mask = default(ShaderConstants).With("AlphaMask", true);
        var geometryShader = _culling.MeshShaders ? _shaders.DepthMesh : _shaders.Depth;
        var forwardShader = _culling.MeshShaders ? _shaders.ForwardMesh : _shaders.Forward;
        for (var bucket = 0; bucket < 2; bucket++)
        {
            var constants = bucket == 1 ? mask : default;
            // Alpha-tested materials are usually foliage and cloth, drawn from both sides.
            var cull = bucket == 1 ? CullMode.None : CullMode.Back;
            _depth[bucket] = new Pipeline(new PipelineDescription(geometryShader, [])
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(cull),
                Constants = constants
            });
            _shadow[bucket] = new Pipeline(new PipelineDescription(geometryShader, [])
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(CullMode.None, DepthClamp: true, DepthBias: true),
                Constants = constants
            });
            _forward[bucket] = new Pipeline(new PipelineDescription(forwardShader, [], BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(cull),
                Constants = constants
            });
        }

        _transparent = new Pipeline(new PipelineDescription(_shaders.Transparent, [], BlendMode.Alpha)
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
        _particleSim = new ComputePipeline(_shaders.ParticleSim);
        _quadPositions.SetData([0f, 0f, 0f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 0f]);
        _quadIndices.SetData([0, 1, 2, 0, 2, 3]);
    }

    public bool UseAsyncCompute { get; set; }
    public bool UseParallelShadows { get; set; }

    /// <summary>Offsets the projection by a Halton sub-pixel pattern each frame, for a temporal resolve to consume.</summary>
    public bool UseJitter { get; set; }

    public float Exposure { get; set; } = 1f;
    public float BloomIntensity { get; set; } = 0.5f;
    public float BloomThreshold { get; set; } = 1.5f;

    /// <summary>Receives the culling statistics each frame in development builds.</summary>
    public ILogger? Logger { get; set; }

    public bool UsesMeshShaders => _culling.MeshShaders;
    public GPUTexture? LastVelocityTexture { get; private set; }

    /// <summary>The most recent culling statistics the GPU has finished; they trail the frame by the frames in flight.</summary>
    public CullingStats LastCullingStats => _culling.LastStats;

    /// <summary>Renders the scene into <paramref name="target" />, or into the frame's swapchain image when it's null.</summary>
    public void RenderFrame(ICommandList commands, Scene3DData scene, PerspectiveCamera camera, int width, int height,
        float dt = 1f / 60f, GPUTexture? target = null)
    {
        _frameIndex++;
        _time += dt;
        _dt = dt;
        _scene = scene;
        _target = target;

        camera.Jitter = Vector2.Zero;
        var unjitteredVP = camera.GetVPMatrix();
        if (!_hasPrevVP) { _prevUnjitteredVP = unjitteredVP; _hasPrevVP = true; }
        if (UseJitter)
        {
            var jx = (Halton(_frameIndex, 2) - 0.5f) / Math.Max(1, width);
            var jy = (Halton(_frameIndex, 3) - 0.5f) / Math.Max(1, height);
            camera.Jitter = new Vector2(jx * 2f, jy * 2f);
        }
        _viewProj = camera.GetVPMatrix();
        _invViewProj = _viewProj.Inverted();
        _view = camera.GetViewMatrix();
        var projection = camera.GetProjectionMatrix();
        _proj = new Vector4(projection.M11, projection.M22, camera.NearPlane, scene.Lights.ClusterFar);
        _cameraRight = Vector3.Normalize(Vector3.Cross(camera.Front, camera.Up));
        _cameraUp = Vector3.Cross(_cameraRight, camera.Front);

        if (LastVelocityTexture is null || LastVelocityTexture.Width != width || LastVelocityTexture.Height != height)
        {
            LastVelocityTexture?.Dispose();
            LastVelocityTexture = new GPUTexture
            {
                Width = width,
                Height = height,
                Format = TextureFormat.Rg16Float,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
        }

        scene.MeshPool.SyncToGpu(commands);
        scene.OpaqueScene.SyncToGpu(commands);
        scene.TransparentScene.SyncToGpu(commands);
        scene.Materials.SyncToGpu(commands);
        scene.Lights.SyncToGpu(commands);
        if (scene.Particles is { Cleared: false } particles)
        {
            commands.FillBuffer(particles.ParticleBuffer, 0, particles.ParticleBuffer.Capacity, 0);
            particles.Cleared = true;
        }
        _culling.Prepare(commands, scene, width, height);
        _cascades.Update(camera.Position, camera.Front, scene.Lights.SunDirection);
        BuildFrameData(scene, camera, width, height);

        if (_culling.TryUpdateStats() && Logger is not null && SundexDevelopment.Enabled)
        {
            var s = _culling.LastStats;
            Logger.Debug("Culling: {Tested} tested, {Frustum} frustum-culled, {Occlusion} occlusion-culled, {Drawn} drawn ({Phase1} + {Phase2})",
                s.Tested, s.FrustumCulled, s.OcclusionCulled, s.Phase1Drawn + s.Phase2Drawn, s.Phase1Drawn, s.Phase2Drawn);
        }

        AddPasses(width, height);
        _graph.Execute(commands);
        _prevUnjitteredVP = unjitteredVP;
    }

    private void BuildFrameData(Scene3DData scene, PerspectiveCamera camera, int width, int height)
    {
        var lights = scene.Lights;
        var near = camera.NearPlane;
        var far = Math.Max(near * 2f, lights.ClusterFar);
        var cascades = _cascades.LightViewProjections;
        _frameData = new FrameData
        {
            PrevViewProj = _prevUnjitteredVP,
            ViewMatrix = _view,
            CascadeVP0 = cascades[0],
            CascadeVP1 = cascades[1],
            CascadeVP2 = cascades[2],
            CascadeVP3 = cascades[3],
            CascadeBias = _cascades.DepthBias,
            CameraPosNear = new Vector4(camera.Position, near),
            SunDirIntensity = new Vector4(lights.SunDirection, lights.SunIntensity),
            SunColor = new Vector4(lights.SunColor, 0f),
            AmbientSky = new Vector4(lights.AmbientSky, lights.AmbientIntensity),
            AmbientGround = new Vector4(lights.AmbientGround, 0f),
            ScreenProj = new Vector4(width, height, _proj.X, _proj.Y),
            Cluster = new Vector4(far, 1f / MathF.Log(far / near), 0f, 0f),
            LightCount = (uint)lights.Count
        };

        var hiz = _culling.HiZ!;
        var hizInfo = new Vector4(hiz.Width, hiz.Height, hiz.MipLevels, 0f);
        _cullCamera = new CullingPipeline3D.CullData { View = _view, Proj = new Vector4(_proj.X, _proj.Y, near, 0f), HiZ = hizInfo };
        CullingPipeline3D.ExtractPlanes(_viewProj, ref _cullCamera);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            _cullCascades[c] = new CullingPipeline3D.CullData { HiZ = hizInfo };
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
        _culling.Dispose();
        _cascades.Dispose();
        LastVelocityTexture?.Dispose();
        _quadPositions.Dispose();
        _quadIndices.Dispose();
        _shaders.Dispose();
    }
}
