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
    ///     How <see cref="RtGiQuality.PathTraced" /> follows its paths (overridable via
    ///     <c>SUNDEX_RT_PATH=hits,cacheFrom,cacheSamples,paths,guideChance,restir</c>).
    /// </summary>
    public RtPathSettings RtPath
    {
        get;
        set
        {
            field = value;
            _rtPathFrameCount = 0; // a new average
        }
    } = new();

    // Half floats don't take in smaller parts of a frame than one in this many.
    private const uint MaxAveragedFrames = 512;
    private const int PtReservoirStride = 32; // RtGiReservoir (r3d_rt_restir_common.slang)

    [StructLayout(LayoutKind.Sequential)]
    private struct PathPush
    {
        public Matrix4 InvViewProj;
        public Vector2i Size;
        public uint FrameIndex;
        public uint RecordCount;
        public uint AtmosphereEnabled;
        public float RayTMax;
        public uint PathCount;
        public uint MaxHits;
        public uint CacheFrom;
        public float CacheSamples;
        public float Blend;
        public float GuideChance;
        public uint SharcFlags;
        public float DeltaTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PtRestirInfo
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
    private struct PtRestirPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPos;
        public Vector2i Size;
        public uint FrameIndex;
        public uint RecordCount;
        public float Reach;
        public float MaxHistory;
    }

    private ComputePipeline[]? _pathAveragedGatherPipelines;
    private ComputePipeline[]? _pathGatherPipelines;
    private ComputePipeline[]? _pathRestirGatherPipelines;
    private ComputePipeline? _ptRestirPipeline;
    private readonly GpuOnlyBuffer?[] _ptReservoirs = new GpuOnlyBuffer?[2];
    private int _ptRestirSlot;
    private int _ptRestirFrame = -2;
    private Matrix4 _ptPrevInvViewProj = Matrix4.Identity;
    private Vector4 _ptPrevCameraPos;
    private uint _ptPrevFrameIndex;
    private Vector2i _averagedSize;

    private bool RtPathsActive => RtFinalGatherActive && _rtGiQuality == RtGiQuality.PathTraced;
    private bool RtPathsAveraged => RtPathsActive && RtDebugMode == RtDebugMode.AveragedPaths;
    private bool RtPathRestirActive => RtPathsActive && !RtPathsAveraged && RtPath.Restir;

    // Rays along the lobe alone would miss light from elsewhere.
    private float PathGuideChance => RtPathsActive ? Math.Clamp(RtPath.GuideChance, 0f, 0.9f) : 0f;

    private void PreparePathRestir(int width, int height)
    {
        var count = RtPathRestirActive ? Math.Max(1, width * height) : 0;
        var bytes = count * PtReservoirStride;
        if (bytes == 0)
        {
            DisposePathRestir();
            return;
        }
        if (_ptReservoirs[0] is not null && _ptReservoirs[0]!.Capacity == bytes) return;
        DisposePathRestir();
        for (var i = 0; i < 2; i++)
            _ptReservoirs[i] = new GpuOnlyBuffer(BufferUsage.Storage, bytes);
        _ptRestirFrame = -2;
    }

    private void DisposePathRestir()
    {
        for (var i = 0; i < 2; i++)
        {
            _ptReservoirs[i]?.Dispose();
            _ptReservoirs[i] = null;
        }
        _ptRestirFrame = -2;
    }

    // Writes the final gather's raw light, or the average straight to where the lit shaders read it.
    private void TracePaths(ICommandList cmd, in PassResources res)
    {
        var gather = _rtFinalGather!;
        var size = new Vector2i(gather.FullWidth, gather.FullHeight);
        var averaged = RtPathsAveraged;
        var restir = RtPathRestirActive && _ptReservoirs[0] is not null;
        if (averaged)
        {
            if (_averagedSize != size) _rtPathFrameCount = 0;
            _averagedSize = size;
            CountStillFrame();
            gather.InvalidateHistory();
        }
        var maxHits = Math.Clamp(RtPath.MaxHits, 1u, 16u);
        var paths = Math.Clamp(RtPath.Paths, 1u, 16u);
        var cache = _rtCache!;
        var sharcDeposit = !averaged;
        var useDirect = RtCacheDirectLight && RtPath.CacheFrom <= maxHits && cache.AccumDirect is not null;
        var useGuides = sharcDeposit && cache.Guiding && cache.AccumGuides is not null;
        var useGradients = sharcDeposit && cache.Gradients && cache.AccumGradients is not null;

        ComputePipeline[] pipelines;
        if (averaged)
        {
            pipelines = _pathAveragedGatherPipelines ??= RtRadianceCache.CreateBouncePipelines(_shaders.PathGather);
        }
        else if (restir)
        {
            pipelines = _pathRestirGatherPipelines ??= RtRadianceCache.CreateBouncePipelines(_shaders.PathGather,
                default(ShaderConstants).With("KeepSamples", true).With("SharcDeposit", true));
        }
        else
        {
            pipelines = _pathGatherPipelines ??= RtRadianceCache.CreateBouncePipelines(_shaders.PathGather,
                default(ShaderConstants).With("SharcDeposit", true));
        }

        // Paths that never end in the cache are to do without it entirely.
        var variant = RtRadianceCache.BouncePipeline(RtUseShadowMapForBounceSun, useDirect);
        cmd.SetComputePipeline(pipelines[variant]);
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.SetStorageBuffer(3, _scene.Lights.BoundsBuffer, writable: false);
        cmd.SetStorageBuffer(4, _scene.Lights.ShadeBuffer, writable: false);
        cmd.SetTexture(5, _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(6, res.GetTexture(_hSurfaceDepth), Sampler.NearestClamp);
        cmd.SetTexture(7, gather.NormalRoughnessResolved, Sampler.NearestClamp);
        cmd.PushUniforms(8, in _frameData);
        cmd.SetStorageTexture(9, averaged ? gather.IndirectGi : gather.RawGather);
        cmd.SetTexture(10, res.GetTexture(_hShadow), Sampler.ShadowCompare);
        cmd.SetStorageBuffer(11, _scene.Lights.GridBuffer, writable: false);
        cmd.PushUniforms(12, _scene.Lights.Changes.Current);
        cmd.SetStorageBuffer(13, cache.Guides ?? cache.DummyBuffer, writable: false);

        var historyValid = restir && _ptRestirFrame == _frameIndex - 1;
        var prevSlot = _ptRestirSlot;
        if (restir) _ptRestirSlot ^= 1;
        cmd.PushUniforms(14, new PtRestirInfo
        {
            PrevViewProj = _prevViewProj,
            PrevInvViewProj = historyValid ? _ptPrevInvViewProj : _invViewProj,
            PrevCameraPos = historyValid ? _ptPrevCameraPos : _frameData.CameraPosNear,
            PrevFrameIndex = historyValid ? _ptPrevFrameIndex : (uint)_frameIndex,
            HistoryValid = historyValid ? 1u : 0u,
            MaxCount = 4f,
            DeltaTime = _rtDt
        });
        cmd.SetStorageBuffer(15, restir ? _ptReservoirs[prevSlot]! : cache.DummyBuffer, writable: false);
        cmd.SetStorageBuffer(16, restir ? _ptReservoirs[_ptRestirSlot]! : cache.DummyBuffer, writable: restir);
        cmd.SetTexture(17, gather.PrevDepthNormal, Sampler.NearestClamp);
        cmd.SetStorageBuffer(18, sharcDeposit ? cache.HashKeyLo : cache.DummyBuffer, writable: sharcDeposit);
        cmd.SetStorageBuffer(19, sharcDeposit ? cache.HashKeyHi : cache.DummyBuffer, writable: sharcDeposit);
        cmd.SetStorageBuffer(20, sharcDeposit ? cache.CellCoords : cache.DummyBuffer, writable: sharcDeposit);
        cmd.SetStorageBuffer(21, sharcDeposit ? cache.CellLastUsed : cache.DummyBuffer, writable: sharcDeposit);
        cmd.SetStorageBuffer(22, sharcDeposit ? cache.AccumBounce : cache.DummyBuffer, writable: sharcDeposit);
        cmd.SetStorageBuffer(23, sharcDeposit && useDirect ? cache.AccumDirect! : cache.DummyBuffer, writable: sharcDeposit && useDirect);
        cmd.SetStorageBuffer(24, useGuides ? cache.AccumGuides! : cache.DummyBuffer, writable: useGuides);
        cmd.SetStorageBuffer(25, useGradients ? cache.AccumGradients! : cache.DummyBuffer, writable: useGradients);

        var changes = _scene.Lights.Changes;
        var tightStride = changes.HasDiscreteToggle || Math.Max(size.X, size.Y) < 512;
        var dropStale = changes.HasDiscreteToggle || changes.HasFreshJump;
        cmd.PushConstants(new PathPush
        {
            InvViewProj = _invViewProj,
            Size = size,
            FrameIndex = (uint)_frameIndex,
            RecordCount = (uint)_rtScene!.RecordCount,
            AtmosphereEnabled = Atmosphere.Enabled ? 1u : 0u,
            RayTMax = Math.Clamp(RtFinalGatherRayMaxDistance, 8f, 300f),
            // Burst to 4 paths only on the single frame a lamp toggles on/off; keep 1 path during continuous camera/flashlight motion.
            PathCount = averaged ? paths
                : (restir ? paths + (changes.HasDiscreteToggle ? 3u : 0u)
                    : paths + (changes.HasDiscreteToggle ? 3u : (uint)MathF.Round(GatherDarkness))),
            MaxHits = maxHits,
            CacheFrom = RtPath.CacheFrom,
            CacheSamples = RtPath.CacheSamples,
            Blend = averaged ? 1f / Math.Min(_rtPathFrameCount, MaxAveragedFrames) : 1f,
            GuideChance = PathGuideChance,
            SharcFlags = sharcDeposit
                ? (useGuides ? 1u : 0u)
                  | (useGradients ? 2u : 0u)
                  | (changes.HasDiscreteToggle ? 4u : 0u)
                  | (tightStride ? 8u : 0u)
                  | (dropStale ? 16u : 0u)
                : 0u,
            DeltaTime = _rtDt
        });
        cmd.Dispatch((size.X + 7) / 8, (size.Y + 7) / 8);
    }

    private void DispatchPtRestirSpatial(ICommandList cmd, in PassResources res)
    {
        var gather = _rtFinalGather!;
        var size = new Vector2i(gather.FullWidth, gather.FullHeight);
        cmd.SetComputePipeline(_ptRestirPipeline ??= new ComputePipeline(_shaders.RtPtRestir) { FixedSubgroupSize = true });
        cmd.SetAccelerationStructure(0, res.GetAccelerationStructure(_hRtTlas));
        cmd.SetStorageBuffer(1, res.GetBuffer(_hRtRecords), writable: false);
        cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
        cmd.SetTexture(3, res.GetTexture(_hSurfaceDepth), Sampler.NearestClamp);
        cmd.SetTexture(4, gather.NormalRoughnessResolved, Sampler.NearestClamp);
        cmd.SetStorageBuffer(5, _ptReservoirs[_ptRestirSlot]!, writable: false);
        cmd.SetStorageTexture(6, gather.RawGather);
        cmd.PushConstants(new PtRestirPush
        {
            InvViewProj = _invViewProj,
            CameraPos = _frameData.CameraPosNear,
            Size = size,
            FrameIndex = (uint)_frameIndex,
            RecordCount = (uint)_rtScene!.RecordCount,
            Reach = 10f,
            MaxHistory = 12f
        });
        cmd.Dispatch((size.X + 7) / 8, (size.Y + 7) / 8);

        _ptPrevInvViewProj = _invViewProj;
        _ptPrevCameraPos = _frameData.CameraPosNear;
        _ptPrevFrameIndex = (uint)_frameIndex;
        _ptRestirFrame = _frameIndex;
    }
}
