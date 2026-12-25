using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;

namespace Sundex.Render3D.Landscape;

/// <summary>16-byte aligned 3D turbulence volume uniform block shared by turbulence_sim and consumers (64 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct TurbulenceFieldParamsGpu
{
    public Vector4 OriginAndTime; // xyz = snapped world origin (m), w = time (s)
    public Vector4 InvSizeAndDt;  // xyz = (1/32, 1/16, 1/32), w = dt (s)
    public Vector4 SizeAndSeason; // xyz = (32, 16, 32), w = season [0, 4)
    public Vector4i FlagsAndSeed; // x = flags (bit 0 = active), y = worldSeed, z = vistaFeatures, w = 0
}

/// <summary>Live diagnostics for the toroidal 3D turbulence volume.</summary>
public readonly record struct TurbulenceFieldStats(
    Vector3i OriginVoxel,
    int VoxelsXZ,
    int VoxelsY,
    bool Active);

/// <summary>
///     Live toroidal 3D airflow &amp; turbulence clipmap (64×16×64 RGBA16F covering 32×16×32 m around the camera).
///     Snapped to integer voxel coordinates on CPU so world positions stay pinned to exact texels across camera motion.
///     Couples <see cref="WindField" /> with <see cref="GpuTerrain" /> slopes, seasonal canopy height profiles,
///     static obstacle convergence updrafts, coherent 3D curl eddies, and dynamic interactor wakes.
/// </summary>
public sealed class TurbulenceField : ICustomGeometry3D, IDisposable
{
    public const int GridXZ = 64;
    public const int GridY = 16;
    public const float SizeXZ = 32f;  // 0.5 m / voxel
    public const float SizeY = 16f;   // 1.0 m / voxel
    public const float VerticalBiasMeters = 2f; // [-6..+10 m] around camera for falling precipitation headroom

    [StructLayout(LayoutKind.Sequential)]
    private struct TurbSimPush
    {
        public Vector4i OriginVoxel;     // xyz = origin voxel, w = reset flag (0/1)
        public Vector4i PrevOriginVoxel; // xyz = prev origin voxel, w = 0
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly GpuTerrain _terrain;
    private readonly ComputePipeline _simPipeline;

    // Ping-ponged 64x16x64 RGBA16F 3D airflow volumes (~512 KiB each, ~1 MiB total).
    private readonly GPUTexture[] _volumes = [CreateVolumeTexture(), CreateVolumeTexture()];

    private Vector3i _prevOriginVoxel;
    private int _pingPong;
    private bool _initialized;

    internal TurbulenceField(World world, WindField wind, GpuTerrain terrain, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _terrain = terrain;
        _simPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/turbulence_sim"));
    }

    /// <summary>Current frame's live 64×16×64 RGBA16F 3D turbulence volume after <see cref="Prepare" />.</summary>
    public GPUTexture VolumeTexture => _volumes[_pingPong];

    /// <summary>Current frame's packed 3D turbulence parameters uniform struct.</summary>
    internal TurbulenceFieldParamsGpu CurrentParams { get; private set; }

    /// <summary>Live diagnostics for the debug overlay.</summary>
    public TurbulenceFieldStats LastStats { get; private set; }

    internal void ResetForLevelSwitch() => _initialized = false;

    private float _elapsed;

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var camPos = ctx.Camera.Position;
        _elapsed += ctx.DeltaTime;
        if (ctx.SimpleShading && _initialized && (ctx.FrameIndex & 1) == 0) return; // the wind's turn
        var dt = Math.Clamp(_elapsed, 1e-4f, 0.05f);
        _elapsed = 0f;

        const float voxelXZ = SizeXZ / GridXZ;
        const float voxelY = SizeY / GridY;
        var originVoxel = new Vector3i(
            (int)MathF.Floor((camPos.X - SizeXZ * 0.5f) / voxelXZ),
            (int)MathF.Floor((camPos.Y - SizeY * 0.5f + VerticalBiasMeters) / voxelY),
            (int)MathF.Floor((camPos.Z - SizeXZ * 0.5f) / voxelXZ));
        var originWorld = new Vector3(
            originVoxel.X * voxelXZ,
            originVoxel.Y * voxelY,
            originVoxel.Z * voxelXZ);

        var prevIndex = _pingPong;
        var currIndex = 1 - _pingPong;
        var reset = !_initialized;

        var turbParams = new TurbulenceFieldParamsGpu
        {
            OriginAndTime = new Vector4(originWorld, ctx.Time),
            InvSizeAndDt = new Vector4(1f / SizeXZ, 1f / SizeY, 1f / SizeXZ, dt),
            SizeAndSeason = new Vector4(SizeXZ, SizeY, SizeXZ, _world.Season),
            FlagsAndSeed = new Vector4i(1, _world.Seed, (int)_world.FrameFeatures, 0)
        };
        CurrentParams = turbParams;

        var windParams = _wind.CurrentParams;
        var push = new TurbSimPush
        {
            OriginVoxel = new Vector4i(originVoxel.X, originVoxel.Y, originVoxel.Z, reset ? 1 : 0),
            PrevOriginVoxel = reset
                ? new Vector4i(originVoxel.X, originVoxel.Y, originVoxel.Z, 0)
                : new Vector4i(_prevOriginVoxel.X, _prevOriginVoxel.Y, _prevOriginVoxel.Z, 0)
        };

        cmd.SetComputePipeline(_simPipeline);
        cmd.PushUniforms(1, in turbParams);
        cmd.PushUniforms(2, in windParams);
        cmd.SetTexture(3, _volumes[prevIndex], Sampler.LinearMipmapRepeat);
        cmd.SetTexture(4, _wind.Cascade0Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(5, _wind.Cascade1Texture, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(6, _wind.ObstacleMaskTexture, Sampler.LinearClamp);
        cmd.SetTexture(7, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(8, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetStorageBuffer(9, _wind.InteractorBuffer, writable: false);
        cmd.SetStorageTexture(10, _volumes[currIndex]);
        cmd.PushConstants(in push);
        cmd.Dispatch(GridXZ / 8, GridY / 4, GridXZ / 8);

        _pingPong = currIndex;
        _prevOriginVoxel = originVoxel;
        _initialized = true;
        LastStats = new TurbulenceFieldStats(originVoxel, GridXZ, GridY, Active: true);
    }

    private static GPUTexture CreateVolumeTexture() => new()
    {
        Width = GridXZ,
        Height = GridY,
        DepthOrLayers = GridXZ,
        Dimension = TextureDimension.Texture3D,
        Format = TextureFormat.Rgba16Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    public void Dispose()
    {
        foreach (var v in _volumes) v.Dispose();
    }
}
