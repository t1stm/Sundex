using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>
///     Phase 6 per-pixel final gather + spatiotemporal SVGF denoiser (optional Tier-2 RTGI upgrade).
///     Traces 1 cosine-weighted RayQuery ray per half-res (checkerboard) or full-res pixel terminating into
///     the Phase 5 world-space radiance cache, temporally accumulates with plane-distance + normal + foliage
///     history guards, runs a 3-iteration edge-stopping à-trous wavelet filter, and bilaterally upsamples
///     (in half-res mode) into a persistent bindless full-res indirect GI texture read by OpaqueForward.
/// </summary>
public sealed class RtFinalGather : IDisposable
{
    private readonly ComputePipeline[] _gatherPipelines;
    private readonly ComputePipeline _temporalPipeline;
    private readonly ComputePipeline _atrousPipeline;
    private readonly ComputePipeline _upsamplePipeline;

    private GPUTexture? _normalRoughnessResolved;
    private GPUTexture? _indirectGi;
    private GPUTexture? _rawGather;
    private readonly GPUTexture?[] _temporalIndirect = new GPUTexture?[2];
    private readonly GPUTexture?[] _temporalMoments = new GPUTexture?[2];
    private readonly GPUTexture?[] _depthNormal = new GPUTexture?[2];
    private GPUTexture? _atrousPing;
    private GPUTexture? _atrousPong;

    private int _fullWidth;
    private int _fullHeight;
    private int _traceWidth;
    private int _traceHeight;
    private bool _halfRes;
    private int _currSlot;
    private bool _historyValid;
    private Matrix4 _prevInvViewProj = Matrix4.Identity;
    private uint _prevFrameIndex;
    private bool _disposed;

    internal RtFinalGather(Render3DShaders shaders)
    {
        _gatherPipelines = RtRadianceCache.CreateBouncePipelines(shaders.RtFinalGather);
        _temporalPipeline = new ComputePipeline(shaders.RtDenoiseTemporal);
        _atrousPipeline = new ComputePipeline(shaders.RtDenoiseAtrous);
        _upsamplePipeline = new ComputePipeline(shaders.RtBilateralUpsample);
    }

    public bool IsAllocated => _indirectGi is not null && _normalRoughnessResolved is not null;
    public int FullWidth => _fullWidth;
    public int FullHeight => _fullHeight;
    public int TraceWidth => _traceWidth;
    public int TraceHeight => _traceHeight;
    public bool HalfRes => _halfRes;

    public GPUTexture NormalRoughnessResolved => _normalRoughnessResolved!;
    public GPUTexture IndirectGi => _indirectGi!;
    public GPUTexture RawGather => _rawGather!;
    public GPUTexture CurrIndirect => _temporalIndirect[_currSlot]!;
    public GPUTexture PrevIndirect => _temporalIndirect[_currSlot ^ 1]!;
    public GPUTexture CurrMoments => _temporalMoments[_currSlot]!;
    public GPUTexture PrevMoments => _temporalMoments[_currSlot ^ 1]!;
    public GPUTexture CurrDepthNormal => _depthNormal[_currSlot]!;
    public GPUTexture PrevDepthNormal => _depthNormal[_currSlot ^ 1]!;
    public GPUTexture AtrousPing => _atrousPing!;
    public GPUTexture AtrousPong => _atrousPong!;

    public int IndirectGiBindlessIndex => _indirectGi?.BindlessIndex ?? -1;
    public int NormalRoughnessBindlessIndex => _normalRoughnessResolved?.BindlessIndex ?? -1;

    /// <summary>Invalidates temporal history (called when disabled, resized, or switching trace resolution).</summary>
    public void InvalidateHistory() => _historyValid = false;

    /// <summary>
    ///     Ensures persistent full-res and trace-res targets match the active viewport and quality mode,
    ///     registers the full-res textures in the global bindless table, and flips the ping-pong history slot.
    /// </summary>
    public void BeginFrame(IGraphicsDevice device, int fullWidth, int fullHeight, bool halfRes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var traceW = halfRes ? Math.Max(1, (fullWidth + 1) >> 1) : Math.Max(1, fullWidth);
        var traceH = halfRes ? Math.Max(1, (fullHeight + 1) >> 1) : Math.Max(1, fullHeight);

        if (_normalRoughnessResolved is null || _fullWidth != fullWidth || _fullHeight != fullHeight)
        {
            _normalRoughnessResolved?.Dispose();
            _indirectGi?.Dispose();

            _normalRoughnessResolved = new GPUTexture
            {
                Width = fullWidth,
                Height = fullHeight,
                Format = TextureFormat.Rgba16Float,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            _indirectGi = new GPUTexture
            {
                Width = fullWidth,
                Height = fullHeight,
                Format = TextureFormat.Rgba16Float,
                Usage = TextureUsage.Storage | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };

            device.RegisterBindless(_normalRoughnessResolved);
            device.RegisterBindless(_indirectGi);

            _fullWidth = fullWidth;
            _fullHeight = fullHeight;
            _historyValid = false;
        }

        if (_rawGather is null || _traceWidth != traceW || _traceHeight != traceH || _halfRes != halfRes)
        {
            DisposeTraceTargets();

            _rawGather = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
            for (var i = 0; i < 2; i++)
            {
                _temporalIndirect[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
                _temporalMoments[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
                _depthNormal[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba32Float);
            }
            _atrousPing = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
            _atrousPong = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);

            _traceWidth = traceW;
            _traceHeight = traceH;
            _halfRes = halfRes;
            _historyValid = false;
        }

        _currSlot ^= 1;
    }

    public void DispatchFinalGather<TFrameData>(
        ICommandList cmd,
        GpuAccelerationStructure tlas,
        GpuBuffer records,
        GpuBuffer materials,
        GpuBuffer lightBounds,
        GpuBuffer lightShades,
        GpuBuffer lightGrid,
        GPUTexture skyLut,
        GPUTexture depthTex,
        GPUTexture shadowMap,
        in TFrameData frameData,
        in Matrix4 invViewProj,
        uint frameIndex,
        uint recordCount,
        bool atmosphereEnabled,
        bool useShadowMap,
        bool cacheDirectLight,
        float darkness,
        float rayTMax = 180f)
        where TFrameData : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        cmd.SetComputePipeline(_gatherPipelines[RtRadianceCache.BouncePipeline(useShadowMap, cacheDirectLight)]);
        cmd.SetAccelerationStructure(0, tlas);
        cmd.SetStorageBuffer(1, records, writable: false);
        cmd.SetStorageBuffer(2, materials, writable: false);
        cmd.SetStorageBuffer(3, lightBounds, writable: false);
        cmd.SetStorageBuffer(4, lightShades, writable: false);
        cmd.SetTexture(5, skyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(6, depthTex, Sampler.NearestClamp);
        cmd.SetTexture(7, _normalRoughnessResolved!, Sampler.NearestClamp);
        cmd.PushUniforms(8, in frameData);
        cmd.SetStorageTexture(9, _rawGather!);
        cmd.SetTexture(10, shadowMap, Sampler.ShadowCompare);
        cmd.SetStorageBuffer(11, lightGrid, writable: false);
        cmd.PushConstants(new FinalGatherPush
        {
            InvViewProj = invViewProj,
            FullWidth = (uint)_fullWidth,
            FullHeight = (uint)_fullHeight,
            TraceWidth = (uint)_traceWidth,
            TraceHeight = (uint)_traceHeight,
            FrameIndex = frameIndex,
            RecordCount = recordCount,
            AtmosphereEnabled = atmosphereEnabled ? 1u : 0u,
            HalfRes = _halfRes ? 1u : 0u,
            RayTMax = rayTMax,
            RayCount = 1u + (uint)MathF.Round(3f * darkness)
        });
        cmd.Dispatch((_traceWidth + 7) / 8, (_traceHeight + 7) / 8);
    }

    public void DispatchTemporal(
        ICommandList cmd,
        GPUTexture depthTex,
        in Matrix4 invViewProj,
        in Matrix4 prevViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float fgTraceMaxDist,
        float darkness)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        cmd.SetComputePipeline(_temporalPipeline);
        cmd.PushUniforms(1, new TemporalParams
        {
            InvViewProj = invViewProj,
            PrevViewProj = prevViewProj,
            PrevInvViewProj = _historyValid ? _prevInvViewProj : invViewProj,
            CameraPosNear = cameraPosNear,
            FullWidth = (uint)_fullWidth,
            FullHeight = (uint)_fullHeight,
            TraceWidth = (uint)_traceWidth,
            TraceHeight = (uint)_traceHeight,
            FrameIndex = frameIndex,
            PrevFrameIndex = _historyValid ? _prevFrameIndex : frameIndex,
            HalfRes = _halfRes ? 1u : 0u,
            HistoryValid = _historyValid ? 1u : 0u,
            FgTraceMaxDist = fgTraceMaxDist,
            MaxHistory = float.Lerp(24f, 64f, darkness)
        });
        cmd.SetTexture(2, depthTex, Sampler.NearestClamp);
        cmd.SetTexture(3, _normalRoughnessResolved!, Sampler.NearestClamp);
        cmd.SetTexture(4, _rawGather!, Sampler.NearestClamp);
        cmd.SetTexture(5, PrevIndirect, Sampler.NearestClamp);
        cmd.SetTexture(6, PrevMoments, Sampler.NearestClamp);
        cmd.SetTexture(7, PrevDepthNormal, Sampler.NearestClamp);
        cmd.SetStorageTexture(8, CurrIndirect);
        cmd.SetStorageTexture(9, CurrMoments);
        cmd.SetStorageTexture(10, CurrDepthNormal);
        cmd.Dispatch((_traceWidth + 7) / 8, (_traceHeight + 7) / 8);

        _prevInvViewProj = invViewProj;
        _prevFrameIndex = frameIndex;
        _historyValid = true;
    }

    public void DispatchAtrous(
        ICommandList cmd,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float darkness)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var groupsX = (_traceWidth + 7) / 8;
        var groupsY = (_traceHeight + 7) / 8;
        // 5x5 on step 1 for crisp single-frame disocclusion cleanup, 3x3 on steps 2 & 4 for fast wide reach. In the dark
        // these take 5x5 too, as the rare rays that found light leave larger blotches.
        var wide = darkness > 0f ? 2u : 1u;
        ReadOnlySpan<(uint Step, uint Radius, GPUTexture Src, GPUTexture Dst)> passes =
        [
            (1u, 2u, CurrIndirect, _atrousPing!),
            (2u, wide, _atrousPing!, _atrousPong!),
            (4u, wide, _atrousPong!, _halfRes ? _atrousPing! : _indirectGi!)
        ];

        cmd.SetComputePipeline(_atrousPipeline);
        foreach (var (step, radius, src, dst) in passes)
        {
            cmd.SetTexture(2, src, Sampler.NearestClamp);
            cmd.SetTexture(3, CurrMoments, Sampler.NearestClamp);
            cmd.SetTexture(4, CurrDepthNormal, Sampler.NearestClamp);
            cmd.SetStorageTexture(5, dst);
            cmd.PushConstants(new AtrousPush
            {
                InvViewProj = invViewProj,
                CameraPosNear = cameraPosNear,
                FullWidth = (uint)_fullWidth,
                FullHeight = (uint)_fullHeight,
                TraceWidth = (uint)_traceWidth,
                TraceHeight = (uint)_traceHeight,
                StepSize = step,
                FrameIndex = frameIndex,
                HalfRes = _halfRes ? 1u : 0u,
                KernelRadius = radius
            });
            cmd.Dispatch(groupsX, groupsY);
        }
    }

    public void DispatchBilateralUpsample(
        ICommandList cmd,
        GPUTexture depthTex,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float fgTraceMaxDist)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_halfRes) return;

        cmd.SetComputePipeline(_upsamplePipeline);
        cmd.SetTexture(2, depthTex, Sampler.NearestClamp);
        cmd.SetTexture(3, _normalRoughnessResolved!, Sampler.NearestClamp);
        cmd.SetTexture(4, _atrousPing!, Sampler.NearestClamp);
        cmd.SetTexture(5, CurrDepthNormal, Sampler.NearestClamp);
        cmd.SetStorageTexture(6, _indirectGi!);
        cmd.PushConstants(new UpsamplePush
        {
            InvViewProj = invViewProj,
            CameraPosNear = cameraPosNear,
            FullWidth = (uint)_fullWidth,
            FullHeight = (uint)_fullHeight,
            TraceWidth = (uint)_traceWidth,
            TraceHeight = (uint)_traceHeight,
            FrameIndex = frameIndex,
            FgTraceMaxDist = fgTraceMaxDist
        });
        cmd.Dispatch((_fullWidth + 7) / 8, (_fullHeight + 7) / 8);
    }

    private static GPUTexture CreateStorageTexture(int width, int height, TextureFormat format) => new()
    {
        Width = width,
        Height = height,
        Format = format,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    private void DisposeTraceTargets()
    {
        _rawGather?.Dispose();
        _rawGather = null;
        for (var i = 0; i < 2; i++)
        {
            _temporalIndirect[i]?.Dispose();
            _temporalIndirect[i] = null;
            _temporalMoments[i]?.Dispose();
            _temporalMoments[i] = null;
            _depthNormal[i]?.Dispose();
            _depthNormal[i] = null;
        }
        _atrousPing?.Dispose();
        _atrousPing = null;
        _atrousPong?.Dispose();
        _atrousPong = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeTraceTargets();
        _normalRoughnessResolved?.Dispose();
        _normalRoughnessResolved = null;
        _indirectGi?.Dispose();
        _indirectGi = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FinalGatherPush
    {
        public Matrix4 InvViewProj;
        public uint FullWidth;
        public uint FullHeight;
        public uint TraceWidth;
        public uint TraceHeight;
        public uint FrameIndex;
        public uint RecordCount;
        public uint AtmosphereEnabled;
        public uint HalfRes;
        public float RayTMax;
        public uint RayCount;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TemporalParams
    {
        public Matrix4 InvViewProj;
        public Matrix4 PrevViewProj;
        public Matrix4 PrevInvViewProj;
        public Vector4 CameraPosNear;
        public uint FullWidth;
        public uint FullHeight;
        public uint TraceWidth;
        public uint TraceHeight;
        public uint FrameIndex;
        public uint PrevFrameIndex;
        public uint HalfRes;
        public uint HistoryValid;
        public float FgTraceMaxDist;
        public float MaxHistory;
        public uint Pad1;
        public uint Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AtrousPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPosNear;
        public uint FullWidth;
        public uint FullHeight;
        public uint TraceWidth;
        public uint TraceHeight;
        public uint StepSize;
        public uint FrameIndex;
        public uint HalfRes;
        public uint KernelRadius;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UpsamplePush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPosNear;
        public uint FullWidth;
        public uint FullHeight;
        public uint TraceWidth;
        public uint TraceHeight;
        public uint FrameIndex;
        public float FgTraceMaxDist;
        public uint Pad1;
        public uint Pad2;
    }
}
