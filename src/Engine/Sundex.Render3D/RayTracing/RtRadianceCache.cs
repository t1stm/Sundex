using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using BitOperations = System.Numerics.BitOperations;

namespace Sundex.Render3D;

/// <summary>
///     Phase 5 real-time world-space spatial-hash radiance cache.
///     Maintains a 1,048,576-slot open-addressed hash table indexed by camera-adaptive world cell, 6-axis normal face,
///     and LOD level, updated via compute RayQuery passes and read by forward passes via Buffer Device Address.
/// </summary>
public sealed class RtRadianceCache : IDisposable
{
    public const int TableSize = 1 << 20; // 1,048,576 slots
    public const int DefaultMaxUpdatesPerFrame = 20480; // 320 workgroups x 64 threads
    public const int MaxActiveListCapacity = 32768;
    public const uint DefaultEvictAge = 160u;
    public const float DefaultMaxEvictDist = 145f;
    // How long the cells take to replace most of their light, settled and after a change.
    private const float SteadySeconds = 2.2f;
    private const float DirectSeconds = 0.408f; // the direct light that they hold
    private const float DynamicSeconds = 0.10255f;
    private const float MaxDynamicAlpha = 0.5f;
    // What blocks of cells judge changes by.
    private const float BlockSeconds = 0.1f;
    private const float BlockNoiseSeconds = 1.1f;
    // Must match RT_CACHE_BLOCKS and RtCacheBlock in r3d_rt_cache_common.
    private const int Blocks = 4096;
    private const int BlockStride = 32;

    private readonly ComputePipeline _seedPipeline;
    private readonly ComputePipeline _evictPipeline;
    private readonly ComputePipeline[] _updatePipelines;
    private readonly ComputePipeline _blocksPipeline;
    private readonly GpuOnlyBuffer _blocks = new(BufferUsage.Storage, Blocks * BlockStride);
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

    internal RtRadianceCache(Render3DShaders shaders)
    {
        _seedPipeline = new ComputePipeline(shaders.RtCacheSeed) { FixedSubgroupSize = true };
        _evictPipeline = new ComputePipeline(shaders.RtCacheEvict);
        _updatePipelines = CreateBouncePipelines(shaders.RtCacheUpdate);
        _blocksPipeline = new ComputePipeline(shaders.RtCacheBlocks);

        // Storage | AccelerationStructureBuildInput guarantees SHADER_DEVICE_ADDRESS_BIT in VkBufferResource.
        const BufferUsage bdaStorage = BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput;
        HashKeyLo = new GpuOnlyBuffer(bdaStorage, TableSize * sizeof(uint));
        HashKeyHi = new GpuOnlyBuffer(bdaStorage, TableSize * sizeof(uint));
        CellData = new GpuOnlyBuffer(bdaStorage, TableSize * 3 * 16); // two float4 per slot of bounced light, then one of direct light (r3d_rt_cache_common.slang)
        CellMeta = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16); // RtCacheMeta (16 bytes)
        CellLastUsed = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * sizeof(uint));
        ActiveCellList = new GpuOnlyBuffer(BufferUsage.Storage, MaxActiveListCapacity * sizeof(uint));
        DispatchArgs = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, 4 * sizeof(uint));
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
    public GpuOnlyBuffer CellMeta { get; }
    public GpuOnlyBuffer CellLastUsed { get; }
    public GpuOnlyBuffer ActiveCellList { get; }
    public GpuOnlyBuffer DispatchArgs { get; }

    /// <summary>Where each cell's light comes from, once <see cref="Guiding" /> was on.</summary>
    internal GpuOnlyBuffer? Guides { get; private set; }

    /// <summary>Whether the cells also learn where their light comes from.</summary>
    internal bool Guiding { get; set; }

    public int MaxUpdatesPerFrame { get; set; } = DefaultMaxUpdatesPerFrame;

    /// <summary>Rays traced for a cell each time it is updated: 1, 2, 4 or 8.</summary>
    public uint RaysPerCell
    {
        get;
        set => field = BitOperations.RoundUpToPowerOf2(Math.Clamp(value, 1u, 8u));
    } = 2u;

    /// <summary>
    ///     Makes cells also learn how their light changes with the surface's direction. Curved surfaces then show less of the six
    ///     directions that cells are kept for.
    /// </summary>
    public bool Gradients { get; set; }

    public bool IsInitialized => _initialized;

    /// <summary>Schedules a full table clear on the next cache eviction pass.</summary>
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
    public void EnsureInitialized(ICommandList cmd)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized) return;

        cmd.FillBuffer(HashKeyLo, 0, HashKeyLo.Capacity, 0u);
        cmd.FillBuffer(HashKeyHi, 0, HashKeyHi.Capacity, 0u);
        cmd.FillBuffer(CellData, 0, CellData.Capacity, 0u);
        cmd.FillBuffer(CellMeta, 0, CellMeta.Capacity, 0u);
        cmd.FillBuffer(CellLastUsed, 0, CellLastUsed.Capacity, 0u);
        cmd.FillBuffer(ActiveCellList, 0, ActiveCellList.Capacity, 0u);
        cmd.FillBuffer(DispatchArgs, 0, DispatchArgs.Capacity, 0u);
        cmd.FillBuffer(_blocks, 0, _blocks.Capacity, 0u);
        _initialized = true;
    }

    public void DispatchSeed(
        ICommandList cmd,
        GpuAccelerationStructure tlas,
        GpuBuffer records,
        GpuBuffer materials,
        GPUTexture depthTex,
        in Matrix4 invViewProj,
        Vector4 cameraPosNear,
        uint width,
        uint height,
        uint frameIndex,
        uint recordCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tilesX = ((int)width + 3) >> 2;
        var tilesY = ((int)height + 3) >> 2;
        if (tilesX <= 0 || tilesY <= 0) return;

        cmd.SetComputePipeline(_seedPipeline);
        cmd.SetAccelerationStructure(0, tlas);
        cmd.SetStorageBuffer(1, records, writable: false);
        cmd.SetStorageBuffer(2, materials, writable: false);
        cmd.SetTexture(3, depthTex, Sampler.NearestClamp);
        cmd.SetStorageBuffer(4, HashKeyLo, writable: true);
        cmd.SetStorageBuffer(5, HashKeyHi, writable: true);
        cmd.SetStorageBuffer(6, CellData, writable: true);
        cmd.SetStorageBuffer(7, CellMeta, writable: true);
        cmd.SetStorageBuffer(8, CellLastUsed, writable: true);
        cmd.PushConstants(new SeedPush
        {
            InvViewProj = invViewProj,
            CameraPosNear = cameraPosNear,
            Width = width,
            Height = height,
            FrameIndex = frameIndex,
            RecordCount = recordCount,
            SeedFrames = RenderRates.CacheSeedFrames
        });
        cmd.Dispatch((tilesX + 7) / 8, (tilesY + 7) / 8);
    }

    public void DispatchEvictAndCompact(
        ICommandList cmd,
        uint frameIndex,
        Vector3 cameraPos,
        float maxEvictDist = DefaultMaxEvictDist,
        bool flushAllStride = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var maxUpdates = (uint)Math.Clamp(MaxUpdatesPerFrame, 64, MaxActiveListCapacity);
        var forceClear = _forceClearNextFrame ? 1u : 0u;
        _forceClearNextFrame = false;

        if (forceClear != 0u)
        {
            cmd.FillBuffer(_blocks, 0, _blocks.Capacity, 0u);
            if (Guides is not null) cmd.FillBuffer(Guides, 0, Guides.Capacity, 0u);
        }
        cmd.FillBuffer(DispatchArgs, 0, DispatchArgs.Capacity, 0u);
        cmd.SetComputePipeline(_evictPipeline);
        cmd.SetStorageBuffer(0, HashKeyLo, writable: true);
        cmd.SetStorageBuffer(1, HashKeyHi, writable: true);
        cmd.SetStorageBuffer(2, CellData, writable: true);
        cmd.SetStorageBuffer(3, CellMeta, writable: false);
        cmd.SetStorageBuffer(4, CellLastUsed, writable: true);
        cmd.SetStorageBuffer(5, ActiveCellList, writable: true);
        cmd.SetStorageBuffer(6, DispatchArgs, writable: true);

        var push = new EvictPush
        {
            CameraPosMaxDist = new Vector4(cameraPos, maxEvictDist),
            FrameIndex = frameIndex,
            MaxUpdates = maxUpdates,
            EvictAge = DefaultEvictAge,
            Flags = forceClear | (flushAllStride ? 4u : 0u),
            RaysPerCell = RaysPerCell
        };

        // Pass 1: Evict stale/distant cells (to TOMBSTONE, or EMPTY on ForceClear) and compact active cells.
        cmd.PushConstants(push);
        cmd.Dispatch(TableSize / 256);

        // Pass 2: Reclaim dead TOMBSTONE slots not crossed by any live probe chain back to EMPTY.
        // VkCommandList automatically inserts a COMPUTE write->read/write barrier on HashKeyLo between dispatches.
        if (forceClear == 0u)
        {
            push.Flags = 2u;
            cmd.PushConstants(push);
            cmd.Dispatch(TableSize / 256);
        }
    }

    internal void DispatchTraceUpdate<TFrameData>(
        ICommandList cmd,
        GpuAccelerationStructure tlas,
        GpuBuffer records,
        GpuBuffer materials,
        GpuBuffer lightBounds,
        GpuBuffer lightShades,
        GpuBuffer lightGrid,
        GPUTexture skyLut,
        GPUTexture shadowMap,
        LightChanges lightChanges,
        in TFrameData frameData,
        float dt,
        uint frameIndex,
        uint recordCount,
        bool atmosphereEnabled,
        bool useShadowMap,
        bool cacheDirectLight,
        bool shownDirectly)
        where TFrameData : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var maxUpdates = (uint)Math.Clamp(MaxUpdatesPerFrame, 64, MaxActiveListCapacity);
        var alphaFloor = ComputeAlphaFloor(in frameData, recordCount, dt);

        // The cells would still hold direct light or stale guiding lobes from before these turned on.
        if (cacheDirectLight && _cacheDirectLight == false || Guiding && _guiding == false) RequestClear();
        _cacheDirectLight = cacheDirectLight;
        _guiding = Guiding;

        cmd.SetComputePipeline(_updatePipelines[BouncePipeline(useShadowMap, cacheDirectLight)]);
        cmd.SetAccelerationStructure(0, tlas);
        cmd.SetStorageBuffer(1, records, writable: false);
        cmd.SetStorageBuffer(2, materials, writable: false);
        cmd.SetStorageBuffer(3, lightBounds, writable: false);
        cmd.SetStorageBuffer(4, lightShades, writable: false);
        cmd.SetTexture(5, skyLut, Sampler.LinearMipmapRepeat);
        cmd.SetStorageBuffer(6, HashKeyLo, writable: true);
        cmd.SetStorageBuffer(7, HashKeyHi, writable: true);
        cmd.PushUniforms(8, in frameData);
        cmd.SetStorageBuffer(9, CellData, writable: true);
        cmd.SetStorageBuffer(10, CellMeta, writable: true);
        cmd.SetStorageBuffer(11, CellLastUsed, writable: true);
        cmd.SetStorageBuffer(12, ActiveCellList, writable: false);
        cmd.SetStorageBuffer(13, DispatchArgs, writable: false);
        cmd.SetTexture(14, shadowMap, Sampler.ShadowCompare);
        cmd.SetStorageBuffer(15, lightGrid, writable: false);
        cmd.PushUniforms(16, lightChanges.Current);
        cmd.SetStorageBuffer(17, _blocks, writable: true);
        if (Guiding && Guides is null)
        {
            Guides = new GpuOnlyBuffer(BufferUsage.Storage, TableSize * 16);
            cmd.FillBuffer(Guides, 0, Guides.Capacity, 0u);
        }
        cmd.SetStorageBuffer(18, Guides ?? _blocks, writable: true);
        // On a discrete lamp toggle/note, flush 4 cache passes in the same frame (changed cells only): pass 0 drops stale
        // bounce, passes 1-2 rebuild clean 2nd-3rd bounce around corners, and pass 3 blends 8 more rays into pass 2.
        // Continuous camera/flashlight movement stays on the normal framerate-adaptive UpdatePasses (1 pass at 60 FPS).
        var discreteToggle = lightChanges.HasDiscreteToggle;
        var passes = discreteToggle
            ? Math.Max(UpdatePasses(dt, true), 4u)
            : UpdatePasses(dt, lightChanges.Current.Count > 0);
        uint flushFlags = discreteToggle ? 3u : 0u;
        var push = new UpdatePush
        {
            FrameIndex = frameIndex,
            RecordCount = recordCount,
            AtmosphereEnabled = atmosphereEnabled ? 1u : 0u,
            RaysPerCell = RaysPerCell,
            MaxUpdates = maxUpdates,
            AlphaFloor = alphaFloor,
            DeltaTime = dt / passes,
            DirectAlpha = SettledAlpha(dt, DirectSeconds),
            Gradients = Gradients ? 1u : 0u,
            Shown = shownDirectly ? 1u : 0u,
            Guides = Guiding ? 1u : 0u,
            FlushFlags = flushFlags
        };
        for (; push.Pass < passes; push.Pass++)
        {
            cmd.PushConstants(push);
            cmd.DispatchIndirect(DispatchArgs, 0);
        }

        cmd.SetComputePipeline(_blocksPipeline);
        cmd.SetStorageBuffer(0, _blocks, writable: true);
        cmd.PushConstants(new BlocksPush { Alpha = Alpha(dt, BlockSeconds), NoiseAlpha = Alpha(dt, BlockNoiseSeconds) });
        cmd.Dispatch(Blocks / 64);
    }

    /// <summary>
    ///     How often to update the cells in a frame. Light gets one bounce further each time, which at a low frame rate takes too
    ///     long to follow a lamp that just changed.
    /// </summary>
    internal static uint UpdatePasses(float dt, bool lampsChanged) => lampsChanged ? (uint)Math.Clamp(MathF.Round(dt * 80f), 1f, 3f) : 1u;

    private uint _prevRecordCount;

    /// <summary>The part of an average to replace each frame, for it to replace most of itself in this many seconds.</summary>
    internal static float Alpha(float dt, float seconds) => 1f - MathF.Exp(-dt / seconds);

    /// <summary>
    ///     The same for light that settled. Below 60 FPS it takes longer than that instead, as an average over fewer frames
    ///     flickers. Light that changed doesn't wait for it.
    /// </summary>
    internal static float SettledAlpha(float dt, float seconds) => Alpha(MathF.Min(dt, 1f / 60f), seconds);

    private float ComputeAlphaFloor<TFrameData>(in TFrameData frameData, uint recordCount, float dt) where TFrameData : unmanaged
    {
        var steady = SettledAlpha(dt, SteadySeconds);
        if (Unsafe.SizeOf<TFrameData>() < Unsafe.SizeOf<FrameDataLightingPrefix>())
            return steady;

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

        return float.Lerp(steady, MathF.Min(Alpha(dt, DynamicSeconds), MaxDynamicAlpha), _lightingDelta);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HashKeyLo.Dispose();
        HashKeyHi.Dispose();
        CellData.Dispose();
        CellMeta.Dispose();
        CellLastUsed.Dispose();
        ActiveCellList.Dispose();
        DispatchArgs.Dispose();
        _blocks.Dispose();
        Guides?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SeedPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPosNear;
        public uint Width;
        public uint Height;
        public uint FrameIndex;
        public uint RecordCount;
        public uint SeedFrames;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EvictPush
    {
        public Vector4 CameraPosMaxDist;
        public uint FrameIndex;
        public uint MaxUpdates;
        public uint EvictAge;
        public uint Flags;
        public uint RaysPerCell;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlocksPush
    {
        public float Alpha, NoiseAlpha;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct UpdatePush
    {
        public uint FrameIndex;
        public uint RecordCount;
        public uint AtmosphereEnabled;
        public uint RaysPerCell;
        public uint MaxUpdates;
        public float AlphaFloor;
        public uint Pass;
        public float DeltaTime;
        public float DirectAlpha;
        public uint Gradients;
        public uint Shown;
        public uint Guides;
        public uint FlushFlags;
    }
}
