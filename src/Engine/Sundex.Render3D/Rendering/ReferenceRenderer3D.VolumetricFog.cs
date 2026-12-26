using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    // Must match r3d_fog.slang.
    private const int FogSlices = 64;
    private const int FogTilesPerRow = 8;

    // Seconds for the sun's shadows in the fog to settle, over the 8 frames of FogJitter and more.
    private const float FogSettleSeconds = 0.27f;
    // How much of its light the haze keeps where the sun doesn't reach it: what comes from the sky.
    private const float ShadedHaze = 0.35f;

    [StructLayout(LayoutKind.Sequential)]
    private struct FogInfo
    {
        public Vector3 Jitter;
        public float Blend, LampStrength, ShadedHaze, LampMapNear, LampMapResolution, SunShadows, Pad0, Pad1, Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FogLampInfo
    {
        public Vector3 Jitter;
        public float Blend, DeltaTime;
        public uint RecordCount, Pad0, Pad1;
    }

    // How much of the lamps' light reaches each cell, traced, in cells twice as large each way.
    private readonly GPUTexture?[] _fogLamps = new GPUTexture?[2];
    private ComputePipeline? _fogLampRays;
    private int _fogLampFrame = -2;

    [StructLayout(LayoutKind.Sequential)]
    private struct FogSkyPush
    {
        public float Blend;
        public uint RecordCount, FrameIndex;
    }

    // Seconds for a single ray per cell and frame to even out. What it finds only changes with doors and buildings.
    private const float FogSkySettleSeconds = 1f;

    // How much of the sky each cell sees, traced, in cells twice as large each way.
    private readonly GPUTexture?[] _fogSky = new GPUTexture?[2];
    private ComputePipeline? _fogSkyRays;
    private int _fogSkyFrame = -2;

    // Traced lamp shadows come with the acceleration structure that these rays need.
    private bool FogLampsTraced => _fog is not null && _lightShadowsTraced && Atmosphere.FogLampStrength > 0f;

    // How much of the sun reaches each cell, now and in the last frame.
    private readonly GPUTexture?[] _fogSun = new GPUTexture?[2];
    private GPUTexture? _fog; // the slices side by side: light scattered to the camera, and what passes of the light behind
    private TextureHandle _hFog;
    // By what lights the lamps' beams (nothing, shadow maps, rays), then the same with rays to the sky.
    private readonly ComputePipeline?[] _fogPipelines = new ComputePipeline?[6];
    private Scene3DData? _fogScene;
    private int _fogFrame = -2;

    // The volume as the shaders get it: its bindless index plus one, or 0.
    private uint FogTexture => _fog is { BindlessIndex: >= 0 } ? (uint)_fog.BindlessIndex + 1u : 0u;

    // Each frame looks for the sun at another corner of a cube in every cell. All cells use the same one, so there is no
    // grain. After 8 frames every corner had its turn, with those that follow each other far apart.
    internal static Vector3 FogJitter(int frame)
    {
        ReadOnlySpan<byte> corners = [0, 7, 3, 4, 5, 2, 6, 1];
        var corner = corners[frame & 7];
        return new Vector3(0.25f + 0.5f * (corner & 1), 0.25f + 0.5f * (corner >> 1 & 1), 0.25f + 0.5f * (corner >> 2));
    }

    private void PrepareFog()
    {
        var settings = Atmosphere;
        var quality = settings is { Enabled: true, HazeDensity: > 0f } or { Enabled: true, ValleyHaze.X: > 0f } && !SimpleShading && !RtOverridesHdr
            ? settings.VolumetricFog
            : FogVolume.Off;
        var cells = quality switch
        {
            FogVolume.Coarse => new Vector2i(80, 45),
            FogVolume.Fine => new Vector2i(160, 90),
            _ => Vector2i.Zero
        };
        if (_fogSun[0] is { } sun ? sun.Width == cells.X : cells.X == 0)
        {
            PrepareFogLamps(cells);
            PrepareFogSky(cells);
            return;
        }
        DisposeFog();
        if (cells.X == 0) return;
        for (var i = 0; i < 2; i++)
            _fogSun[i] = CreateFogCells(cells.X, cells.Y, FogSlices, TextureFormat.R16Float);
        _fog = CreateGtaoTexture(cells.X * FogTilesPerRow, cells.Y * (FogSlices / FogTilesPerRow), format: TextureFormat.Rgba16Float);
        _device.RegisterBindless(_fog);
        _fogFrame = -2;
        PrepareFogLamps(cells);
        PrepareFogSky(cells);
    }

    private void PrepareFogLamps(Vector2i cells)
    {
        if (_fogLamps[0] is not null == FogLampsTraced) return;
        for (var i = 0; i < 2; i++)
        {
            _fogLamps[i]?.Dispose();
            _fogLamps[i] = FogLampsTraced ? CreateFogCells((cells.X + 1) / 2, (cells.Y + 1) / 2, FogSlices / 2, TextureFormat.Rg16Float) : null;
        }
        _fogLampFrame = -2;
    }

    private void PrepareFogSky(Vector2i cells)
    {
        var traced = _fog is not null && RtCacheActive;
        if (_fogSky[0] is not null == traced) return;
        for (var i = 0; i < 2; i++)
        {
            _fogSky[i]?.Dispose();
            _fogSky[i] = traced ? CreateFogCells((cells.X + 1) / 2, (cells.Y + 1) / 2, FogSlices / 2, TextureFormat.R16Float) : null;
        }
        _fogSkyFrame = -2;
    }

    private static GPUTexture CreateFogCells(int width, int height, int slices, TextureFormat format) => new()
    {
        Width = width,
        Height = height,
        DepthOrLayers = slices,
        Dimension = TextureDimension.Texture3D,
        Format = format,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    private void DisposeFog()
    {
        for (var i = 0; i < 2; i++)
        {
            _fogSun[i]?.Dispose();
            _fogSun[i] = null;
            _fogLamps[i]?.Dispose();
            _fogLamps[i] = null;
            _fogSky[i]?.Dispose();
            _fogSky[i] = null;
        }
        _fog?.Dispose();
        _fog = null;
    }

    private void AddFogPass(PassState state)
    {
        if (_fog is null) return;
        _hFog = _graph.Import(_fog);
        if (FogLampsTraced)
        {
            _graph.AddPass("RT_FogLamps", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hRtLightTlas);
                    b.Read(r._hRtRecords, BufferAccess.Storage);
                    b.Read(r._hClusterCounts);
                    b.Read(r._hClusterIndices);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.TraceFogLamps(cmd, res));
        }
        if (_fogSky[0] is not null)
        {
            _graph.AddPass("RT_FogSky", state,
                static (ref b, in s) =>
                {
                    s.Renderer.ReadReflectedScene(ref b);
                    b.SideEffects();
                },
                static (cmd, in res, in s) => s.Renderer.TraceFogSky(cmd, res));
        }
        _graph.AddPass("VolumetricFog", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hShadow);
                if (r._frameData.MacroShadowTexture != 0) b.Read(r._hMacroShadow);
                if (r._lightMapsActive) b.Read(r._hLightMaps);
                b.Read(r._hClusterCounts);
                b.Read(r._hClusterIndices);
                if (r._scene.Probes.Count > 0)
                {
                    b.Read(r._hProbeClusterCounts);
                    b.Read(r._hProbeClusterIndices);
                }
                b.Write(r._hFog);
            },
            static (cmd, in res, in s) => s.Renderer.DispatchFog(cmd, res));
    }

    private float FogBlend(bool hasHistory) =>
        hasHistory ? Math.Clamp(1f - MathF.Exp(-_dt / FogSettleSeconds), 0.04f, 0.25f) : 1f;

    private void TraceFogSky(ICommandList cmd, in PassResources res)
    {
        var (now, before) = (_fogSky[_frameIndex & 1]!, _fogSky[~_frameIndex & 1]!);
        cmd.SetComputePipeline(_fogSkyRays ??= new ComputePipeline(_shaders.RtFogSky) { FixedSubgroupSize = true });
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.PushUniforms(8, in _frameData);
        cmd.SetTexture(11, before, Sampler.LinearClamp);
        cmd.SetStorageTexture(12, now);
        cmd.PushConstants(new FogSkyPush
        {
            // DispatchFog, which comes after, still has the scene of the last frame.
            Blend = _fogSkyFrame == _frameIndex - 1 && ReferenceEquals(_fogScene, _scene)
                ? Math.Clamp(1f - MathF.Exp(-_dt / FogSkySettleSeconds), 0.01f, 0.25f)
                : 1f,
            RecordCount = (uint)_rtScene!.RecordCount,
            FrameIndex = (uint)_frameIndex
        });
        cmd.Dispatch((now.Width + 3) / 4, (now.Height + 3) / 4, FogSlices / 2 / 4);
        _fogSkyFrame = _frameIndex;
    }

    private void TraceFogLamps(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        var (now, before) = (_fogLamps[_frameIndex & 1]!, _fogLamps[~_frameIndex & 1]!);
        cmd.SetComputePipeline(_fogLampRays ??= new ComputePipeline(_shaders.RtFogLamps) { FixedSubgroupSize = true });
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtLightTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.SetStorageBuffer(3, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, lights.ShadeBuffer, writable: false);
        cmd.SetStorageBuffer(5, lights.ClusterCountsBuffer, writable: false);
        cmd.SetStorageBuffer(6, lights.ClusterIndicesBuffer, writable: false);
        cmd.PushUniforms(8, in _frameData);
        cmd.PushUniforms(9, lights.Changes.Current);
        cmd.PushUniforms(10, new FogLampInfo
        {
            Jitter = FogJitter(_frameIndex),
            // DispatchFog, which comes after, still has the scene of the last frame.
            Blend = FogBlend(_fogLampFrame == _frameIndex - 1 && ReferenceEquals(_fogScene, _scene)),
            DeltaTime = _rtDt,
            RecordCount = (uint)_rtScene!.RecordCount
        });
        cmd.SetTexture(11, before, Sampler.LinearClamp);
        cmd.SetStorageTexture(12, now);
        cmd.Dispatch((now.Width + 3) / 4, (now.Height + 3) / 4, FogSlices / 2 / 4);
        _fogLampFrame = _frameIndex;
    }

    private void DispatchFog(ICommandList cmd, in PassResources res)
    {
        var hasHistory = _fogFrame == _frameIndex - 1 && ReferenceEquals(_fogScene, _scene);
        _fogFrame = _frameIndex;
        _fogScene = _scene;
        var (now, before) = (_fogSun[_frameIndex & 1]!, _fogSun[~_frameIndex & 1]!);

        // Without shadows the lamps' light would pass through walls, so then there is none in the fog.
        var skyTraced = _fogSky[0] is not null;
        ref var pipeline = ref _fogPipelines[(_lightMapsActive ? 1 : FogLampsTraced ? 2 : 0) + (skyTraced ? 3 : 0)];
        cmd.SetComputePipeline(pipeline ??= new ComputePipeline(_shaders.VolumetricFog, default(ShaderConstants)
            .With("LampShadows", _lightMapsActive).With("LampRays", !_lightMapsActive && FogLampsTraced).With("SkyRays", skyTraced)));
        BindLighting(cmd, res);
        cmd.PushUniforms(8, in _frameData);
        cmd.PushUniforms(10, new FogInfo
        {
            Jitter = FogJitter(_frameIndex),
            Blend = FogBlend(hasHistory),
            LampStrength = MathF.Max(Atmosphere.FogLampStrength, 0f),
            ShadedHaze = ShadedHaze,
            LampMapNear = _lightMapsActive ? _lightMaps!.NearPlane : 0f,
            LampMapResolution = LightShadowCubes.Resolution,
            SunShadows = SunShadowDistance > 0f ? 1f : 0f
        });
        cmd.SetTexture(11, before, Sampler.LinearClamp);
        cmd.SetStorageTexture(12, now);
        cmd.SetStorageTexture(13, res.GetTexture(_hFog));
        // The shader names these four without the lamps and the sky as well, so they need something of the right kind.
        cmd.SetTexture(14, _lightMapsActive ? _lightMaps!.Maps : res.GetTexture(_hShadow), Sampler.ShadowCompare);
        if (_lightMapsActive) cmd.SetStorageBuffer(15, _lightMaps!.MapOfLight, writable: false);
        else cmd.SetStorageBuffer(15, _scene.Lights.BoundsBuffer, writable: false);
        cmd.SetTexture(16, FogLampsTraced ? _fogLamps[_frameIndex & 1]! : before, Sampler.LinearClamp);
        cmd.SetTexture(17, skyTraced ? _fogSky[_frameIndex & 1]! : before, Sampler.LinearClamp);
        cmd.Dispatch((now.Width + 7) / 8, (now.Height + 7) / 8);
    }
}
