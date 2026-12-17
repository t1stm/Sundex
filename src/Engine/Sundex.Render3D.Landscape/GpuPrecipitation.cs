using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>Live diagnostics for the stateful GPU precipitation system.</summary>
public readonly record struct GpuPrecipitationStats(
    WeatherMode Mode,
    bool IsRain,
    float Intensity,
    int ActiveParticles,
    int MaxParticles);

/// <summary>
///     Stateful GPU rain &amp; snow precipitation system (24,576 particles in a 32×16×32 m toroidal camera box).
///     Simulates particles in <see cref="Prepare" /> coupled directly to <see cref="TurbulenceField" />,
///     and draws shadow-lit, forward-scattered flakes/streaks in <see cref="DrawTransparent" />.
///     Zero compute or draw work is dispatched when weather intensity is 0.
/// </summary>
public sealed class GpuPrecipitation : ICustomGeometry3D, IDisposable
{
    public const int ParticleCount = 24_576; // 1,536 mesh workgroups of 16 particles (384 compute groups of 64)
    private const int ParticleStrideBytes = 32; // float3 Pos, float Seed, float3 PrevPos, float Age
    private const int SimGroupSize = 64;
    private const int MeshParticlesPerGroup = 16;
    private const float TeleportResetDistanceSq = 16f * 16f;

    [StructLayout(LayoutKind.Sequential)]
    private struct PrecipSimUniforms
    {
        public Vector4 BoxCenterAndDt; // xyz = boxCenter, w = dt
        public Vector4 BoxSizeAndTime; // xyz = (32, 16, 32), w = time
        public Vector4i CountsAndFlags; // x = activeCount, y = prevActiveCount, z = flags, w = frameIndex
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrecipDrawUniforms
    {
        public Vector4 BoxCenterAndDt;      // xyz = boxCenter, w = dt
        public Vector4 BoxHalfAndIntensity; // xyz = (16, 8, 16), w = intensity
        public Vector4 CamRightAndSeason;   // xyz = cameraRight, w = season
        public Vector4 CamUpAndTime;        // xyz = cameraUp, w = time
        public Vector4i CountsAndFlags;     // x = activeCount, y = isRain, z = 0, w = 0
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly TurbulenceField _turbulence;
    private readonly GpuTerrain _terrain;

    private readonly ComputePipeline _simPipeline;
    private readonly Pipeline _drawPipeline;
    private readonly GpuOnlyBuffer _particleBuffer;

    private Vector3 _lastCamPos;
    private bool _initialized;

    internal void ResetForLevelSwitch() => _initialized = false;
    private bool _lastIsRain;
    private int _prevActiveCount;

    // Cached current-frame draw parameters populated in Prepare.
    private int _activeCount;
    private bool _isRain;
    private float _intensity;
    private Vector3 _boxCenter;
    private float _dt;

    internal GpuPrecipitation(World world, WindField wind, TurbulenceField turbulence, GpuTerrain terrain, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _turbulence = turbulence;
        _terrain = terrain;

        _simPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/precip_sim"));
        _drawPipeline = new Pipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/precip_draw"), [], BlendMode.Premultiplied)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });
        _particleBuffer = new GpuOnlyBuffer(BufferUsage.Storage, ParticleCount * ParticleStrideBytes);
    }

    /// <summary>Live diagnostics for the debug overlay.</summary>
    public GpuPrecipitationStats LastStats { get; private set; }

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var (isRain, intensity) = _world.ResolveWeather();
        _isRain = isRain;
        _intensity = intensity;

        var amount = intensity * _world.PrecipitationAmount;
        if (amount <= 0.001f)
        {
            _activeCount = 0;
            _prevActiveCount = 0;
            _initialized = false;
            LastStats = new GpuPrecipitationStats(_world.Weather, isRain, 0f, 0, ParticleCount);
            return;
        }

        // Round active count to a multiple of SimGroupSize (64) for clean compute & mesh dispatch alignment.
        var desired = Math.Clamp((int)MathF.Ceiling(ParticleCount * amount / SimGroupSize) * SimGroupSize,
            SimGroupSize, ParticleCount);
        _activeCount = desired;

        var camPos = ctx.Camera.Position;
        _dt = Math.Clamp(ctx.DeltaTime, 1e-4f, 0.05f);
        _boxCenter = camPos + new Vector3(0f, TurbulenceField.VerticalBiasMeters, 0f);

        var teleported = !_initialized
                         || _lastIsRain != isRain
                         || (camPos - _lastCamPos).LengthSquared > TeleportResetDistanceSq;
        var flags = (teleported ? 1 : 0) | (isRain ? 2 : 0);

        var simUniforms = new PrecipSimUniforms
        {
            BoxCenterAndDt = new Vector4(_boxCenter, _dt),
            BoxSizeAndTime = new Vector4(TurbulenceField.SizeXZ, TurbulenceField.SizeY, TurbulenceField.SizeXZ, ctx.Time),
            CountsAndFlags = new Vector4i(
                _activeCount,
                teleported ? 0 : _prevActiveCount,
                flags,
                ctx.FrameIndex)
        };
        var turbParams = _turbulence.CurrentParams;
        var windParams = _wind.CurrentParams;

        cmd.SetComputePipeline(_simPipeline);
        cmd.PushUniforms(1, in simUniforms);
        cmd.PushUniforms(2, in turbParams);
        cmd.PushUniforms(3, in windParams);
        cmd.SetTexture(4, _turbulence.VolumeTexture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(5, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(6, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(7, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetStorageBuffer(8, _particleBuffer, writable: true);
        cmd.Dispatch(_activeCount / SimGroupSize);

        _lastCamPos = camPos;
        _lastIsRain = isRain;
        _prevActiveCount = _activeCount;
        _initialized = true;

        LastStats = new GpuPrecipitationStats(_world.Weather, isRain, intensity, _activeCount, ParticleCount);
    }

    public void DrawTransparent(ICommandList cmd, in Render3DContext ctx)
    {
        if (_activeCount <= 0) return;

        // Extract camera right & up axes directly from the view matrix columns (matches ReferenceRenderer3D).
        var view = ctx.View;
        var camRight = new Vector3(view.M11, view.M21, view.M31);
        var camUp = new Vector3(view.M12, view.M22, view.M32);

        var drawUniforms = new PrecipDrawUniforms
        {
            BoxCenterAndDt = new Vector4(_boxCenter, _dt),
            BoxHalfAndIntensity = new Vector4(
                TurbulenceField.SizeXZ * 0.5f,
                TurbulenceField.SizeY * 0.5f,
                TurbulenceField.SizeXZ * 0.5f,
                _intensity),
            CamRightAndSeason = new Vector4(camRight, _world.Season),
            CamUpAndTime = new Vector4(camUp, ctx.Time),
            CountsAndFlags = new Vector4i(_activeCount, _isRain ? 1 : 0, 0, 0)
        };

        cmd.SetPipeline(_drawPipeline);
        cmd.SetStorageBuffer(10, _particleBuffer, writable: false);
        cmd.PushUniforms(11, in drawUniforms);
        cmd.SetTexture(12, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(13, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        cmd.DrawMeshTasks((_activeCount + MeshParticlesPerGroup - 1) / MeshParticlesPerGroup, 1, 1);
    }

    public void Dispose()
    {
        _particleBuffer.Dispose();
    }
}
