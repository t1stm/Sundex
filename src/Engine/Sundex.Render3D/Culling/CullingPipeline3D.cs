using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

/// <summary>
///     Two-phase GPU occlusion culling. <see cref="CullPrevVisible" /> draws what was visible last frame; the Hi-Z pyramid
///     is built from its depth; <see cref="CullNewlyVisible" /> tests every instance against it, records visibility for the
///     next frame, and draws what became visible. The cull writes indirect draws per batch, one mesh in one bucket, so each bucket
///     draws with one indirect-count call.
/// </summary>
internal sealed class CullingPipeline3D : IDisposable
{
    public const int CullPrevVisible = 0;
    public const int CullNewlyVisible = 1;
    public const int CullFrustum = 2;
    public const int CullFrustumAndHiZ = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct CullData
    {
        public Matrix4 View;
        public Vector4 Plane0, Plane1, Plane2, Plane3, Plane4, Plane5;
        public Vector4 Proj;
        public Vector4 HiZ;

        /// <summary>The main camera's position and P11, which levels of detail are measured from in every view.</summary>
        public Vector4 LodCamera;

        /// <summary>Where the sun's shadow cascades are read; casters whose shadow can't reach it are skipped.</summary>
        public ShadowReceivers3D Receivers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CullFinalizePush
    {
        public uint BatchCount;
        public uint PairsPerGroup;
        public uint SecondBucket;
        public uint Mode;
    }

    private const int CullFinalizeGroupSize = 256;

    [StructLayout(LayoutKind.Sequential)]
    private struct CullPush
    {
        public uint Mode;
        public uint InstanceCount;
        public uint Cascade;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiZPush
    {
        public Vector2i DestinationSize;
        public Vector2i SourceSize;
        public uint WriteCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TransparentSortPush
    {
        public uint Mode;
        public uint MaxInstances;
        public uint ParamK;
        public uint ParamJ;
    }

    // Transparent instances draw at full detail.
    private static readonly MeshLods NoLods = new();

    // The (instance, meshlet) pairs a task group takes, or a mesh group without a task stage.
    private readonly uint _pairsPerGroup;
    private readonly ComputePipeline _cull;
    private ComputePipeline? _cullMainView;
    private readonly ComputePipeline _cullFinalize;
    private readonly ComputePipeline _transparentSort;
    private readonly ComputePipeline _hizDepth;
    private readonly ComputePipeline _hizReduce;
    private readonly GpuOnlyBuffer?[] _visibility = new GpuOnlyBuffer?[2];
    private readonly GpuOnlyBuffer _stats = new(BufferUsage.Storage, 32);
    // One readback per frame in flight plus one, so a frame reads the statistics of the frame whose fence it waited on.
    private readonly ReadbackBuffer[] _statsReadback = [new(32), new(32), new(32)];
    private readonly bool[] _statsSlotValid = new bool[3];
    private GpuOnlyBuffer? _finalizeBlocks;
    private int _finalizeBlockCapacity;
    private int _visibilityCapacity;
    // Hi-Z pyramids of each frame's finished depth, alternating: one is written this frame, the other is last frame's.
    private readonly GPUTexture?[] _finalHiZ = new GPUTexture?[2];
    private int _finalSlot;
    private bool _finalBuiltLastFrame;
    private Matrix4 _finalViewProjection;
    private int _frame;
    private bool _hasActiveWork;
    private bool _statsZeroed;

    public CullingPipeline3D(Render3DShaders shaders, bool meshShaders, bool taskShaders)
    {
        MeshShaders = meshShaders;
        _pairsPerGroup = taskShaders ? 32u : 1u;
        _cull = new ComputePipeline(shaders.Cull);
        _cullFinalize = new ComputePipeline(shaders.CullFinalize);
        _transparentSort = new ComputePipeline(shaders.TransparentSort);
        _hizDepth = new ComputePipeline(shaders.HiZDepth);
        _hizReduce = new ComputePipeline(shaders.HiZReduce);
        Opaque = new SceneBatches(2);
        TransparentBatches = new SceneBatches(1);
        PrevVisible = new DrawList();
        NewlyVisible = new DrawList();
        Transparent = new DrawList();
        for (var c = 0; c < Cascades.Length; c++) Cascades[c] = new DrawList();
    }

    public bool MeshShaders { get; }
    public CullingStats LastStats { get; private set; }
    public SceneBatches Opaque { get; }
    public SceneBatches TransparentBatches { get; }
    public DrawList PrevVisible { get; }
    public DrawList NewlyVisible { get; }
    public DrawList Transparent { get; }
    public DrawList[] Cascades { get; } = new DrawList[ShadowCascades.CascadeCount];
    public GPUTexture? HiZ { get; private set; }
    /// <summary>This frame's Hi-Z of the finished depth, when <see cref="Prepare" /> was asked for one.</summary>
    public GPUTexture? FinalHiZ => _finalHiZ[_finalSlot];

    /// <summary>Last frame's <see cref="FinalHiZ" />, when it was built at this frame's size.</summary>
    public GPUTexture? HistoryHiZ { get; private set; }

    /// <summary>The unjittered view-projection <see cref="HistoryHiZ" /> was drawn with.</summary>
    public Matrix4 HistoryViewProjection { get; private set; }

    /// <summary>Keeps the history as it is, so what it hid stays hidden while the camera moves.</summary>
    public bool FreezeHistory { get; set; }

    /// <summary>Whether this frame's history is a frozen one.</summary>
    public bool HistoryFrozen => FreezeHistory && HistoryHiZ is not null;

    /// <summary>
    ///     What the main view draws each opaque instance with this frame: its level of detail's batch in the high 24 bits, and
    ///     how far that has taken the shape of the next level in the low 8. Holds only for instances in <see cref="PrevVisible" />
    ///     or <see cref="NewlyVisible" />, and is null unless <see cref="Prepare" /> was asked for it.
    /// </summary>
    public GpuOnlyBuffer? InstanceFrameMeta { get; private set; }

    public GpuOnlyBuffer PreviousVisibility => _visibility[_frame & 1]!;
    public GpuOnlyBuffer CurrentVisibility => _visibility[(_frame + 1) & 1]!;

    /// <summary>
    ///     Rebuilds the batches and lists for changed scenes and sizes the Hi-Z pyramid to the frame. With
    ///     <paramref name="finalHiZ" />, also sizes the pyramid of the finished depth and makes last frame's the history. With
    ///     <paramref name="instanceFrameMeta" />, the main view's culling fills <see cref="InstanceFrameMeta" />.
    /// </summary>
    public void Prepare(ICommandList commands, Scene3DData scene, int width, int height, bool finalHiZ = false,
        bool instanceFrameMeta = false)
    {
        _frame++;
        if (Opaque.Update(commands, scene.OpaqueScene, scene.MeshPool, scene.Materials, scene.Lods, transparent: false))
        {
            PrevVisible.Resize(commands, Opaque, MeshShaders);
            NewlyVisible.Resize(commands, Opaque, MeshShaders);
            foreach (var list in Cascades) list.Resize(commands, Opaque, MeshShaders);
            EnsureFinalizeBlocks(Opaque.BatchCount);
        }
        // Transparent geometry always draws through the vertex path, sorted per-instance back-to-front.
        if (TransparentBatches.Update(commands, scene.TransparentScene, scene.MeshPool, scene.Materials, NoLods, transparent: true))
            Transparent.ResizeSorted(commands, scene.TransparentScene.InstanceCount);

        _hasActiveWork = (scene.OpaqueScene.InstanceCount > 0 && Opaque.BatchCount > 0)
                      || (scene.TransparentScene.InstanceCount > 0 && TransparentBatches.BatchCount > 0);
        if (!_hasActiveWork)
        {
            if (!_statsZeroed)
            {
                commands.FillBuffer(_stats, 0, 32, 0);
                _statsZeroed = true;
            }
            Array.Clear(_statsSlotValid);
            LastStats = default;
        }
        else
        {
            _statsZeroed = false;
        }

        var instances = Math.Max(1, scene.OpaqueScene.InstanceCount);
        if (instances > _visibilityCapacity)
        {
            for (var i = 0; i < 2; i++)
            {
                _visibility[i]?.Dispose();
                var buffer = new GpuOnlyBuffer(BufferUsage.Storage, instances * sizeof(uint));
                _visibility[i] = buffer;
                commands.FillBuffer(buffer, 0, instances * sizeof(uint), 0);
            }
            _visibilityCapacity = instances;
        }
        PrepareInstanceFrameMeta(commands, instanceFrameMeta ? instances * sizeof(uint) : 0);

        // Power-of-two levels, so each level halves the one above exactly.
        var hizWidth = 1 << Math.Max(0, (int)Math.Log2(Math.Max(1, width)));
        var hizHeight = 1 << Math.Max(0, (int)Math.Log2(Math.Max(1, height)));
        if (HiZ is null || HiZ.Width != hizWidth || HiZ.Height != hizHeight)
        {
            HiZ?.Dispose();
            HiZ = CreateHiZ(hizWidth, hizHeight);
        }
        PrepareFinalHiZ(finalHiZ, hizWidth, hizHeight);
    }

    private void PrepareInstanceFrameMeta(ICommandList commands, int bytes)
    {
        if (bytes > 0 && InstanceFrameMeta?.Capacity >= bytes) return;
        InstanceFrameMeta?.Dispose();
        InstanceFrameMeta = null;
        if (bytes == 0) return;
        InstanceFrameMeta = new GpuOnlyBuffer(BufferUsage.Storage, bytes);
        commands.FillBuffer(InstanceFrameMeta, 0, bytes, 0);
    }

    private void PrepareFinalHiZ(bool wanted, int width, int height)
    {
        var builtLastFrame = _finalBuiltLastFrame;
        _finalBuiltLastFrame = false;
        if (!wanted)
        {
            HistoryHiZ = null;
            return;
        }

        var last = _finalHiZ[_finalSlot];
        if (FreezeHistory && HistoryHiZ is not null && HistoryHiZ.Width == width && HistoryHiZ.Height == height)
        {
            // The frozen history keeps its slot; this frame writes the other.
            _finalSlot = ReferenceEquals(_finalHiZ[0], HistoryHiZ) ? 1 : 0;
        }
        else
        {
            HistoryHiZ = builtLastFrame && last is not null && last.Width == width && last.Height == height ? last : null;
            HistoryViewProjection = _finalViewProjection;
            _finalSlot ^= 1;
        }

        for (var i = 0; i < 2; i++)
        {
            if (_finalHiZ[i] is { } t && t.Width == width && t.Height == height) continue;
            if (ReferenceEquals(_finalHiZ[i], HistoryHiZ)) HistoryHiZ = null;
            _finalHiZ[i]?.Dispose();
            _finalHiZ[i] = CreateHiZ(width, height);
        }
    }

    /// <summary>Records that this frame's <see cref="FinalHiZ" /> is built, drawn with <paramref name="viewProjection" />.</summary>
    public void MarkFinalHiZ(in Matrix4 viewProjection)
    {
        _finalBuiltLastFrame = true;
        _finalViewProjection = viewProjection;
    }

    private static GPUTexture CreateHiZ(int width, int height) => new()
    {
        Width = width,
        Height = height,
        Format = TextureFormat.R32Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = (int)Math.Log2(Math.Max(width, height)) + 1,
        MipmapMode = MipmapMode.Disabled
    };

    /// <summary>Clears every list's draws and the statistics for a new frame.</summary>
    public void ResetLists(ICommandList commands)
    {
        commands.FillBuffer(_stats, 0, 32, 0);
        PrevVisible.Reset(commands, Opaque);
        NewlyVisible.Reset(commands, Opaque);
        foreach (var list in Cascades) list.Reset(commands, Opaque);
        Transparent.Reset(commands, TransparentBatches);
    }

    public void Cull(ICommandList commands, int mode, GpuScene scene, SceneBatches batches, DrawList list, in CullData data,
        uint cascade = 0u)
    {
        if (scene.InstanceCount == 0 || batches.BatchCount == 0) return;
        // Shadow cascades and transparent instances keep out of the main view's records.
        var meta = mode is CullPrevVisible or CullNewlyVisible ? InstanceFrameMeta : null;
        commands.SetComputePipeline(meta is null
            ? _cull
            : _cullMainView ??= new ComputePipeline(_cull.Shader, default(ShaderConstants).With("WriteFrameMeta", true)));
        commands.PushUniforms(8, data);
        commands.SetStorageBuffer(2, scene.BoundsBuffer, writable: false);
        commands.SetStorageBuffer(3, batches.InstanceBatch, writable: false);
        commands.SetStorageBuffer(4, batches.Batches, writable: false);
        commands.SetStorageBuffer(5, PreviousVisibility, writable: false);
        commands.SetStorageBuffer(6, CurrentVisibility, writable: true);
        commands.SetStorageBuffer(9, list.SortedPerInstance ? list.VisibleEntries! : list.InstanceIds!, writable: true);
        commands.SetStorageBuffer(10, list.Counters!, writable: true);
        commands.SetTexture(11, HiZ!, Sampler.MinReduction);
        commands.SetStorageBuffer(12, _stats, writable: true);
        commands.SetStorageBuffer(13, batches.LodSizes, writable: false);
        commands.SetStorageBuffer(14, scene.FlagBuffer, writable: false);
        // The shader declares it either way, so what doesn't write it gets some other buffer.
        commands.SetStorageBuffer(15, meta ?? CurrentVisibility, writable: true);
        commands.PushConstants(new CullPush
        {
            Mode = (uint)mode,
            InstanceCount = (uint)scene.InstanceCount,
            Cascade = cascade
        });
        commands.Dispatch((scene.InstanceCount + 63) / 64);

        if (list.SortedPerInstance) return;
        var batchCount = batches.BatchCount;
        var blockCount = EnsureFinalizeBlocks(batchCount);
        var pairsPerGroup = list.MeshPath ? _pairsPerGroup : 0u;
        var secondBucket = (uint)batches.Buckets[1].First;

        commands.SetComputePipeline(_cullFinalize);
        commands.SetStorageBuffer(4, batches.Batches, writable: false);
        commands.SetStorageBuffer(5, batches.VertexTemplate, writable: false);
        commands.SetStorageBuffer(6, _finalizeBlocks!, writable: true);
        commands.SetStorageBuffer(7, list.Commands!, writable: true);
        commands.SetStorageBuffer(10, list.Counters!, writable: true);

        if (blockCount == 1)
        {
            commands.PushConstants(new CullFinalizePush
            {
                BatchCount = (uint)batchCount,
                PairsPerGroup = pairsPerGroup,
                SecondBucket = secondBucket,
                Mode = 0u
            });
            commands.Dispatch(1);
            return;
        }

        commands.PushConstants(new CullFinalizePush
        {
            BatchCount = (uint)batchCount,
            PairsPerGroup = pairsPerGroup,
            SecondBucket = secondBucket,
            Mode = 1u
        });
        commands.Dispatch(blockCount);

        commands.PushConstants(new CullFinalizePush
        {
            BatchCount = (uint)batchCount,
            PairsPerGroup = pairsPerGroup,
            SecondBucket = secondBucket,
            Mode = 2u
        });
        commands.Dispatch(1);

        commands.PushConstants(new CullFinalizePush
        {
            BatchCount = (uint)batchCount,
            PairsPerGroup = pairsPerGroup,
            SecondBucket = secondBucket,
            Mode = 3u
        });
        commands.Dispatch(blockCount);
    }

    private int EnsureFinalizeBlocks(int batchCount)
    {
        var blockCount = Math.Max(1, (batchCount + CullFinalizeGroupSize - 1) / CullFinalizeGroupSize);
        if (_finalizeBlocks is not null && blockCount <= _finalizeBlockCapacity) return blockCount;
        _finalizeBlocks?.Dispose();
        _finalizeBlockCapacity = blockCount;
        _finalizeBlocks = new GpuOnlyBuffer(BufferUsage.Storage, blockCount * 2 * sizeof(uint));
        return blockCount;
    }

    public void SortTransparents(ICommandList commands, int maxInstances)
    {
        if (maxInstances <= 0 || Transparent.VisibleEntries is null) return;

        commands.SetComputePipeline(_transparentSort);
        commands.SetStorageBuffer(2, Transparent.VisibleEntries, writable: true);
        commands.SetStorageBuffer(3, Transparent.Counters!, writable: false);
        commands.SetStorageBuffer(4, TransparentBatches.InstanceBatch, writable: false);
        commands.SetStorageBuffer(5, TransparentBatches.VertexTemplate, writable: false);
        commands.SetStorageBuffer(6, Transparent.InstanceIds!, writable: true);
        commands.SetStorageBuffer(7, Transparent.Commands!, writable: true);

        if (maxInstances <= 1024)
        {
            commands.PushConstants(new TransparentSortPush
            {
                Mode = 0u,
                MaxInstances = (uint)maxInstances
            });
            commands.Dispatch(1);
            return;
        }

        var pow2 = (uint)Transparent.SortedPow2Capacity;
        commands.PushConstants(new TransparentSortPush
        {
            Mode = 1u,
            MaxInstances = (uint)maxInstances,
            ParamK = pow2
        });
        commands.Dispatch(((int)pow2 + 511) / 512);

        var pairGroups = ((int)(pow2 >> 1) + 511) / 512;
        for (var k = 2u; k <= pow2; k <<= 1)
        {
            for (var j = k >> 1; j > 0u; j >>= 1)
            {
                commands.PushConstants(new TransparentSortPush
                {
                    Mode = 2u,
                    MaxInstances = pow2,
                    ParamK = k,
                    ParamJ = j
                });
                commands.Dispatch(pairGroups);
            }
        }

        commands.PushConstants(new TransparentSortPush
        {
            Mode = 3u,
            MaxInstances = (uint)maxInstances
        });
        commands.Dispatch((maxInstances + 511) / 512);
    }

    public void BuildHiZ(ICommandList commands, GPUTexture depth) => BuildHiZ(commands, depth, HiZ!);

    /// <summary>Builds <paramref name="hiz" />, a pyramid as <see cref="Prepare" /> sizes them, from <paramref name="depth" />.</summary>
    public void BuildHiZ(ICommandList commands, GPUTexture depth, GPUTexture hiz)
    {
        var maxMip = hiz.MipLevels - 1;
        var firstWriteCount = Math.Min(6, hiz.MipLevels);

        commands.SetComputePipeline(_hizDepth);
        commands.SetTexture(2, depth, Sampler.NearestClamp);
        for (var i = 0; i < 6; i++)
            commands.SetStorageTexture(3 + i, hiz, Math.Min(i, maxMip));
        commands.PushConstants(new HiZPush
        {
            DestinationSize = new Vector2i(hiz.Width, hiz.Height),
            SourceSize = new Vector2i(depth.Width, depth.Height),
            WriteCount = (uint)firstWriteCount
        });
        commands.Dispatch((hiz.Width + 31) / 32, (hiz.Height + 31) / 32);

        if (hiz.MipLevels <= firstWriteCount) return;

        commands.SetComputePipeline(_hizReduce);
        for (var srcMip = firstWriteCount - 1; srcMip < maxMip; srcMip += 5)
        {
            var writeCount = Math.Min(5, maxMip - srcMip);
            var source = new Vector2i(Math.Max(1, hiz.Width >> srcMip), Math.Max(1, hiz.Height >> srcMip));
            var destination = new Vector2i(Math.Max(1, hiz.Width >> (srcMip + 1)), Math.Max(1, hiz.Height >> (srcMip + 1)));
            commands.SetStorageTexture(2, hiz, srcMip);
            for (var i = 0; i < 5; i++)
                commands.SetStorageTexture(3 + i, hiz, Math.Min(srcMip + 1 + i, maxMip));
            commands.PushConstants(new HiZPush
            {
                DestinationSize = destination,
                SourceSize = source,
                WriteCount = (uint)writeCount
            });
            commands.Dispatch((destination.X + 15) / 16, (destination.Y + 15) / 16);
        }
    }

    public void ReadStats(ICommandList commands)
    {
        var slot = _frame % _statsReadback.Length;
        commands.CopyToReadback(_stats, 0, _statsReadback[slot], 20);
        _statsSlotValid[slot] = true;
    }

    public bool TryUpdateStats()
    {
        if (!_hasActiveWork)
        {
            LastStats = default;
            return false;
        }
        var slot = (_frame + 1) % _statsReadback.Length;
        if (!_statsSlotValid[slot]) return false;
        Span<byte> bytes = stackalloc byte[32];
        if (!_statsReadback[slot].TryRead(bytes, out _)) return false;
        LastStats = MemoryMarshal.Read<CullingStats>(bytes);
        return true;
    }

    /// <summary>Planes for <see cref="CullData" /> from a row-vector view-projection: left, right, bottom, top, far, near.</summary>
    public static void ExtractPlanes(in Matrix4 vp, ref CullData data)
    {
        var c0 = vp.Column0;
        var c1 = vp.Column1;
        var c2 = vp.Column2;
        var c3 = vp.Column3;
        data.Plane0 = Normalize(c3 + c0);
        data.Plane1 = Normalize(c3 - c0);
        data.Plane2 = Normalize(c3 + c1);
        data.Plane3 = Normalize(c3 - c1);
        data.Plane4 = Normalize(c2);       // reversed Z: z >= 0
        data.Plane5 = Normalize(c3 - c2);  // z <= w
    }

    private static Vector4 Normalize(Vector4 plane)
    {
        var length = plane.Xyz.Length;
        return length > 1e-6f ? plane / length : plane;
    }

    public void Dispose()
    {
        Opaque.Dispose();
        TransparentBatches.Dispose();
        PrevVisible.Dispose();
        NewlyVisible.Dispose();
        Transparent.Dispose();
        foreach (var list in Cascades) list.Dispose();
        foreach (var buffer in _visibility) buffer?.Dispose();
        _finalizeBlocks?.Dispose();
        InstanceFrameMeta?.Dispose();
        _stats.Dispose();
        foreach (var readback in _statsReadback) readback.Dispose();
        HiZ?.Dispose();
        foreach (var t in _finalHiZ) t?.Dispose();
    }
}
