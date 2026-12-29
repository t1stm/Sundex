using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Ray-traced shadows for the point and spot lights, on the opaque surfaces in view. They need
    ///     <see cref="RtGiQuality" /> on, as they trace the same scene. The first 32 lights of a cluster cast them.
    /// </summary>
    public bool RtLightShadows { get; set; } = true;

    /// <summary>
    ///     Makes the edges of <see cref="RtLightShadows" /> softer the further they are from what casts them, for the four
    ///     lights that light the surroundings most. 1 is what a bulb of 10 cm gives and 0 keeps every edge hard. It needs the
    ///     final gather (<see cref="RtGiQuality" />).
    /// </summary>
    public float RtLightShadowSoftness { get; set; }

    /// <summary>
    ///     Shadows for the point and spot lights from shadow maps, for when no rays are traced
    ///     (<see cref="RtGiQuality" /> is off). They look close to the ray-traced ones, but trees in them don't sway, and only
    ///     the <see cref="LightShadowCubes.MaxLights" /> lights nearest the camera cast them.
    /// </summary>
    public bool LightShadowMaps { get; set; } = true;

    /// <summary>
    ///     Geometry this close to a point or spot light, in meters, doesn't block it, so a light inside a lantern still
    ///     shines out of it. Bounced light uses it too.
    /// </summary>
    public float RtLightSourceRadius { get; set; } = 0.3f;

    /// <summary>How far from the camera those shadows reach, in meters. They fade out over the last fifth.</summary>
    public float RtLightShadowDistance { get; set; } = 250f;

    [StructLayout(LayoutKind.Sequential)]
    private struct LightShadowPush
    {
        public Matrix4 InvViewProj;
        public uint Width, Height, RecordCount;
        public float MaxDistance;
        public Vector4i SoftLights;
        public Vector4 SoftRadii;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SoftShadowInfo
    {
        public Matrix4 ViewProj;
        public Matrix4 InvViewProj;
        public Matrix4 PrevViewProj;
        public Matrix4 PrevInvViewProj;
        public Vector4i SoftLights;
        public Vector4i PrevSoftLights;
        public uint Width, Height, FrameIndex, HistoryValid;
        public float MaxDistance, SearchReach, MaxHistory, DeltaTime;
    }

    // Per pixel, a bit per light of its cluster and the depth they were traced for.
    private const int LightShadowStride = 2 * sizeof(uint);
    private GpuOnlyBuffer? _lightShadows;
    private ComputePipeline? _lightShadowsPipeline;
    private ComputePipeline? _lightShadowLookup;
    private BufferHandle _hLightShadows;
    private bool _lightShadowsActive; // either of the next two
    private bool _lightShadowsTraced;
    private bool _lightMapsActive;
    private float _lightShadowReach;
    private LightShadowCubes? _lightMaps;
    private TextureHandle _hLightMaps;

    // Per pixel and softened light, a byte for the width of its shadow's edge and one for how much of it is lit.
    private const int SoftShadowStride = 2 * sizeof(uint);
    private const int SoftShadowHistoryStride = 4 * sizeof(uint);
    private const float SoftShadowHistorySeconds = 0.14f;
    private const float SoftShadowMaxHistory = 8f;
    private readonly SoftShadowLights _softLights = new();
    private GpuOnlyBuffer? _softShadows;
    private readonly GpuOnlyBuffer?[] _softShadowHistory = new GpuOnlyBuffer?[2];
    private int _softShadowHistorySlot;
    private int _softShadowHistoryFrame = -2;
    private Matrix4 _softShadowPrevInvViewProj = Matrix4.Identity;
    private Vector4i _prevSoftLights = new(-1);
    private BufferHandle _hSoftShadows;
    private bool _softShadowsActive;
    private ComputePipeline? _softShadowsPipeline;

    [StructLayout(LayoutKind.Sequential)]
    private struct LightShadowInfo
    {
        public Matrix4 InvViewProj;
        public float MaxDistance, NearPlane, Resolution, Pad;
    }

    private void PrepareLightShadows(ICommandList commands, Vector3 cameraPosition, int width, int height)
    {
        var traced = RtLightShadows && RtCacheActive;
        var mapped = LightShadowMaps && !RtCacheActive;
        var enabled = traced || mapped;
        _lightShadowsActive = enabled && _scene.Lights.Count > 0;
        _lightShadowsTraced = traced && _lightShadowsActive;
        _lightMapsActive = mapped && _lightShadowsActive;
        _lightShadowReach = RtLightShadowDistance;
        if (!mapped)
        {
            _lightMaps?.Dispose();
            _lightMaps = null;
        }
        if (_lightMapsActive)
        {
            _lightMaps ??= new LightShadowCubes(_shaders.LightShadowMap);
            _lightShadowReach = _lightMaps.Prepare(_scene, cameraPosition, RtLightShadowDistance, RtLightSourceRadius, MeshDetail,
                SimpleShading ? RenderRates.SimpleLightShadowMapDraws : RenderRates.LightShadowMapDraws);
        }
        // Only the final gather has the surfaces' directions, along which the edges are softened.
        _softShadowsActive = _lightShadowsTraced && RtLightShadowSoftness > 0f && RtFinalGatherActive;
        PrepareSoftShadows(commands, cameraPosition, width, height);
        if (!enabled)
        {
            _lightShadows?.Dispose();
            _lightShadows = null;
        }
        if (!_lightShadowsActive) return;

        var size = width * height * LightShadowStride;
        if (_lightShadows is not null && _lightShadows.Capacity == size) return;
        _lightShadows?.Dispose();
        _lightShadows = new GpuOnlyBuffer(BufferUsage.Storage, size);
        // Filling it also gives it the device address that the frame data hands to the lit shaders.
        commands.FillBuffer(_lightShadows, 0, size, uint.MaxValue);
    }

    private void PrepareSoftShadows(ICommandList commands, Vector3 cameraPosition, int width, int height)
    {
        var size = _softShadowsActive ? width * height * SoftShadowStride : 0;
        var historySize = _softShadowsActive ? width * height * SoftShadowHistoryStride : 0;
        if (_softShadows is not null && _softShadows.Capacity != size)
        {
            DisposeSoftShadows();
        }
        if (!_softShadowsActive)
        {
            _softLights.Clear();
            _softShadowHistoryFrame = -2;
            return;
        }
        _softLights.Update(_scene.Lights.Bounds, _scene.Lights.Shades, cameraPosition, MathF.Min(RtLightShadowSoftness, 2f), _dt);
        if (_softShadows is not null) return;
        _softShadows = new GpuOnlyBuffer(BufferUsage.Storage, size);
        // All lit, for the pixels that aren't traced.
        commands.FillBuffer(_softShadows, 0, size, uint.MaxValue);
        for (var i = 0; i < 2; i++)
        {
            _softShadowHistory[i] = new GpuOnlyBuffer(BufferUsage.Storage, historySize);
            commands.FillBuffer(_softShadowHistory[i]!, 0, historySize, 0u);
        }
        _softShadowHistoryFrame = -2;
    }

    private void DisposeSoftShadows()
    {
        _softShadows?.Dispose();
        _softShadows = null;
        for (var i = 0; i < 2; i++)
        {
            _softShadowHistory[i]?.Dispose();
            _softShadowHistory[i] = null;
        }
        _softShadowHistoryFrame = -2;
    }

    private void LookUpLightShadows(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        var depth = res.GetTexture(_hHiZDepth);
        cmd.SetComputePipeline(_lightShadowLookup ??= new ComputePipeline(_shaders.LightShadows));
        cmd.SetStorageBuffer(3, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(5, lights.ClusterCountsBuffer, writable: false);
        cmd.SetStorageBuffer(6, lights.ClusterIndicesBuffer, writable: false);
        cmd.PushUniforms(8, in _frameData);
        cmd.PushUniforms(10, new LightShadowInfo
        {
            InvViewProj = _invViewProj,
            MaxDistance = _lightShadowReach,
            NearPlane = _lightMaps!.NearPlane,
            Resolution = LightShadowCubes.Resolution
        });
        cmd.SetTexture(11, depth, Sampler.NearestClamp);
        cmd.SetTexture(12, _lightMaps.Maps, Sampler.ShadowCompare);
        cmd.SetStorageBuffer(13, _lightMaps.MapOfLight, writable: false);
        cmd.SetStorageBuffer(14, _lightShadows!, writable: true);
        DispatchLightShadows(cmd, depth);
    }

    private void TraceLightShadows(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        var depth = res.GetTexture(_hSurfaceDepth);
        cmd.SetComputePipeline(_lightShadowsPipeline ??= new ComputePipeline(_shaders.RtLightShadows) { FixedSubgroupSize = true });
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtLightTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.SetStorageBuffer(3, lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, lights.ShadeBuffer, writable: false);
        cmd.SetStorageBuffer(5, lights.ClusterCountsBuffer, writable: false);
        cmd.SetStorageBuffer(6, lights.ClusterIndicesBuffer, writable: false);
        cmd.SetTexture(7, depth, Sampler.NearestClamp);
        cmd.PushUniforms(8, in _frameData);
        cmd.SetStorageBuffer(9, _lightShadows!, writable: true);
        // Without softened lights nothing uses it, but the shader still names it.
        cmd.SetStorageBuffer(10, _softShadowsActive ? _softShadows! : _lightShadows!, writable: true);
        cmd.PushConstants(new LightShadowPush
        {
            InvViewProj = _invViewProj,
            Width = (uint)depth.Width,
            Height = (uint)depth.Height,
            RecordCount = (uint)_rtScene!.RecordCount,
            MaxDistance = RtLightShadowDistance,
            SoftLights = _softLights.Lights,
            SoftRadii = _softLights.Radii
        });
        DispatchLightShadows(cmd, depth);
    }

    private void SoftenLightShadows(ICommandList cmd, in PassResources res)
    {
        var depth = res.GetTexture(_hSurfaceDepth);
        var radii = _softLights.Radii;
        var prevSlot = _softShadowHistorySlot;
        _softShadowHistorySlot ^= 1;
        var historyValid = _softShadowHistoryFrame == _frameIndex - 1;
        cmd.SetComputePipeline(_softShadowsPipeline ??= new ComputePipeline(_shaders.RtSoftLightShadows));
        cmd.PushUniforms(1, new SoftShadowInfo
        {
            ViewProj = _viewProj,
            InvViewProj = _invViewProj,
            PrevViewProj = _prevViewProj,
            PrevInvViewProj = historyValid ? _softShadowPrevInvViewProj : _invViewProj,
            SoftLights = _softLights.Lights,
            PrevSoftLights = historyValid ? _prevSoftLights : _softLights.Lights,
            Width = (uint)depth.Width,
            Height = (uint)depth.Height,
            FrameIndex = (uint)_frameIndex,
            HistoryValid = historyValid ? 1u : 0u,
            MaxDistance = RtLightShadowDistance,
            SearchReach = MathF.Min(5f * MathF.Max(MathF.Max(radii.X, radii.Y), MathF.Max(radii.Z, radii.W)), 0.25f),
            MaxHistory = MathF.Min(1f / RtRadianceCache.SettledAlpha(_rtDt, SoftShadowHistorySeconds), SoftShadowMaxHistory),
            DeltaTime = _rtDt
        });
        cmd.SetTexture(7, depth, Sampler.NearestClamp);
        cmd.PushUniforms(8, in _frameData);
        cmd.PushUniforms(9, _scene.Lights.Changes.Current);
        cmd.SetStorageBuffer(10, _softShadows!, writable: true);
        cmd.SetStorageBuffer(11, _softShadowHistory[prevSlot]!, writable: false);
        cmd.SetStorageBuffer(12, _softShadowHistory[_softShadowHistorySlot]!, writable: true);
        DispatchLightShadows(cmd, depth);
        _softShadowPrevInvViewProj = _invViewProj;
        _prevSoftLights = _softLights.Lights;
        _softShadowHistoryFrame = _frameIndex;
    }

    private static void DispatchLightShadows(ICommandList cmd, GPUTexture depth)
    {
        const int rate = RenderRates.LightShadowPixels;
        cmd.Dispatch(((depth.Width + rate - 1) / rate + 7) / 8, (depth.Height + 7) / 8);
    }
}
