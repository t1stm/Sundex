using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>
///     SHaRC-style real-time world-space spatial-hash radiance cache with split Accumulation -> Resolve passes and
///     per-cell MSME temporal filtering. Maintains a 1,048,576-slot open-addressed hash table indexed by camera-adaptive
///     world cell, 6-axis normal face, and LOD level, read by forward/RT passes via Buffer Device Address.
/// </summary>
public sealed class RtRadianceCache : IDisposable
{
    public const int TableSize = 1 << 20; // 1,048,576 slots
    public const uint DefaultEvictAge = 160u;
    public const float DefaultMaxEvictDist = 145f;
    // Steady-state alpha floor matches RT_CACHE_MAX_SAMPLES = 2048.0 so MSME locks still when lighting is steady.
    private const float SteadyAlphaFloor = 1f / 2048f;
    private const float DirectSeconds = 0.408f; // settled blend window for cached direct light
    private const float DynamicSeconds = 0.10255f;
    private const float MaxDynamicAlpha = 0.5f;

    private readonly ComputePipeline[] _sparseUpdatePipelines;
    private readonly ComputePipeline _resolvePipeline;
    private bool? _cacheDirectLight;
    private bool? _guiding;
    private bool _initialized;
    private bool _forceClearNextFrame;
    private bool _disposed;
    private bool _hasPrevLighting;
    private Vector3 _prevSunDir;
    private float _prevSunIntensity;
    private Vector3 _prevSunColor;
    private float _lightingDelta;
    private uint _prevRecordCount;

    internal RtRadianceCache(Render3DShaders shaders)
    {
        _sparseUpdatePipelines = CreateBouncePipelines(shaders.RtCacheSparseUpdate);
        _resolvePipeline = new ComputePipeline(shaders.RtCacheResolve);

        // Storage | AccelerationStructureBuildInput guarantees SHADER_DEVICE_ADDRESS_BIT in VkBufferResource.
        const BufferUsage bdaStorage = BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        HashKeyLo = new GpuOnlyBuffer(bdaStorage, TableSize * sizeof(uint));
        HashKeyHi = new GpuOnlyBuffer(bdaStorage, TableSize * sizeof(uint));
        CellData = new GpuOnlyBuffer(bdaStorage, TableSize * 3 * 16); // [2*slot] bounce, [2*slot+1] gradient, [2M+slot] direct
        CellCoords = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 2 * sizeof(uint)); // packed uint2 (int3, lod, faceId, flags)
        CellLastUsed = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * sizeof(uint));
        AccumBounce = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16); // SharcAccumUint4 (R, G, B, Count)
        MsmeState = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16); // float4 (shortMean, shortVar, longMean, vbbr)
        DummyBuffer = new GpuOnlyBuffer(BufferUsage.Storage, 64);
    }

    /// <summary>The variants of a shader that lights ray hits, for <see cref="BouncePipeline" /> to pick from.</summary>
    internal static ComputePipeline[] CreateBouncePipelines(Shader shader, ShaderConstants with = default)
    {
        var pipelines = new ComputePipeline[4];
        for (var i = 0; i < pipelines.Length; i++)
        {
            var constants = with.With("UseShadowMap", (i & 1) != 0).With("CacheDirectLight", (i & 2) != 0);
            pipelines[i] = new ComputePipeline(shader, constants) { FixedSubgroupSize = true };
        }
        return pipelines;
    }

    internal static int BouncePipeline(bool useShadowMap, bool cacheDirectLight) =>
        (useShadowMap ? 1 : 0) | (cacheDirectLight ? 2 : 0);

    public GpuOnlyBuffer HashKeyLo { get; }
    public GpuOnlyBuffer HashKeyHi { get; }
    public GpuOnlyBuffer CellData { get; }
    public GpuOnlyBuffer CellCoords { get; }
    public GpuOnlyBuffer CellLastUsed { get; }
    public GpuOnlyBuffer AccumBounce { get; }
    public GpuOnlyBuffer MsmeState { get; }

    /// <summary>Per-frame direct light fixed-point accumulator, lazily allocated when <c>CacheDirectLight</c> is enabled.</summary>
    public GpuOnlyBuffer? AccumDirect { get; private set; }

    /// <summary>Where each cell's light comes from, lazily allocated once <see cref="Guiding" /> is enabled.</summary>
    internal GpuOnlyBuffer? Guides { get; private set; }

    /// <summary>Per-frame vMF guiding fixed-point accumulator, lazily allocated once <see cref="Guiding" /> is enabled.</summary>
    internal GpuOnlyBuffer? AccumGuides { get; private set; }

    /// <summary>Per-frame normal-gradient fixed-point accumulator, lazily allocated once <see cref="Gradients" /> is enabled.</summary>
    internal GpuOnlyBuffer? AccumGradients { get; private set; }

    /// <summary>Tiny zeroed storage buffer bound to unused optional slots so descriptor bindings never alias.</summary>
    internal GpuOnlyBuffer DummyBuffer { get; }

    /// <summary>Whether the cells also learn where their light comes from.</summary>
    internal bool Guiding { get; set; }

    /// <summary>
    ///     Makes cells also learn how their light changes with the surface's direction. Curved surfaces then show less of the six
    ///     directions that cells are kept for.
    /// </summary>
    public bool Gradients { get; set; }

    public bool IsInitialized => _initialized;

    internal bool HasPendingClear => _forceClearNextFrame;

    /// <summary>Schedules a full table clear on the next cache resolve pass.</summary>
    public void RequestClear()
    {
        _forceClearNextFrame = true;
        _hasPrevLighting = false;
        _lightingDelta = 0f;
    }

    // How long the cells take in new light fast after something changed.
    private const float RefreshSeconds = 0.5f;
    private float _refreshSeconds;

    /// <summary>
    ///     Makes the cells take in light faster for a moment, for a change that's local or goes on over many frames, such as
    ///     a door that turns or a lamp that's switched. Unlike <see cref="RequestClear" /> it keeps what they hold, so it can
    ///     be called every frame.
    /// </summary>
    public void RequestRefresh() => _refreshSeconds = RefreshSeconds;

    /// <summary>
    ///     Lazily allocates and zeroes GPU cache buffers on first active use so disabled RTGI pays zero VRAM cost.
    ///     Must be called before <c>BuildFrameData</c> so buffer device addresses are populated on frame 1.
    /// </summary>
    public void EnsureInitialized(ICommandList cmd, bool cacheDirectLight = false, bool guiding = false, bool gradients = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
        {
            cmd.FillBuffer(HashKeyLo, 0, HashKeyLo.Capacity, 0u);
            cmd.FillBuffer(HashKeyHi, 0, HashKeyHi.Capacity, 0u);
            cmd.FillBuffer(CellData, 0, CellData.Capacity, 0u);
            cmd.FillBuffer(CellCoords, 0, CellCoords.Capacity, 0u);
            cmd.FillBuffer(CellLastUsed, 0, CellLastUsed.Capacity, 0u);
            cmd.FillBuffer(AccumBounce, 0, AccumBounce.Capacity, 0u);
            cmd.FillBuffer(MsmeState, 0, MsmeState.Capacity, 0u);
            cmd.FillBuffer(DummyBuffer, 0, DummyBuffer.Capacity, 0u);
            _initialized = true;
        }

        if (cacheDirectLight && AccumDirect is null)
        {
            AccumDirect = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16);
            cmd.FillBuffer(AccumDirect, 0, AccumDirect.Capacity, 0u);
        }

        if (guiding && Guides is null)
        {
            Guides = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16);
            AccumGuides = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16);
            cmd.FillBuffer(Guides, 0, Guides.Capacity, 0u);
            cmd.FillBuffer(AccumGuides, 0, AccumGuides.Capacity, 0u);
        }

        if (gradients && AccumGradients is null)
        {
            AccumGradients = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16);
            cmd.FillBuffer(AccumGradients, 0, AccumGradients.Capacity, 0u);
        }

        // The cells would still hold stale direct light or guiding lobes from before these turned on.
        if (cacheDirectLight && _cacheDirectLight == false || guiding && _guiding == false)
            RequestClear();
        _cacheDirectLight = cacheDirectLight;
        _guiding = guiding;
    }

    internal uint ResolvePassCount(float dt, LightChanges lightChanges)
    {
        if (lightChanges.HasDiscreteToggle)
            return Math.Max(UpdatePasses(dt, true), 2u);
        return UpdatePasses(dt, lightChanges.Current.Count > 0);
    }

    internal void DispatchClear(ICommandList cmd, LightChanges lightChanges, Vector3 cameraPos, uint frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _forceClearNextFrame = false;

        cmd.SetComputePipeline(_resolvePipeline);
        BindResolveBuffers(cmd, lightChanges, useDirect: AccumDirect is not null, useGuides: Guides is not null,
            useGradients: AccumGradients is not null);
        uint flags = 1u
            | (Guides is not null ? 8u : 0u)
            | (AccumGradients is not null ? 16u : 0u)
            | (AccumDirect is not null ? 32u : 0u);
        cmd.PushConstants(new ResolvePush
        {
            CameraPosMaxDist = new Vector4(cameraPos, DefaultMaxEvictDist),
            FrameIndex = frameIndex,
            EvictAge = DefaultEvictAge,
            Flags = flags,
            DeltaTime = 1f / 60f,
            AlphaFloor = SteadyAlphaFloor,
            DirectAlpha = 1f,
            LightingDelta = 0f,
            Pass = 0u
        });
        cmd.Dispatch(TableSize / 256);
    }

    internal void DispatchSparseUpdate<TFrameData>(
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
        in TFrameData frameData,
        in Matrix4 invViewProj,
        uint width,
        uint height,
        float passDt,
        uint frameIndex,
        uint recordCount,
        bool atmosphereEnabled,
        bool useShadowMap,
        bool cacheDirectLight,
        uint pass,
        bool dropStaleBounce,
        bool forceCoarseDeposit)
        where TFrameData : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tileShift = Math.Max(width, height) < 512u ? 1 : 2;
        var tileSize = 1 << tileShift;
        var tilesX = ((int)width + tileSize - 1) >> tileShift;
        var tilesY = ((int)height + tileSize - 1) >> tileShift;
        if (tilesX <= 0 || tilesY <= 0) return;

        var useDirect = cacheDirectLight && AccumDirect is not null;
        var useGuides = Guiding && AccumGuides is not null;
        var useGradients = Gradients && AccumGradients is not null;

        cmd.SetComputePipeline(_sparseUpdatePipelines[BouncePipeline(useShadowMap, useDirect)]);
        cmd.SetAccelerationStructure(0, tlas);
        cmd.SetStorageBuffer(1, records, writable: false);
        cmd.SetStorageBuffer(2, materials, writable: false);
        cmd.SetStorageBuffer(3, lightBounds, writable: false);
        cmd.SetStorageBuffer(4, lightShades, writable: false);
        cmd.SetTexture(5, skyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(6, depthTex, Sampler.NearestClamp);
        cmd.SetTexture(7, shadowMap, Sampler.ShadowCompare);
        cmd.PushUniforms(8, in frameData);
        cmd.SetStorageBuffer(9, lightGrid, writable: false);
        cmd.PushUniforms(10, lightChanges.Current);
        cmd.SetStorageBuffer(11, CellData, writable: false);
        cmd.SetStorageBuffer(12, HashKeyLo, writable: true);
        cmd.SetStorageBuffer(13, HashKeyHi, writable: true);
        cmd.SetStorageBuffer(14, CellCoords, writable: true);
        cmd.SetStorageBuffer(15, CellLastUsed, writable: true);
        cmd.SetStorageBuffer(16, AccumBounce, writable: true);
        cmd.SetStorageBuffer(17, useDirect ? AccumDirect! : DummyBuffer, writable: useDirect);
        cmd.SetStorageBuffer(18, useGuides ? AccumGuides! : DummyBuffer, writable: useGuides);
        cmd.SetStorageBuffer(19, useGradients ? AccumGradients! : DummyBuffer, writable: useGradients);

        uint flags = (useGuides ? 1u : 0u)
                   | (useGradients ? 2u : 0u)
                   | (dropStaleBounce ? 4u : 0u)
                   | (forceCoarseDeposit ? 8u : 0u)
                   | (tileShift == 1 ? 16u : 0u);
        cmd.PushConstants(new SparseUpdatePush
        {
            InvViewProj = invViewProj,
            Width = width,
            Height = height,
            FrameIndex = frameIndex,
            RecordCount = recordCount,
            AtmosphereEnabled = atmosphereEnabled ? 1u : 0u,
            Flags = flags,
            Pass = pass,
            DeltaTime = passDt
        });
        cmd.Dispatch((tilesX + 7) / 8, (tilesY + 7) / 8);
    }

    internal void DispatchResolve<TFrameData>(
        ICommandList cmd,
        LightChanges lightChanges,
        in TFrameData frameData,
        Vector3 cameraPos,
        float totalDt,
        float passDt,
        uint frameIndex,
        uint recordCount,
        bool cacheDirectLight,
        bool shownDirectly,
        uint pass,
        bool runTombstoneCleanup,
        float maxEvictDist = DefaultMaxEvictDist)
        where TFrameData : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var alphaFloor = pass == 0u
            ? ComputeAlphaFloor(in frameData, recordCount, totalDt)
            : CurrentAlphaFloor(totalDt);

        var useDirect = cacheDirectLight && AccumDirect is not null;
        var useGuides = Guiding && Guides is not null && AccumGuides is not null;
        var useGradients = Gradients && AccumGradients is not null;

        cmd.SetComputePipeline(_resolvePipeline);
        BindResolveBuffers(cmd, lightChanges, useDirect, useGuides, useGradients);

        uint flags = (shownDirectly ? 4u : 0u)
                   | (useGuides ? 8u : 0u)
                   | (useGradients ? 16u : 0u)
                   | (useDirect ? 32u : 0u)
                   | (lightChanges.HasDiscreteToggle ? 64u : 0u);

        var push = new ResolvePush
        {
            CameraPosMaxDist = new Vector4(cameraPos, maxEvictDist),
            FrameIndex = frameIndex,
            EvictAge = DefaultEvictAge,
            Flags = flags,
            DeltaTime = passDt,
            AlphaFloor = alphaFloor,
            DirectAlpha = SettledAlpha(totalDt, DirectSeconds),
            LightingDelta = _lightingDelta,
            Pass = pass
        };

        // Pass 1: Evict distant/stale cells, resolve Accum* with per-cell MSME + anti-firefly, and zero Accum*.
        cmd.PushConstants(push);
        cmd.Dispatch(TableSize / 256);

        // Pass 2: Reclaim dead TOMBSTONE slots not crossed by any live probe chain back to EMPTY.
        if (runTombstoneCleanup)
        {
            push.Flags = 2u;
            cmd.PushConstants(push);
            cmd.Dispatch(TableSize / 256);
        }
    }

    private void BindResolveBuffers(ICommandList cmd, LightChanges lightChanges, bool useDirect, bool useGuides, bool useGradients)
    {
        cmd.SetStorageBuffer(0, HashKeyLo, writable: true);
        cmd.SetStorageBuffer(1, HashKeyHi, writable: true);
        cmd.SetStorageBuffer(2, CellData, writable: true);
        cmd.SetStorageBuffer(3, CellCoords, writable: true);
        cmd.SetStorageBuffer(4, CellLastUsed, writable: true);
        cmd.SetStorageBuffer(5, AccumBounce, writable: true);
        cmd.SetStorageBuffer(6, MsmeState, writable: true);
        cmd.PushUniforms(7, lightChanges.Current);
        cmd.SetStorageBuffer(8, useDirect ? AccumDirect! : DummyBuffer, writable: useDirect);
        cmd.SetStorageBuffer(9, useGuides ? AccumGuides! : DummyBuffer, writable: useGuides);
        cmd.SetStorageBuffer(10, useGuides ? Guides! : DummyBuffer, writable: useGuides);
        cmd.SetStorageBuffer(11, useGradients ? AccumGradients! : DummyBuffer, writable: useGradients);
    }

    /// <summary>
    ///     How often to update the cells in a frame. Light gets one bounce further each time, which at a low frame rate takes too
    ///     long to follow a lamp that just changed.
    /// </summary>
    internal static uint UpdatePasses(float dt, bool lampsChanged) => lampsChanged ? (uint)Math.Clamp(MathF.Round(dt * 80f), 1f, 3f) : 1u;

    /// <summary>The part of an average to replace each frame, for it to replace most of itself in this many seconds.</summary>
    internal static float Alpha(float dt, float seconds) => 1f - MathF.Exp(-dt / seconds);

    /// <summary>
    ///     The same for light that settled. Below 60 FPS it takes longer than that instead, as an average over fewer frames
    ///     flickers. Light that changed doesn't wait for it.
    /// </summary>
    internal static float SettledAlpha(float dt, float seconds) => Alpha(MathF.Min(dt, 1f / 60f), seconds);

    private float CurrentAlphaFloor(float dt) =>
        float.Lerp(SteadyAlphaFloor, MathF.Min(Alpha(dt, DynamicSeconds), MaxDynamicAlpha), _lightingDelta);

    private float ComputeAlphaFloor<TFrameData>(in TFrameData frameData, uint recordCount, float dt) where TFrameData : unmanaged
    {
        if (Unsafe.SizeOf<TFrameData>() < Unsafe.SizeOf<FrameDataLightingPrefix>())
            return SteadyAlphaFloor;

        ref readonly var prefix = ref Unsafe.As<TFrameData, FrameDataLightingPrefix>(ref Unsafe.AsRef(in frameData));
        var sunDir = prefix.SunDirIntensity.Xyz;
        var sunDirLen = sunDir.Length;
        if (sunDirLen > 1e-5f) sunDir /= sunDirLen;
        var sunIntensity = prefix.SunDirIntensity.W;
        var sunColor = prefix.SunColor.Xyz;

        if (_hasPrevLighting)
        {
            var dirDot = Math.Clamp(Vector3.Dot(sunDir, _prevSunDir), -1f, 1f);
            var angleDelta = MathF.Sqrt(MathF.Max((1f - dirDot) * 2f, 0f));
            var intensityDenom = MathF.Max(MathF.Max(sunIntensity, _prevSunIntensity), 0.25f);
            var intensityDelta = MathF.Abs(sunIntensity - _prevSunIntensity) / intensityDenom;
            var colorDenom = MathF.Max(MathF.Max(sunColor.Length, _prevSunColor.Length), 0.25f);
            var colorDelta = (sunColor - _prevSunColor).Length / colorDenom;
            // Boost convergence transiently while tree archetype BLASes / large TLAS chunks stream in at startup.
            var recDiff = recordCount > _prevRecordCount ? recordCount - _prevRecordCount : _prevRecordCount - recordCount;
            var geomDelta = recDiff > Math.Max(8u, _prevRecordCount / 10u) ? 1f : 0f;

            // The changes as they would be at 60 FPS.
            var frames = dt * 60f;
            var instantDelta = MathF.Max(0f, angleDelta / frames - 0.0005f) * 20f
                             + MathF.Max(0f, intensityDelta / frames - 0.002f) * 2.5f
                             + MathF.Max(0f, colorDelta / frames - 0.002f) * 2.0f
                             + geomDelta;
            _lightingDelta = MathF.Max(Math.Clamp(instantDelta, 0f, 1f), _lightingDelta * MathF.Pow(0.85f, frames));
            if (_lightingDelta < 0.001f) _lightingDelta = 0f;
        }

        if (_refreshSeconds > 0f)
        {
            _refreshSeconds -= dt;
            _lightingDelta = 1f;
        }

        _prevSunDir = sunDir;
        _prevSunIntensity = sunIntensity;
        _prevSunColor = sunColor;
        _prevRecordCount = recordCount;
        _hasPrevLighting = true;

        return CurrentAlphaFloor(dt);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HashKeyLo.Dispose();
        HashKeyHi.Dispose();
        CellData.Dispose();
        CellCoords.Dispose();
        CellLastUsed.Dispose();
        AccumBounce.Dispose();
        MsmeState.Dispose();
        DummyBuffer.Dispose();
        AccumDirect?.Dispose();
        Guides?.Dispose();
        AccumGuides?.Dispose();
        AccumGradients?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SparseUpdatePush
    {
        public Matrix4 InvViewProj;
        public uint Width;
        public uint Height;
        public uint FrameIndex;
        public uint RecordCount;
        public uint AtmosphereEnabled;
        public uint Flags;
        public uint Pass;
        public float DeltaTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResolvePush
    {
        public Vector4 CameraPosMaxDist;
        public uint FrameIndex;
        public uint EvictAge;
        public uint Flags;
        public float DeltaTime;
        public float AlphaFloor;
        public float DirectAlpha;
        public float LightingDelta;
        public uint Pass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameDataLightingPrefix
    {
        public Matrix4 PrevViewProj;
        public Matrix4 ViewMatrix;
        public Matrix4 CascadeVP0, CascadeVP1, CascadeVP2, CascadeVP3;
        public Vector4 CascadeBias;
        public Vector4 CameraPosNear;
        public Vector4 SunDirIntensity;
        public Vector4 SunColor;
    }
}
