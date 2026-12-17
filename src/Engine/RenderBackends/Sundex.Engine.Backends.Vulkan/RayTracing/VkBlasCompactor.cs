using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.RayTracing;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

/// <summary>
///     Zero-stall async BLAS compactor backed by per-FrameSlot compacted-size query pools.
///     Queries are written after BLAS builds and harvested when the same FrameSlot is recycled
///     after its timeline semaphore completes.
/// </summary>
internal sealed unsafe class VkBlasCompactor : IDisposable
{
    private const int QueryPoolCapacity = 64;

    private readonly VkGraphicsDevice _vk;
    private readonly SlotState[] _slots = new SlotState[VkGraphicsDevice.FramesInFlight];
    private readonly Queue<ReadyCompaction> _readyToCompact = new();
    private readonly Queue<DeferredRequest> _deferredRequests = new();
    private bool _disposed;

    public VkBlasCompactor(VkGraphicsDevice vk)
    {
        _vk = vk;
        var qInfo = new VkQueryPoolCreateInfo
        {
            sType = VkStructureType.StructureTypeQueryPoolCreateInfo,
            queryType = VkQueryType.QueryTypeAccelerationStructureCompactedSizeKhr,
            queryCount = QueryPoolCapacity
        };

        for (var i = 0; i < _slots.Length; i++)
        {
            VkQueryPool pool;
            VkGraphicsDevice.Check(Vk.CreateQueryPool(vk.Device, &qInfo, null, &pool),
                "vkCreateQueryPool(asCompaction)");
            Vk.ResetQueryPool(vk.Device, pool, 0, QueryPoolCapacity);
            _slots[i] = new SlotState(pool);
        }
    }

    public void RequestCompaction(VkCommandList cmdList, GpuAccelerationStructure blas)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (blas.IsTopLevel)
            throw new ArgumentException("Only bottom-level acceleration structures can be compacted.", nameof(blas));

        VkAccelerationStructureResource res;
        VkAccelerationStructureKHR handle;
        int build;
        lock (blas.Backing)
        {
            res = blas.Backing.Get<VkAccelerationStructureResource>(_vk)
                  ?? throw new InvalidOperationException("BLAS must be built before requesting compaction.");
            if (!res.HasBeenBuilt || res.Handle == VkAccelerationStructureKHR.Zero)
                throw new InvalidOperationException("BLAS must be built before requesting compaction.");
            if (!res.BuildFlags.HasFlag(AccelerationStructureFlags.AllowCompaction))
                throw new InvalidOperationException(
                    "BLAS must be built with AccelerationStructureFlags.AllowCompaction before requesting compaction.");
            if (res.IsCompacted || res.CompactionRequested)
                return;

            res.CompactionRequested = true;
            handle = res.Handle;
            build = res.BuildCount;
        }

        var slot = _slots[_vk.CurrentFrameIndex];
        if (slot.Pending.Count >= QueryPoolCapacity)
        {
            _deferredRequests.Enqueue(new DeferredRequest(blas, res, handle, build));
            return;
        }

        EmitAsBuildToAsBuildBarrier(cmdList.MainCommandBuffer);
        WriteCompactionQuery(cmdList.MainCommandBuffer, slot, blas, res, handle, build);
    }

    /// <summary>
    ///     Called in VkGraphicsDevice.BeginFrame immediately after WaitForTimeline(frame.TimelineValue).
    ///     All queries written in this FrameSlot are guaranteed finished on the GPU, so reading them never stalls.
    /// </summary>
    public void OnFrameSlotCompleted(int frameSlotIndex)
    {
        if (_disposed) return;
        var slot = _slots[frameSlotIndex];
        var count = slot.Pending.Count;
        if (count == 0) return;

        var results = stackalloc ulong[QueryPoolCapacity];
        var res = Vk.GetQueryPoolResults(
            _vk.Device,
            slot.QueryPool,
            0,
            (uint)count,
            (nuint)(count * sizeof(ulong)),
            results,
            sizeof(ulong),
            VkQueryResultFlagBits.QueryResult64Bit | VkQueryResultFlagBits.QueryResultWaitBit);
        VkGraphicsDevice.Check(res, "vkGetQueryPoolResults(asCompaction)");

        for (var i = 0; i < count; i++)
        {
            var entry = slot.Pending[i];
            var compactedSize = results[i];
            if (compactedSize == 0 || entry.Blas.IsDisposed || entry.Resource.IsDisposed) continue;
            if (entry.Resource.Handle != entry.ExpectedHandle || entry.Resource.BuildCount != entry.Build) continue;

            _readyToCompact.Enqueue(new ReadyCompaction(entry.Blas, entry.Resource, entry.ExpectedHandle, entry.Build, compactedSize));
        }

        slot.Pending.Clear();
        Vk.ResetQueryPool(_vk.Device, slot.QueryPool, 0, QueryPoolCapacity);
    }

    public void CompactPending(VkCommandList cmdList)
    {
        if (_disposed) return;
        var cmd = cmdList.MainCommandBuffer;
        var rt = _vk.RayTracing!;
        var compactedAny = false;

        while (_readyToCompact.TryDequeue(out var item))
        {
            lock (item.Blas.Backing)
            {
                if (item.Blas.IsDisposed || item.Resource.IsDisposed) continue;
                // Rebuilt since it was measured: its size no longer fits, and the rebuild asks again.
                if (item.Resource.Handle != item.ExpectedHandle || item.Resource.BuildCount != item.Build) continue;

                var oldHandle = item.Resource.Handle;
                var (newHandle, newBuf, newAlloc, newAddr) =
                    VkAccelerationStructureResource.CreateBacking(_vk, isTopLevel: false, item.CompactedSize);

                var copyInfo = new VkCopyAccelerationStructureInfoKHR
                {
                    sType = VkStructureType.StructureTypeCopyAccelerationStructureInfoKhr,
                    src = oldHandle,
                    dst = newHandle,
                    mode = VkCopyAccelerationStructureModeKHR.CopyAccelerationStructureModeCompactKhr
                };
                rt.CmdCopyAccelerationStructure(cmd, &copyInfo);

                item.Resource.ReplaceWithCompacted(newHandle, newBuf, newAlloc, item.CompactedSize, newAddr);
                item.Blas.DeviceAddress = newAddr;
                item.Blas.SizeBytes = item.CompactedSize;
                item.Blas.CompactedSizeBytes = item.CompactedSize;
                item.Blas.IsCompacted = true;
                compactedAny = true;
            }
        }

        if (compactedAny)
        {
            EmitAsBuildToAsBuildBarrier(cmd);
            cmdList.MarkAccelerationStructureWritten();
        }

        // Drain any overflow compaction requests from previous frames into the current slot's query pool.
        var slot = _slots[_vk.CurrentFrameIndex];
        var emittedDeferredBarrier = false;
        while (_deferredRequests.Count > 0 && slot.Pending.Count < QueryPoolCapacity)
        {
            var req = _deferredRequests.Dequeue();
            if (req.Blas.IsDisposed || req.Resource.IsDisposed || req.Resource.Handle != req.ExpectedHandle
                || req.Resource.BuildCount != req.Build)
                continue;
            if (!emittedDeferredBarrier)
            {
                EmitAsBuildToAsBuildBarrier(cmd);
                emittedDeferredBarrier = true;
            }
            WriteCompactionQuery(cmd, slot, req.Blas, req.Resource, req.ExpectedHandle, req.Build);
        }
    }

    private void WriteCompactionQuery(
        VkCommandBuffer cmd,
        SlotState slot,
        GpuAccelerationStructure blas,
        VkAccelerationStructureResource res,
        VkAccelerationStructureKHR handle,
        int build)
    {
        var queryIndex = (uint)slot.Pending.Count;
        var h = handle;
        _vk.RayTracing!.CmdWriteAccelerationStructuresProperties(
            cmd,
            1,
            &h,
            VkQueryType.QueryTypeAccelerationStructureCompactedSizeKhr,
            slot.QueryPool,
            queryIndex);
        slot.Pending.Add(new PendingQuery(blas, res, handle, build));
    }

    private static void EmitAsBuildToAsBuildBarrier(VkCommandBuffer cmd)
    {
        var barrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
            srcAccessMask = VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
            dstAccessMask = VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr
                            | VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _readyToCompact.Clear();
        _deferredRequests.Clear();
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot is null) continue;
            slot.Pending.Clear();
            if (slot.QueryPool != VkQueryPool.Zero)
                Vk.DestroyQueryPool(_vk.Device, slot.QueryPool, null);
            _slots[i] = null!;
        }
    }

    private sealed class SlotState(VkQueryPool queryPool)
    {
        public readonly VkQueryPool QueryPool = queryPool;
        public readonly List<PendingQuery> Pending = [];
    }

    private readonly record struct PendingQuery(
        GpuAccelerationStructure Blas,
        VkAccelerationStructureResource Resource,
        VkAccelerationStructureKHR ExpectedHandle,
        int Build);

    private readonly record struct DeferredRequest(
        GpuAccelerationStructure Blas,
        VkAccelerationStructureResource Resource,
        VkAccelerationStructureKHR ExpectedHandle,
        int Build);

    private readonly record struct ReadyCompaction(
        GpuAccelerationStructure Blas,
        VkAccelerationStructureResource Resource,
        VkAccelerationStructureKHR ExpectedHandle,
        int Build,
        ulong CompactedSize);
}
