using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Water;

/// <summary>Live diagnostics for <see cref="GpuWater" />.</summary>
public readonly record struct GpuWaterStats(
    int ActiveBodies,
    int MeshBatches,
    int VertexCount,
    int TriangleCount,
    bool HasOcean,
    bool CameraUnderwater,
    float CameraSubmergeDepth);

/// <summary>
///     GPU water renderer for lakes, polygonal ponds, spline-extruded rivers, and ocean planes.
///     Runs a 256×256 toroidal interactive ripple simulation in <see cref="Prepare" />, draws depth-refracted
///     and wind-rippled water surfaces in <see cref="DrawTransparent" />, and applies linear-HDR underwater fog,
///     caustics, and Snell's window in <see cref="DrawPostProcess" /> when the camera is submerged.
/// </summary>
public sealed class GpuWater : ICustomGeometry3D, IDisposable
{
    public const int RippleGridSize = 256;
    public const float RippleWindowSizeMeters = 64f;
    private const float RippleTexelSize = RippleWindowSizeMeters / RippleGridSize;

    [StructLayout(LayoutKind.Sequential)]
    private struct WaterFrameUniformsGpu
    {
        public Matrix4 InvViewProj;
        public Vector4 RippleOriginAndInvSize;
        public Vector4 ScreenAndMisc;
        public Vector4 CameraAndState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaterBodyParamsGpu
    {
        public Vector4 ShallowColorAndClarity;
        public Vector4 DeepColorAndWaveScale;
        public Vector4 OpticalParams;
        public Vector4 SurfaceInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaterDrawPushGpu
    {
        public uint BodyIndex;
        public uint IsOcean;
        public float OceanElevation;
        public uint IsFar;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaterRippleSimParamsGpu
    {
        public Vector2i OriginTexel;
        public Vector2i PrevOriginTexel;
        public uint GridSize;
        public uint InteractorCount;
        public uint Reset;
        public uint FrameIndex;
        public float Dt;
        public float Time;
        public float RainIntensity;
        public float TexelSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaterUnderwaterUniformsGpu
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPosNear;
        public Vector4 SunDirIntensity;
        public Vector4 SunColorAndTime;
        public Vector4 ShallowColorAndClarity;
        public Vector4 DeepColorAndSurfaceY;
        public Vector4 ScreenAndMeniscus;
        public Vector4 AmbientAndSubmerge;
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly GpuPrecipitation? _precipitation;

    private readonly ComputePipeline _rippleSimPipeline;
    private readonly LitPipeline _forwardPipeline;
    private readonly LitPipeline _forwardRtPipeline; // with ray-traced reflections
    private readonly ComputePipeline _underwaterPipeline;

    private readonly GPUTexture[] _rippleTex = [CreateRippleTexture(), CreateRippleTexture()];
    private readonly GpuBuffer<WaterBodyParamsGpu> _bodyParamsBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    private readonly GpuBuffer<WaterVertex> _oceanVertices = new(BufferUsage.Vertex);
    private readonly GpuBuffer<uint> _oceanIndices = new(BufferUsage.Index);
    private readonly int _oceanIndexCount;

    private readonly WaterStream _stream;
    private readonly List<(int BodyIndex, float Elevation)> _oceans = [];

    private long _builtWaterRev = -1;
    private long _builtLevelGen = -1;
    private int _activeBodyCount;

    private int _ripplePingPong;
    private Vector2i _prevRippleOrigin;
    private Vector2 _currentRippleOriginXZ;
    private bool _rippleInitialized;

    private bool _cameraUnderwater;
    private float _cameraSubmergeDepth;
    private float _underwaterSurfaceY;
    private LevelWaterBody? _underwaterBody;

    internal GpuWater(World world, WindField wind, GpuPrecipitation? precipitation, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _precipitation = precipitation;
        _stream = new WaterStream(world);

        _rippleSimPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/water_ripple_sim"));
        _underwaterPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/water_underwater"));

        var layout = new VertexBufferLayout()
            .Push(VertexFormat.Float, 3)  // Position
            .Push(VertexFormat.Float, 2)  // FlowDir
            .Push(VertexFormat.Float, 2)  // RiverUV
            .Push(VertexFormat.Float, 2); // Meta

        _forwardPipeline = Forward("water_forward");
        _forwardRtPipeline = Forward("water_forward_rt");
        LitPipeline Forward(string shader) => new(new PipelineDescription(shaders.GetOrLoad($"Assets/Shaders/{shader}"), [layout], BlendMode.Alpha)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None),
            Constants = default(ShaderConstants).With("AverageQuads", !OperatingSystem.IsAndroid())
        });

        var (oceanVerts, oceanIdx) = WaterMeshBuilder.BuildOceanGrid();
        _oceanVertices.SetData(oceanVerts);
        _oceanIndices.SetData(oceanIdx);
        _oceanIndexCount = oceanIdx.Length;

        // Seed storage buffer with 1 dummy entry so descriptor bindings are always valid.
        _bodyParamsBuffer.SetData([default(WaterBodyParamsGpu)]);
    }

    /// <summary>True when the active level has at least one enabled water body.</summary>
    public bool HasWater
    {
        get
        {
            var lvl = _world.Level;
            if (lvl is null || lvl.WaterBodies.Count == 0) return false;
            return lvl.GetWaterIndex().HasAny;
        }
    }

    /// <summary>True when the camera eye is currently below a water surface.</summary>
    public bool IsCameraUnderwater => _cameraUnderwater;

    /// <summary>Current toroidal interactive ripple height/velocity texture (<c>256×256 Rg16Float</c>).</summary>
    public GPUTexture RippleTexture => _rippleTex[_ripplePingPong];

    /// <summary>Live diagnostics for editor overlays and GPU tests.</summary>
    public GpuWaterStats LastStats { get; private set; }

    public bool NeedsSceneColor(in Render3DContext context) => WaterInView(in context);
    public bool NeedsSceneDepth(in Render3DContext context) => WaterInView(in context);
    public bool DrawsPostProcess => _cameraUnderwater;

    public bool ShouldDrawPostProcess(in Render3DContext context)
    {
        EvaluateCameraUnderwater(context.Camera.Position);
        return _cameraUnderwater;
    }

    private bool WaterInView(in Render3DContext ctx)
    {
        if (!HasWater) return false;
        // Prepare hasn't run yet, so after an edit the meshes are still the old ones.
        if (_oceans.Count > 0 || _world.Level!.GetWaterIndex().Revision != _builtWaterRev || _world.LevelGeneration != _builtLevelGen)
            return true;
        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(ctx.ViewProjection, planes);
        foreach (var (_, mesh, _, _) in _stream.Drawn)
            if (GpuDistantTrees.AabbInFrustum(mesh.Center, mesh.Extent, planes)) return true;
        return false;
    }

    internal static (Vector3 Center, Vector3 Extent) WaveBounds(ReadOnlySpan<WaterVertex> vertices, float waveScale)
    {
        if (vertices.IsEmpty) return default;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (ref readonly var v in vertices)
        {
            min = Vector3.ComponentMin(min, v.Position);
            max = Vector3.ComponentMax(max, v.Position);
        }
        // More than evalGerstnerWaves can move a vertex: 1.6 m sideways and 0.32 m per unit of wave scale upwards.
        return ((min + max) * 0.5f, (max - min) * 0.5f + new Vector3(2f + 0.5f * MathF.Max(0f, waveScale)));
    }

    internal void ResetForLevelSwitch()
    {
        _builtWaterRev = -1;
        _builtLevelGen = -1;
        _rippleInitialized = false;
        _cameraUnderwater = false;
        _cameraSubmergeDepth = 0f;
        _underwaterBody = null;
        _stream.Clear();
        _oceans.Clear();
        _activeBodyCount = 0;
    }

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        EvaluateCameraUnderwater(ctx.Camera.Position);

        if (!HasWater)
        {
            _activeBodyCount = 0;
            _stream.Clear();
            _builtWaterRev = -1;
            _oceans.Clear();
            LastStats = new GpuWaterStats(0, 0, 0, 0, false, false, 0f);
            return;
        }

        TakeUpBodies();
        _stream.Update(_world.Level!, _world.Level!.GetWaterIndex(), ctx.Camera.Position.Xz);
        if (_stream.Drawn.Count + _oceans.Count > 0) DispatchRippleSimulation(cmd, in ctx);
        else _rippleInitialized = false;

        var (vertexCount, indexCount) = (0, 0);
        foreach (var (_, mesh, _, _) in _stream.Drawn) (vertexCount, indexCount) = (vertexCount + mesh.Vertices.Length, indexCount + mesh.Indices.Length);
        LastStats = new GpuWaterStats(
            _activeBodyCount,
            _stream.Drawn.Count + _oceans.Count,
            vertexCount,
            (indexCount + (_oceans.Count > 0 ? _oceanIndexCount * _oceans.Count : 0)) / 3,
            _oceans.Count > 0,
            _cameraUnderwater,
            _cameraSubmergeDepth);
    }

    public void DrawTransparent(ICommandList cmd, in Render3DContext ctx)
    {
        if (!HasWater || (_stream.Drawn.Count == 0 && _oceans.Count == 0))
            return;
        if (ctx.SceneColor is null || ctx.SceneDepth is null || ctx.SkyLut is null || ctx.Clouds is null)
            return;

        var invVp = ctx.Camera.GetInverseVPMatrix();
        var width = MathF.Max(1f, ctx.ScreenProj.X);
        var height = MathF.Max(1f, ctx.ScreenProj.Y);

        var waterFrame = new WaterFrameUniformsGpu
        {
            InvViewProj = invVp,
            RippleOriginAndInvSize = new Vector4(_currentRippleOriginXZ.X, _currentRippleOriginXZ.Y, 1f / RippleWindowSizeMeters, ctx.Time),
            ScreenAndMisc = new Vector4(1f / width, 1f / height, width, height),
            CameraAndState = new Vector4(ctx.Camera.Position, _cameraUnderwater ? 1f : 0f)
        };
        var windParams = _wind.CurrentParams;

        cmd.SetPipeline((ctx.RtReflections ? _forwardRtPipeline : _forwardPipeline).For(ctx));
        cmd.PushUniforms(10, in waterFrame);
        cmd.SetStorageBuffer(11, _bodyParamsBuffer, writable: false);
        cmd.PushUniforms(12, in windParams);
        cmd.SetTexture(13, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(14, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(15, _rippleTex[_ripplePingPong], Sampler.LinearMipmapRepeat);
        cmd.SetTexture(16, ctx.SceneColor, Sampler.LinearClamp);
        cmd.SetTexture(17, ctx.SceneDepth, Sampler.NearestClamp);
        cmd.SetTexture(18, ctx.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(19, ctx.Clouds, Sampler.LinearClamp);

        // Draw finite lakes, polygons, and spline rivers.
        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(ctx.ViewProjection, planes);
        foreach (var (bodyIndex, mesh, vertices, indices) in _stream.Drawn)
        {
            if (!GpuDistantTrees.AabbInFrustum(mesh.Center, mesh.Extent, planes)) continue;
            cmd.SetVertexBuffer(0, vertices);
            cmd.SetIndexBuffer(indices);
            cmd.PushConstants(new WaterDrawPushGpu { BodyIndex = (uint)bodyIndex, IsFar = mesh.IsFar ? 1u : 0u });
            cmd.DrawIndexed(mesh.Indices.Length);
        }

        // Draw global oceans using the camera-centered radial grid.
        if (_oceans.Count > 0 && _oceanIndexCount > 0)
        {
            cmd.SetVertexBuffer(0, _oceanVertices);
            cmd.SetIndexBuffer(_oceanIndices);
            foreach (var (bodyIndex, elevation) in _oceans)
            {
                cmd.PushConstants(new WaterDrawPushGpu
                {
                    BodyIndex = (uint)bodyIndex,
                    IsOcean = 1u,
                    OceanElevation = elevation
                });
                cmd.DrawIndexed(_oceanIndexCount);
            }
        }
    }

    public void DrawPostProcess(ICommandList cmd, in Render3DContext ctx, GPUTexture hdrInput, GPUTexture hdrOutput)
    {
        if (!_cameraUnderwater || ctx.SceneDepth is null || ctx.SkyLut is null)
            return;

        var invVp = ctx.Camera.GetInverseVPMatrix();
        var lights = ctx.Scene.Lights;
        var body = _underwaterBody;
        var shallow = body?.ShallowColor ?? new Vector3(0.15f, 0.17f, 0.11f);
        var deep = body?.DeepColor ?? new Vector3(0.010f, 0.032f, 0.022f);
        var clarity = body?.Clarity ?? 6.0f;

        var u = new WaterUnderwaterUniformsGpu
        {
            InvViewProj = invVp,
            CameraPosNear = new Vector4(ctx.Camera.Position, ctx.Camera.NearPlane),
            SunDirIntensity = new Vector4(lights.SunDirection, lights.SunIntensity),
            SunColorAndTime = new Vector4(lights.SunColor, ctx.Time),
            ShallowColorAndClarity = new Vector4(shallow, clarity),
            DeepColorAndSurfaceY = new Vector4(deep, _underwaterSurfaceY),
            ScreenAndMeniscus = new Vector4(hdrOutput.Width, hdrOutput.Height, 1f / Math.Max(1, hdrOutput.Width), 1f / Math.Max(1, hdrOutput.Height)),
            AmbientAndSubmerge = new Vector4(lights.AmbientSky * lights.AmbientIntensity, _cameraSubmergeDepth)
        };

        cmd.SetComputePipeline(_underwaterPipeline);
        cmd.PushUniforms(1, in u);
        cmd.SetTexture(2, hdrInput, Sampler.LinearClamp);
        cmd.SetTexture(3, ctx.SceneDepth, Sampler.NearestClamp);
        cmd.SetTexture(4, ctx.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.SetStorageTexture(5, hdrOutput);
        cmd.Dispatch((hdrOutput.Width + 7) / 8, (hdrOutput.Height + 7) / 8);
    }

    public void Dispose()
    {
        _rippleTex[0].Dispose();
        _rippleTex[1].Dispose();
        _stream.Dispose();
        _bodyParamsBuffer.Dispose();
        _oceanVertices.Dispose();
        _oceanIndices.Dispose();
    }

    private void EvaluateCameraUnderwater(Vector3 cameraPos)
    {
        var sample = _world.QueryWaterWithBody(cameraPos.X, cameraPos.Z, out var body);
        if (sample.InWater && cameraPos.Y < sample.SurfaceY)
        {
            _cameraUnderwater = true;
            _underwaterSurfaceY = sample.SurfaceY;
            _cameraSubmergeDepth = sample.SurfaceY - cameraPos.Y;
            _underwaterBody = body;
        }
        else
        {
            _cameraUnderwater = false;
            _cameraSubmergeDepth = 0f;
            _underwaterBody = null;
        }
    }

    // Everything about the bodies but their shape.
    private void TakeUpBodies()
    {
        var level = _world.Level!;
        var waterRev = level.GetWaterIndex().Revision;
        var levelGen = _world.LevelGeneration;
        if (waterRev == _builtWaterRev && levelGen == _builtLevelGen)
            return;

        _builtWaterRev = waterRev;
        _builtLevelGen = levelGen;
        _activeBodyCount = 0;
        _oceans.Clear();
        var bodyParams = new WaterBodyParamsGpu[level.WaterBodies.Count];
        for (var i = 0; i < bodyParams.Length; i++)
        {
            var body = level.WaterBodies[i];
            if (!body.Enabled) continue;
            _activeBodyCount++;
            bodyParams[i] = new WaterBodyParamsGpu
            {
                ShallowColorAndClarity = new Vector4(body.ShallowColor, MathF.Max(0.25f, body.Clarity)),
                DeepColorAndWaveScale = new Vector4(body.DeepColor, MathF.Max(0f, body.WaveScale)),
                OpticalParams = new Vector4(
                    MathF.Max(0f, body.FoamThreshold),
                    MathF.Max(0f, body.FlowSpeed),
                    Math.Clamp(body.RefractionStrength, 0f, 0.25f),
                    Math.Clamp(body.Roughness, 0.02f, 0.65f)),
                SurfaceInfo = new Vector4(body.Elevation, (float)body.Kind, 1f, 0f)
            };
            if (body.Kind == WaterBodyKind.Ocean) _oceans.Add((i, body.Elevation));
        }
        _bodyParamsBuffer.SetData(bodyParams);
    }

    private void DispatchRippleSimulation(ICommandList cmd, in Render3DContext ctx)
    {
        var camPos = ctx.Camera.Position;
        var originTex = new Vector2i(
            (int)MathF.Floor((camPos.X - RippleWindowSizeMeters * 0.5f) / RippleTexelSize),
            (int)MathF.Floor((camPos.Z - RippleWindowSizeMeters * 0.5f) / RippleTexelSize));
        _currentRippleOriginXZ = new Vector2(originTex.X * RippleTexelSize, originTex.Y * RippleTexelSize);

        var prevIndex = _ripplePingPong;
        var currIndex = 1 - _ripplePingPong;
        var reset = !_rippleInitialized;

        var rainIntensity = 0f;
        if (_precipitation is { LastStats: { IsRain: true, Intensity: > 0f } pStats })
            rainIntensity = pStats.Intensity;
        else
        {
            var (isRain, intensity) = _world.ResolveWeather();
            if (isRain) rainIntensity = intensity;
        }

        var simParams = new WaterRippleSimParamsGpu
        {
            OriginTexel = originTex,
            PrevOriginTexel = reset ? originTex : _prevRippleOrigin,
            GridSize = RippleGridSize,
            InteractorCount = _wind.CurrentParams.InteractorCount,
            Reset = reset ? 1u : 0u,
            FrameIndex = (uint)ctx.FrameIndex,
            Dt = Math.Clamp(ctx.DeltaTime, 1e-4f, 0.033f),
            Time = ctx.Time,
            RainIntensity = rainIntensity,
            TexelSize = RippleTexelSize
        };

        cmd.SetComputePipeline(_rippleSimPipeline);
        cmd.PushUniforms(1, in simParams);
        cmd.SetTexture(2, _rippleTex[prevIndex], Sampler.NearestClamp);
        cmd.SetStorageBuffer(3, _wind.InteractorBuffer, writable: false);
        cmd.SetStorageTexture(4, _rippleTex[currIndex]);
        cmd.Dispatch(RippleGridSize / 8, RippleGridSize / 8);

        _ripplePingPong = currIndex;
        _prevRippleOrigin = originTex;
        _rippleInitialized = true;
    }

    private static GPUTexture CreateRippleTexture() => new()
    {
        Width = RippleGridSize,
        Height = RippleGridSize,
        Format = TextureFormat.Rg16Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };
}
