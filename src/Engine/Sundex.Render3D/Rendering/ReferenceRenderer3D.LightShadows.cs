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
    }

    // Per pixel, a bit per light of its cluster and the depth they were traced for.
    private const int LightShadowStride = 2 * sizeof(uint);
    private GpuOnlyBuffer? _lightShadows;
    private ComputePipeline? _lightShadowsPipeline;
    private BufferHandle _hLightShadows;
    private bool _lightShadowsActive;

    private void PrepareLightShadows(ICommandList commands, int width, int height)
    {
        var enabled = RtLightShadows && RtCacheActive;
        _lightShadowsActive = enabled && _scene.Lights.Count > 0;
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

    private void TraceLightShadows(ICommandList cmd, in PassResources res)
    {
        var lights = _scene.Lights;
        var depth = res.GetTexture(_hHiZDepth);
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
        cmd.PushConstants(new LightShadowPush
        {
            InvViewProj = _invViewProj,
            Width = (uint)depth.Width,
            Height = (uint)depth.Height,
            RecordCount = (uint)_rtScene!.RecordCount,
            MaxDistance = RtLightShadowDistance
        });
        const int rate = RenderRates.LightShadowPixels;
        cmd.Dispatch(((depth.Width + rate - 1) / rate + 7) / 8, (depth.Height + 7) / 8);
    }
}
