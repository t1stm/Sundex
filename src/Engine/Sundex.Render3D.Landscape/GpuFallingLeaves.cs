using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>Live diagnostics for the stateful GPU autumn falling leaves &amp; ground leaf-piles system.</summary>
public readonly record struct GpuFallingLeavesStats(
    int ActiveLeaves,
    int AirborneEstimate,
    float AutumnWeight);

/// <summary>
///     Stateful GPU autumn falling leaves &amp; ground leaf-piles system (8,192 particles in a 36×18×36 m box).
///     Bakes its own dedicated 256×256 2×2 single-leaf atlas (Oak A/B, Birch A/B) lazily on first autumn frame,
///     spawns strictly inside deciduous Oak/Birch stands, couples airborne leaves to <see cref="TurbulenceField" />,
///     piles settled leaves along terrain with footstep/gust kick-up, and renders 3D oriented leaves in
///     <see cref="DrawTransparent" />. Dispatches zero compute and zero draw calls outside Autumn.
/// </summary>
public sealed class GpuFallingLeaves : ICustomGeometry3D, IDisposable
{
    public const int ParticleCount = 8_192; // groups of 64 in both the compute and the mesh shader
    private const int ParticleStrideBytes = 48; // float3 Pos, float Seed, float3 Vel, float State, float3 Angles, uint Meta
    private const int GroupSize = 64;
    private const int AtlasSize = 256;
    private const int AtlasMipLevels = 9;
    private const float BoxSizeXZ = 36f;
    private const float BoxSizeY = 18f;
    private const float VerticalBiasMeters = 2.5f;
    private const float TeleportResetDistanceSq = 18f * 18f;

    [StructLayout(LayoutKind.Sequential)]
    private struct FallingLeafSimUniforms
    {
        public Vector4 BoxCenterAndDt;  // xyz = camPos + (0, 2.5, 0), w = dt
        public Vector4 BoxSizeAndTime;  // xyz = (36, 18, 36), w = time
        public Vector4i CountsAndFlags; // x = activeCount, y = prevActiveCount, z = flags, w = frameIndex
        public Vector4i WorldParams;    // x = worldSeed, y = vistaFeatures, z = tree line as float bits, w = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FallingLeafDrawUniforms
    {
        public Vector4 BoxCenterAndSeason; // xyz = boxCenter, w = season
        public Vector4 BoxHalfAndWeight;   // xyz = (18, 9, 18), w = leafFallWeight
        public Vector4i CountsAndSeed;     // x = activeCount, y = worldSeed, z = vistaFeatures, w = 0
    }

    private readonly World _world;
    private readonly WindField _wind;
    private readonly TurbulenceField _turbulence;
    private readonly GpuTerrain _terrain;

    private readonly ComputePipeline _bakePipeline;
    private readonly ComputePipeline _mipPipeline;
    private readonly ComputePipeline _simPipeline;
    private readonly LitPipeline _drawPipeline;
    private readonly GPUTexture _leafAtlas = CreateLeafAtlas();
    private readonly GpuOnlyBuffer _particleBuffer;

    private bool _atlasReady;
    private bool _initialized;
    private Vector3 _lastCamPos;
    private float _lastWeight;
    private int _prevActiveCount;

    // Cached current-frame draw parameters populated in Prepare.
    private int _activeCount;
    private float _leafFallWeight;
    private Vector3 _boxCenter;

    internal GpuFallingLeaves(World world, WindField wind, TurbulenceField turbulence, GpuTerrain terrain, ShaderPool shaders)
    {
        _world = world;
        _wind = wind;
        _turbulence = turbulence;
        _terrain = terrain;


        _bakePipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/autumn_leaf_bake"));
        _mipPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/autumn_leaf_mips"));
        _simPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/autumn_leaf_sim"));
        _drawPipeline = new LitPipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/autumn_leaf_draw"), [], BlendMode.Premultiplied)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.None)
        });

        _particleBuffer = new GpuOnlyBuffer(BufferUsage.Storage, ParticleCount * ParticleStrideBytes);
    }

    /// <summary>Live diagnostics for the debug overlay.</summary>
    public GpuFallingLeavesStats LastStats { get; private set; }

    internal void ResetForLevelSwitch() => _initialized = false;

    public void WarmPipelines(in PipelineWarmer3D warmer) => warmer.Compute(_simPipeline);

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var weight = Seasons.LeafFallWeight(_world.Season);
        _leafFallWeight = weight;

        var amount = weight * _world.FallingLeafAmount;
        if (amount <= 0.001f)
        {
            _activeCount = 0;
            _prevActiveCount = 0;
            _lastWeight = 0f;
            _initialized = false;
            LastStats = new GpuFallingLeavesStats(0, 0, 0f);
            return;
        }

        if (!_atlasReady)
            BakeLeafAtlas(cmd);

        var desired = Math.Clamp((int)MathF.Ceiling(ParticleCount * amount / GroupSize) * GroupSize,
            GroupSize, ParticleCount);
        _activeCount = desired;

        var camPos = ctx.Camera.Position;
        var dt = Math.Clamp(ctx.DeltaTime, 1e-4f, 0.05f);
        _boxCenter = camPos + new Vector3(0f, VerticalBiasMeters, 0f);

        var reset = !_initialized
                    || (camPos - _lastCamPos).LengthSquared > TeleportResetDistanceSq
                    || MathF.Abs(weight - _lastWeight) > 0.35f;

        var simUniforms = new FallingLeafSimUniforms
        {
            BoxCenterAndDt = new Vector4(_boxCenter, dt),
            BoxSizeAndTime = new Vector4(BoxSizeXZ, BoxSizeY, BoxSizeXZ, ctx.Time),
            CountsAndFlags = new Vector4i(
                _activeCount,
                reset ? 0 : _prevActiveCount,
                reset ? 1 : 0,
                ctx.FrameIndex),
            WorldParams = new Vector4i(_world.Seed, (int)_world.FrameFeatures,
                BitConverter.SingleToInt32Bits(_world.TreeLine), 0)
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
        cmd.SetTexture(8, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetStorageBuffer(9, _particleBuffer, writable: true);
        cmd.Dispatch(_activeCount / GroupSize);

        _lastCamPos = camPos;
        _lastWeight = weight;
        _prevActiveCount = _activeCount;
        _initialized = true;

        LastStats = new GpuFallingLeavesStats(
            ActiveLeaves: _activeCount,
            AirborneEstimate: (int)MathF.Round(_activeCount * 0.42f),
            AutumnWeight: weight);
    }

    public void DrawTransparent(ICommandList cmd, in Render3DContext ctx)
    {
        if (_activeCount <= 0 || !_atlasReady) return;

        var drawUniforms = new FallingLeafDrawUniforms
        {
            BoxCenterAndSeason = new Vector4(_boxCenter, _world.Season),
            BoxHalfAndWeight = new Vector4(BoxSizeXZ * 0.5f, BoxSizeY * 0.5f, BoxSizeXZ * 0.5f, _leafFallWeight),
            CountsAndSeed = new Vector4i(_activeCount, _world.Seed, (int)_world.FrameFeatures, 0)
        };

        cmd.SetPipeline(_drawPipeline.For(ctx));
        cmd.SetStorageBuffer(10, _particleBuffer, writable: false);
        cmd.PushUniforms(11, in drawUniforms);
        cmd.SetTexture(12, _terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(13, _terrain.VistaAtlas, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(14, _leafAtlas, Sampler.AnisotropicRepeat);
        _terrain.Groups.Particles.Draw(cmd, _activeCount / GroupSize);
    }

    private void BakeLeafAtlas(ICommandList cmd)
    {
        cmd.PushLabel("Procedural autumn leaf atlas");
        cmd.SetComputePipeline(_bakePipeline);
        cmd.SetStorageTexture(2, _leafAtlas);
        cmd.Dispatch(AtlasSize / 8, AtlasSize / 8);

        cmd.SetComputePipeline(_mipPipeline);
        for (var mip = 1; mip < AtlasMipLevels; mip++)
        {
            cmd.SetStorageTexture(2, _leafAtlas, mip);
            cmd.SetStorageTexture(3, _leafAtlas, mip - 1);
            var groups = ((AtlasSize >> mip) + 7) / 8;
            cmd.Dispatch(groups, groups);
        }

        cmd.PopLabel();
        _atlasReady = true;
    }

    private static GPUTexture CreateLeafAtlas() => new()
    {
        Width = AtlasSize,
        Height = AtlasSize,
        MipLevels = AtlasMipLevels,
        Format = TextureFormat.Rgba16Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled
    };

    public void Dispose()
    {
        _leafAtlas.Dispose();
        _particleBuffer.Dispose();
    }
}
