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
    private const int ReservoirStride = 32; // RtGiReservoir (r3d_rt_restir_common.slang)

    private readonly ComputePipeline[] _gatherPipelines;
    private readonly ComputePipeline[] _keepingGatherPipelines; // for RtGatherMode.Reuse
    private readonly ComputePipeline _reusePipeline;
    private readonly ComputePipeline _temporalPipeline;
    private readonly ComputePipeline _atrousPipeline;
    private readonly ComputePipeline _atrousIndirectPipeline;
    private readonly ComputePipeline _stabilizePipeline;
    private readonly ComputePipeline _upsamplePipeline;

    private GPUTexture? _normalRoughnessResolved;
    private GPUTexture? _indirectGi;
    private GPUTexture? _rawGather;
    private readonly GPUTexture?[] _temporalIndirect = new GPUTexture?[2];
    private readonly GPUTexture?[] _temporalFast = new GPUTexture?[2]; // the same over a few frames only
    private readonly GPUTexture?[] _temporalMoments = new GPUTexture?[2];
    private readonly GPUTexture?[] _depthNormal = new GPUTexture?[2];
    private readonly GPUTexture?[] _stabilized = new GPUTexture?[2];
    private readonly GpuOnlyBuffer?[] _reservoirs = new GpuOnlyBuffer?[2]; // room for one only unless they are used
    private GPUTexture? _atrousPing;
    private GPUTexture? _atrousPong;
    private GPUTexture? _atrousResult;

    private int _fullWidth;
    private int _fullHeight;
    private int _traceWidth;
    private int _traceHeight;
    private bool _halfRes;
    private RtGatherMode _mode;
    private int _currSlot;
    private bool _historyValid;
    private Matrix4 _prevInvViewProj = Matrix4.Identity;
    private Vector4 _prevCameraPos;
    private uint _prevFrameIndex;
    private bool _stabHistoryValid;
    private Matrix4 _stabPrevInvViewProj = Matrix4.Identity;
    private uint _stabPrevFrameIndex;
    private int _toggleWaveletFrames;
    private bool _disposed;

    internal RtFinalGather(Render3DShaders shaders)
    {
        var deposit = default(ShaderConstants).With("SharcDeposit", true);
        _gatherPipelines = RtRadianceCache.CreateBouncePipelines(shaders.RtFinalGather, deposit);
        _keepingGatherPipelines = RtRadianceCache.CreateBouncePipelines(shaders.RtFinalGather, deposit.With("KeepSamples", true));
        _reusePipeline = new ComputePipeline(shaders.RtRestirGi) { FixedSubgroupSize = true };
        _temporalPipeline = new ComputePipeline(shaders.RtDenoiseTemporal);
        _atrousPipeline = new ComputePipeline(shaders.RtDenoiseAtrous);
        _atrousIndirectPipeline = new ComputePipeline(shaders.RtDenoiseAtrous, default(ShaderConstants).With("IndirectTiles", true));
        _stabilizePipeline = new ComputePipeline(shaders.RtDenoiseStabilize);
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
    public GPUTexture CurrFast => _temporalFast[_currSlot]!;
    public GPUTexture PrevFast => _temporalFast[_currSlot ^ 1]!;
    public GPUTexture CurrMoments => _temporalMoments[_currSlot]!;
    public GPUTexture PrevMoments => _temporalMoments[_currSlot ^ 1]!;
    public GPUTexture CurrDepthNormal => _depthNormal[_currSlot]!;
    public GPUTexture PrevDepthNormal => _depthNormal[_currSlot ^ 1]!;
    public GPUTexture AtrousPing => _atrousPing!;
    public GPUTexture AtrousPong => _atrousPong!;

    public int IndirectGiBindlessIndex => _indirectGi?.BindlessIndex ?? -1;
    public int NormalRoughnessBindlessIndex => _normalRoughnessResolved?.BindlessIndex ?? -1;

    /// <summary>Invalidates temporal history (called when disabled, resized, or switching trace resolution).</summary>
    public void InvalidateHistory()
    {
        _historyValid = false;
        _stabHistoryValid = false;
    }

    /// <summary>
    ///     Ensures persistent full-res and trace-res targets match the active viewport and quality mode,
    ///     registers the full-res textures in the global bindless table, and flips the ping-pong history slot.
    /// </summary>
    public void BeginFrame(IGraphicsDevice device, int fullWidth, int fullHeight, bool halfRes, RtGatherMode mode)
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
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.Storage,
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
            _stabHistoryValid = false;
        }

        if (_rawGather is null || _traceWidth != traceW || _traceHeight != traceH || _halfRes != halfRes)
        {
            DisposeTraceTargets();

            _rawGather = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
            for (var i = 0; i < 2; i++)
            {
                _temporalIndirect[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
                _temporalFast[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
                _temporalMoments[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
                _depthNormal[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rg32Uint);
                _stabilized[i] = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
            }
            _atrousPing = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);
            _atrousPong = CreateStorageTexture(traceW, traceH, TextureFormat.Rgba16Float);

            _traceWidth = traceW;
            _traceHeight = traceH;
            _halfRes = halfRes;
            _historyValid = false;
            _stabHistoryValid = false;
        }

        var reservoirs = mode == RtGatherMode.Reuse ? _traceWidth * _traceHeight : 1;
        if (_reservoirs[0] is null || _reservoirs[0]!.Capacity != reservoirs * ReservoirStride)
        {
            for (var i = 0; i < 2; i++)
            {
                _reservoirs[i]?.Dispose();
                _reservoirs[i] = new GpuOnlyBuffer(BufferUsage.Storage, reservoirs * ReservoirStride);
            }
            _historyValid = false;
            _stabHistoryValid = false;
        }

        _mode = mode;
        _currSlot ^= 1;
    }

    internal void DispatchFinalGather<TFrameData>(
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
        LightChanges lightChanges,
        RtRadianceCache cache,
        in TFrameData frameData,
        in Matrix4 invViewProj,
        in Matrix4 prevViewProj,
        float dt,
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

        var useDirect = cacheDirectLight && cache.AccumDirect is not null;
        var useGuides = cache.Guiding && cache.AccumGuides is not null;
        var useGradients = cache.Gradients && cache.AccumGradients is not null;
        var tightStride = lightChanges.HasDiscreteToggle || Math.Max(_fullWidth, _fullHeight) < 512;
        var dropStale = lightChanges.HasDiscreteToggle;

        var pipelines = _mode == RtGatherMode.Reuse ? _keepingGatherPipelines : _gatherPipelines;
        cmd.SetComputePipeline(pipelines[RtRadianceCache.BouncePipeline(useShadowMap, useDirect)]);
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
        cmd.PushUniforms(12, lightChanges.Current);
        cmd.PushUniforms(13, new RestirInfo
        {
            PrevViewProj = prevViewProj,
            PrevInvViewProj = _prevInvViewProj,
            PrevCameraPos = _prevCameraPos,
            PrevFrameIndex = _prevFrameIndex,
            HistoryValid = _historyValid ? 1u : 0u,
            MaxCount = 8f,
            DeltaTime = dt
        });
        cmd.SetStorageBuffer(14, _reservoirs[_currSlot ^ 1]!, writable: false);
        cmd.SetStorageBuffer(15, _reservoirs[_currSlot]!, writable: true);
        cmd.SetTexture(16, PrevDepthNormal, Sampler.NearestClamp);
        cmd.SetStorageBuffer(17, cache.HashKeyLo, writable: true);
        cmd.SetStorageBuffer(18, cache.HashKeyHi, writable: true);
        cmd.SetStorageBuffer(19, cache.CellCoords, writable: true);
        cmd.SetStorageBuffer(20, cache.CellLastUsed, writable: true);
        cmd.SetStorageBuffer(21, cache.AccumBounce, writable: true);
        cmd.SetStorageBuffer(22, useDirect ? cache.AccumDirect! : cache.DummyBuffer, writable: useDirect);
        cmd.SetStorageBuffer(23, useGuides ? cache.AccumGuides! : cache.DummyBuffer, writable: useGuides);
        cmd.SetStorageBuffer(24, useGradients ? cache.AccumGradients! : cache.DummyBuffer, writable: useGradients);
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
            RayCount = _mode switch
            {
                RtGatherMode.Rays2 => Math.Max(1u + (uint)MathF.Round(darkness), lightChanges.HasDiscreteToggle ? 4u : 1u),
                RtGatherMode.Reuse => 1u,
                _ => Math.Max(1u + (uint)MathF.Round(3f * darkness), lightChanges.HasDiscreteToggle ? 4u : 1u)
            },
            SharcFlags = (useGuides ? 1u : 0u)
                       | (useGradients ? 2u : 0u)
                       | (lightChanges.HasDiscreteToggle ? 4u : 0u)
                       | (tightStride ? 8u : 0u)
                       | (dropStale ? 16u : 0u),
            DeltaTime = dt
        });
        cmd.Dispatch((_traceWidth + 7) / 8, (_traceHeight + 7) / 8);
    }

    // For RtGatherMode.Reuse: replaces what the gather found by what the pixels share.
    internal void DispatchReuse(
        ICommandList cmd,
        GpuAccelerationStructure tlas,
        GpuBuffer records,
        GpuBuffer materials,
        GPUTexture depthTex,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        uint recordCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        cmd.SetComputePipeline(_reusePipeline);
        cmd.SetAccelerationStructure(0, tlas);
        cmd.SetStorageBuffer(1, records, writable: false);
        cmd.SetStorageBuffer(2, materials, writable: false);
        cmd.SetTexture(3, depthTex, Sampler.NearestClamp);
        cmd.SetTexture(4, _normalRoughnessResolved!, Sampler.NearestClamp);
        cmd.SetStorageBuffer(5, _reservoirs[_currSlot]!, writable: false);
        cmd.SetStorageTexture(6, _rawGather!);
        cmd.PushConstants(new RestirPush
        {
            InvViewProj = invViewProj,
            CameraPos = cameraPosNear,
            FullSize = new Vector2i(_fullWidth, _fullHeight),
            TraceSize = new Vector2i(_traceWidth, _traceHeight),
            FrameIndex = frameIndex,
            RecordCount = recordCount,
            HalfRes = _halfRes ? 1u : 0u,
            Reach = 10f
        });
        cmd.Dispatch((_traceWidth + 7) / 8, (_traceHeight + 7) / 8);
    }

    internal void DispatchTemporal(
        ICommandList cmd,
        GPUTexture depthTex,
        LightChanges lightChanges,
        float dt,
        float exposure,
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
            MaxHistory = MathF.Min(1f / RtRadianceCache.SettledAlpha(dt, float.Lerp(0.40f, 1.07f, darkness)), 128f),
            FastAlpha = MathF.Min(RtRadianceCache.Alpha(dt, 0.075f), 0.6f),
            InvExposure = 1f / MathF.Max(exposure, 1e-4f),
            FoliageHistory = MathF.Min(1f / RtRadianceCache.SettledAlpha(dt, 0.1245f), 16f),
            DeltaTime = dt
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
        cmd.SetTexture(11, PrevFast, Sampler.NearestClamp);
        cmd.SetStorageTexture(12, CurrFast);
        cmd.PushUniforms(13, lightChanges.Current);
        cmd.Dispatch((_traceWidth + 7) / 8, (_traceHeight + 7) / 8);

        _prevInvViewProj = invViewProj;
        _prevCameraPos = cameraPosNear;
        _prevFrameIndex = frameIndex;
        _historyValid = true;
    }

    internal void DispatchAtrous(
        ICommandList cmd,
        LightChanges lightChanges,
        float dt,
        in Matrix4 invViewProj,
        in Matrix4 prevViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float darkness,
        float exposure,
        bool discreteToggle = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (discreteToggle) _toggleWaveletFrames = 2;
        var wideToggle = _toggleWaveletFrames > 0;
        if (_toggleWaveletFrames > 0) _toggleWaveletFrames--;

        // Always run 4 wavelet steps (1, 2, 4, 8) so dark walls next to a bright flashlight spot still get wide
        // spatial filtering even when auto-exposure lowers GatherDarkness to 0. For 2 frames right after a discrete
        // light toggle, add a 5th step-16 pass so low-history frames melt sparse bounce hits without blocky patches.
        GPUTexture denoised;
        GPUTexture dummyWrite;
        if (wideToggle)
        {
            ReadOnlySpan<(uint Step, uint Radius, GPUTexture Src, GPUTexture Dst)> passes =
            [
                (1u, 2u, CurrIndirect, _atrousPing!),
                (2u, 2u, _atrousPing!, _atrousPong!),
                (4u, 2u, _atrousPong!, _atrousPing!),
                (8u, 2u, _atrousPing!, _atrousPong!),
                (16u, 1u, _atrousPong!, _atrousPing!)
            ];
            Filter(cmd, passes, CurrMoments, CurrDepthNormal, in invViewProj, cameraPosNear, frameIndex, exposure);
            denoised = _atrousPing!;
            dummyWrite = _atrousPong!;
        }
        else
        {
            // Step 1 uses 5x5 to fill all intermediate pixels; steps 2, 4, 8 use 3x3 for the same 33x33 continuous
            // coverage at 38% fewer texture fetches per frame.
            ReadOnlySpan<(uint Step, uint Radius, GPUTexture Src, GPUTexture Dst)> passes =
            [
                (1u, 2u, CurrIndirect, _atrousPing!),
                (2u, 1u, _atrousPing!, _atrousPong!),
                (4u, 1u, _atrousPong!, _atrousPing!),
                (8u, 1u, _atrousPing!, _atrousPong!)
            ];
            Filter(cmd, passes, CurrMoments, CurrDepthNormal, in invViewProj, cameraPosNear, frameIndex, exposure);
            denoised = _atrousPong!;
            dummyWrite = _atrousPing!;
        }

        // NRD ReBLUR-style post-à-trous temporal stabilization: eliminates residual low-frequency blotch jitter
        // with tight 3x3 denoised variance clipping and LightChanges anti-lag.
        var currStab = _stabilized[_currSlot]!;
        var prevStab = _stabilized[_currSlot ^ 1]!;
        cmd.SetComputePipeline(_stabilizePipeline);
        cmd.PushUniforms(1, new StabilizeParams
        {
            InvViewProj = invViewProj,
            PrevViewProj = prevViewProj,
            PrevInvViewProj = _stabHistoryValid ? _stabPrevInvViewProj : invViewProj,
            CameraPosNear = cameraPosNear,
            FullWidth = (uint)_fullWidth,
            FullHeight = (uint)_fullHeight,
            TraceWidth = (uint)_traceWidth,
            TraceHeight = (uint)_traceHeight,
            FrameIndex = frameIndex,
            PrevFrameIndex = _stabHistoryValid ? _stabPrevFrameIndex : frameIndex,
            HalfRes = _halfRes ? 1u : 0u,
            HistoryValid = _stabHistoryValid ? 1u : 0u,
            WriteFullRes = _halfRes ? 0u : 1u,
            DeltaTime = dt
        });
        cmd.SetTexture(2, denoised, Sampler.NearestClamp);
        cmd.SetTexture(3, prevStab, Sampler.NearestClamp);
        cmd.SetTexture(4, CurrMoments, Sampler.NearestClamp);
        cmd.SetTexture(5, CurrDepthNormal, Sampler.NearestClamp);
        cmd.SetTexture(6, PrevDepthNormal, Sampler.NearestClamp);
        cmd.SetTexture(7, _normalRoughnessResolved!, Sampler.NearestClamp);
        cmd.SetStorageTexture(8, currStab);
        cmd.SetStorageTexture(9, _halfRes ? dummyWrite : _indirectGi!);
        cmd.PushUniforms(10, lightChanges.Current);
        cmd.Dispatch((_traceWidth + 7) / 8, (_traceHeight + 7) / 8);

        _atrousResult = currStab;
        _stabPrevInvViewProj = invViewProj;
        _stabPrevFrameIndex = frameIndex;
        _stabHistoryValid = true;
    }

    /// <summary>
    ///     Blurs something else of the same size with this filter, once the gather's own passes are done, and returns the
    ///     texture that holds it until the next frame.
    /// </summary>
    internal GPUTexture Filter(
        ICommandList cmd,
        GPUTexture color,
        GPUTexture moments,
        GPUTexture depthNormal,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float exposure,
        GpuBuffer? activeTiles = null)
    {
        // Step 1 uses 5x5 to fill all intermediate pixels; steps 2 and 4 use 3x3 for continuous coverage at fewer fetches.
        ReadOnlySpan<(uint Step, uint Radius, GPUTexture Src, GPUTexture Dst)> passes =
            [(1u, 2u, color, _atrousPing!), (2u, 1u, _atrousPing!, _atrousPong!), (4u, 1u, _atrousPong!, _atrousPing!)];
        Filter(cmd, passes, moments, depthNormal, in invViewProj, cameraPosNear, frameIndex, exposure, activeTiles);
        return _atrousPing!;
    }

    private void Filter(
        ICommandList cmd,
        ReadOnlySpan<(uint Step, uint Radius, GPUTexture Src, GPUTexture Dst)> passes,
        GPUTexture moments,
        GPUTexture depthNormal,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float exposure,
        GpuBuffer? activeTiles = null)
    {
        var groupsX = (_traceWidth + 7) / 8;
        var groupsY = (_traceHeight + 7) / 8;
        cmd.SetComputePipeline(activeTiles is not null ? _atrousIndirectPipeline : _atrousPipeline);
        cmd.SetStorageBuffer(6, activeTiles ?? _reservoirs[0]!, writable: false);
        foreach (var (step, radius, src, dst) in passes)
        {
            cmd.SetTexture(2, src, Sampler.NearestClamp);
            cmd.SetTexture(3, moments, Sampler.NearestClamp);
            cmd.SetTexture(4, depthNormal, Sampler.NearestClamp);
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
                KernelRadius = radius,
                InvExposure = 1f / MathF.Max(exposure, 1e-4f)
            });
            if (activeTiles is not null) cmd.DispatchIndirect(activeTiles, 0);
            else cmd.Dispatch(groupsX, groupsY);
        }
    }

    public void DispatchBilateralUpsample(
        ICommandList cmd,
        GPUTexture depthTex,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint frameIndex,
        float fgTraceMaxDist,
        bool cacheActive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_halfRes) return;

        cmd.SetComputePipeline(_upsamplePipeline);
        cmd.SetTexture(2, depthTex, Sampler.NearestClamp);
        cmd.SetTexture(3, _normalRoughnessResolved!, Sampler.NearestClamp);
        cmd.SetTexture(4, _atrousResult ?? _atrousPing!, Sampler.NearestClamp);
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
            FgTraceMaxDist = fgTraceMaxDist,
            CacheActive = cacheActive ? 1u : 0u
        });
        cmd.Dispatch((_fullWidth + 7) / 8, (_fullHeight + 7) / 8);
    }

    internal static GPUTexture CreateStorageTexture(int width, int height, TextureFormat format) => new()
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
            _temporalFast[i]?.Dispose();
            _temporalFast[i] = null;
            _temporalMoments[i]?.Dispose();
            _temporalMoments[i] = null;
            _depthNormal[i]?.Dispose();
            _depthNormal[i] = null;
            _stabilized[i]?.Dispose();
            _stabilized[i] = null;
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
        foreach (var buffer in _reservoirs) buffer?.Dispose();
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
        public uint SharcFlags;
        public float DeltaTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RestirInfo
    {
        public Matrix4 PrevViewProj;
        public Matrix4 PrevInvViewProj;
        public Vector4 PrevCameraPos;
        public uint PrevFrameIndex;
        public uint HistoryValid;
        public float MaxCount;
        public float DeltaTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RestirPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPos;
        public Vector2i FullSize;
        public Vector2i TraceSize;
        public uint FrameIndex;
        public uint RecordCount;
        public uint HalfRes;
        public float Reach;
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
        public float FastAlpha;
        public float InvExposure;
        public float FoliageHistory;
        public float DeltaTime;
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
        public float InvExposure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StabilizeParams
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
        public uint WriteFullRes;
        public float DeltaTime;
        public uint Pad0;
        public uint Pad1;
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
        public uint CacheActive;
        public uint Pad;
    }
}
