using OpenTK.Graphics.Vulkan;
using Serilog;
using Sundex.Engine.Renderer.Graph;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkRenderGraph : IDisposable
{
    private const int MaxTimedPasses = 128;
    private readonly VkGraphicsDevice _vk;
    private readonly ILogger _logger;
    private readonly List<VkCommandList> _workerCommandLists = [];
    private readonly List<(string Name, double GpuMs)> _lastTimings = [];
    private readonly List<int> _parallelBatch = [];
    private readonly string?[,] _timedNames = new string?[VkGraphicsDevice.FramesInFlight, MaxTimedPasses];
    private readonly VkQueryPool[] _queryPools = new VkQueryPool[VkGraphicsDevice.FramesInFlight];
    private readonly int[] _timedCounts = new int[VkGraphicsDevice.FramesInFlight];
    private readonly bool[] _hasQueriesPending = new bool[VkGraphicsDevice.FramesInFlight];
    private bool _disposed;

    public IReadOnlyList<(string Name, double GpuMs)> LastPassTimings => _lastTimings;

    public VkRenderGraph(VkGraphicsDevice vk, ILogger logger)
    {
        _vk = vk;
        _logger = logger;
        var qInfo = new VkQueryPoolCreateInfo
        {
            sType = VkStructureType.StructureTypeQueryPoolCreateInfo,
            queryType = VkQueryType.QueryTypeTimestamp,
            queryCount = MaxTimedPasses * 2
        };
        for (var i = 0; i < VkGraphicsDevice.FramesInFlight; i++)
        {
            fixed (VkQueryPool* pPool = &_queryPools[i])
                VkGraphicsDevice.Check(Vk.CreateQueryPool(vk.Device, &qInfo, null, pPool), "vkCreateQueryPool(graph)");
        }
    }

    public void Execute(RenderGraph graph, VkCommandList mainCommands)
    {
        var slot = _vk.CurrentFrameIndex;
        CollectLastTimings(slot);

        var compiled = graph.CurrentCompiled;
        var live = compiled.LivePassIndices;
        var passes = graph.Passes;
        var res = new PassResources(graph);

        _timedCounts[slot] = 0;
        var qPool = _queryPools[slot];
        var queryCount = Math.Min(live.Count, MaxTimedPasses) * 2;
        if (queryCount > 0)
            Vk.ResetQueryPool(_vk.Device, qPool, 0, (uint)queryCount);

        var i = 0;
        while (i < live.Count)
        {
            var passIdx = live[i];
            var pass = passes[passIdx];

            if (pass.Queue == PassQueue.AsyncCompute && _vk.HasAsyncComputeQueue)
            {
                // Execute async compute pass on the compute queue after flushing prior graphics/upload work
                ExecuteAsyncComputePass(pass, res);
                EmitMainBarrier(mainCommands.MainCommandBuffer);
                i++;
                continue;
            }

            if (pass.IsParallel)
            {
                _parallelBatch.Clear();
                while (i < live.Count && passes[live[i]].IsParallel && passes[live[i]].Queue == PassQueue.Graphics)
                {
                    _parallelBatch.Add(live[i]);
                    i++;
                }
                ExecuteParallelGraphicsBatch(_parallelBatch, passes, res, mainCommands);
                continue;
            }

            // Standard sequential pass on main command buffer
            if (_vk.SupportsAccelerationStructure)
                EmitPassRayTracingBarriers(graph, compiled, passIdx, pass, mainCommands);

            var qSlot = _timedCounts[slot] < MaxTimedPasses ? _timedCounts[slot]++ : -1;
            if (qSlot >= 0)
            {
                _timedNames[slot, qSlot] = pass.Name;
                Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                    VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, (uint)(qSlot * 2));
            }

            mainCommands.PushLabel(pass.Name);
            pass.Invoke?.Invoke(mainCommands, res);
            mainCommands.PopLabel();

            if (qSlot >= 0)
                Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                    VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, (uint)(qSlot * 2 + 1));

            i++;
        }

        _hasQueriesPending[slot] = _timedCounts[slot] > 0;
    }

    private void ExecuteAsyncComputePass(RenderGraph.PassRecord pass, PassResources res)
    {
        var graphicsTimeline = _vk.FlushGraphicsMidFrame();

        var frame = _vk.CurrentFrame;
        var cmd = frame.ComputeCommandBuffer;
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
        };
        VkGraphicsDevice.Check(Vk.BeginCommandBuffer(cmd, &begin), "vkBeginCommandBuffer(asyncCompute)");

        var rec = RentWorkerCommandList(0, cmd);
        rec.ResetForSubCommandBuffer(cmd);
        pass.Invoke?.Invoke(rec, res);

        VkGraphicsDevice.Check(Vk.EndCommandBuffer(cmd), "vkEndCommandBuffer(asyncCompute)");

        var waitInfo = new VkSemaphoreSubmitInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
            semaphore = _vk.TimelineSemaphore,
            value = graphicsTimeline,
            stageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit
        };
        var cmdInfo = new VkCommandBufferSubmitInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferSubmitInfo,
            commandBuffer = cmd
        };
        var sigVal = _vk.NextComputeTimelineValue();
        var sigInfo = new VkSemaphoreSubmitInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
            semaphore = _vk.ComputeTimelineSemaphore,
            value = sigVal,
            stageMask = VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
        };
        var submit = new VkSubmitInfo2
        {
            sType = VkStructureType.StructureTypeSubmitInfo2,
            waitSemaphoreInfoCount = 1,
            pWaitSemaphoreInfos = &waitInfo,
            commandBufferInfoCount = 1,
            pCommandBufferInfos = &cmdInfo,
            signalSemaphoreInfoCount = 1,
            pSignalSemaphoreInfos = &sigInfo
        };
        VkGraphicsDevice.Check(Vk.QueueSubmit2(_vk.ComputeQueue, 1, &submit, VkFence.Zero), "vkQueueSubmit2(asyncCompute)");

        // Synchronize compute completion before subsequent graphics passes
        var tl = _vk.ComputeTimelineSemaphore;
        var wInfo = new VkSemaphoreWaitInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreWaitInfo,
            semaphoreCount = 1,
            pSemaphores = &tl,
            pValues = &sigVal
        };
        VkGraphicsDevice.Check(Vk.WaitSemaphores(_vk.Device, &wInfo, ulong.MaxValue), "vkWaitSemaphores(compute)");
    }

    private void ExecuteParallelGraphicsBatch(
        List<int> batch,
        IReadOnlyList<RenderGraph.PassRecord> passes,
        PassResources res,
        VkCommandList mainCommands)
    {
        // Close the current main command buffer segment so prior passes (uploads, culling, prepasses) execute
        // strictly before the parallel batch in the frame's single ordered graphics submission.
        mainCommands.SplitMainSegmentForParallel();

        var frame = _vk.CurrentFrame;
        var count = batch.Count;
        var cmds = stackalloc VkCommandBuffer[count];
        frame.RentWorkerCommandBuffers(new Span<VkCommandBuffer>(cmds, count));
        for (var idx = 0; idx < count; idx++)
            _ = RentWorkerCommandList(idx, cmds[idx]);

        Parallel.For(0, count, idx =>
        {
            var cmd = cmds[idx];
            var begin = new VkCommandBufferBeginInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
                flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
            };
            VkGraphicsDevice.Check(Vk.BeginCommandBuffer(cmd, &begin), "vkBeginCommandBuffer(worker)");
            var rec = _workerCommandLists[idx];
            rec.ResetForSubCommandBuffer(cmd);
            passes[batch[idx]].Invoke?.Invoke(rec, res);
            VkGraphicsDevice.Check(Vk.EndCommandBuffer(cmd), "vkEndCommandBuffer(worker)");
        });

        for (var idx = 0; idx < count; idx++)
            frame.QueueGraphicsCommand(cmds[idx]);

        // Start a fresh main command buffer segment with a full barrier so subsequent passes see the parallel batch's writes.
        mainCommands.BeginNextMainSegment(resetUpload: false);
    }

    private VkCommandList RentWorkerCommandList(int index, VkCommandBuffer cmd)
    {
        while (_workerCommandLists.Count <= index)
            _workerCommandLists.Add(new VkCommandList(_vk, _logger, cmd));
        return _workerCommandLists[index];
    }

    private static void EmitPassRayTracingBarriers(
        RenderGraph graph,
        CompiledGraph compiled,
        int passIdx,
        RenderGraph.PassRecord pass,
        VkCommandList mainCommands)
    {
        var barriers = compiled.BarriersList;
        var needAsBarrier = false;
        var needAsInputBarrier = false;
        var accesses = graph.Accesses;

        for (var b = 0; b < barriers.Count; b++)
        {
            var barrier = barriers[b];
            if (barrier.PassIndex != passIdx) continue;
            if (barrier.Kind == GraphResourceKind.AccelerationStructure)
            {
                needAsBarrier = true;
            }
            else if (barrier.Kind == GraphResourceKind.Buffer && !needAsInputBarrier)
            {
                for (var a = 0; a < pass.AccessCount; a++)
                {
                    var acc = accesses[pass.AccessStart + a];
                    if (acc.ResourceIndex == barrier.ResourceIndex &&
                        acc.BufferAccess == BufferAccess.AccelerationStructureInput)
                    {
                        needAsInputBarrier = true;
                        break;
                    }
                }
            }
        }

        if (needAsInputBarrier)
        {
            var memBarrier = new VkMemoryBarrier2
            {
                sType = VkStructureType.StructureTypeMemoryBarrier2,
                srcStageMask = VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
                               | VkPipelineStageFlagBits2.PipelineStage2TransferBit,
                srcAccessMask = VkAccessFlagBits2.Access2ShaderWriteBit
                                | VkAccessFlagBits2.Access2TransferWriteBit,
                dstStageMask = VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                dstAccessMask = VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr
                                | VkAccessFlagBits2.Access2ShaderReadBit
            };
            var dep = new VkDependencyInfo
            {
                sType = VkStructureType.StructureTypeDependencyInfo,
                memoryBarrierCount = 1,
                pMemoryBarriers = &memBarrier
            };
            Vk.CmdPipelineBarrier2(mainCommands.MainCommandBuffer, &dep);
        }

        if (needAsBarrier)
            mainCommands.EmitAccelerationStructureBarrier();
    }

    private static void EmitMainBarrier(VkCommandBuffer cmd)
    {
        var barrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit,
            srcAccessMask = VkAccessFlagBits2.Access2MemoryWriteBit,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit,
            dstAccessMask = VkAccessFlagBits2.Access2MemoryReadBit | VkAccessFlagBits2.Access2MemoryWriteBit
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(cmd, &dep);
    }

    private void CollectLastTimings(int slot)
    {
        if (!_hasQueriesPending[slot]) return;
        _lastTimings.Clear();
        var results = stackalloc ulong[2];
        var qPool = _queryPools[slot];
        var count = _timedCounts[slot];
        for (var i = 0; i < count; i++)
        {
            var res = Vk.GetQueryPoolResults(
                _vk.Device, qPool, (uint)(i * 2), 2,
                2 * sizeof(ulong), results, sizeof(ulong),
                VkQueryResultFlagBits.QueryResult64Bit);
            if (res == VkResult.Success && results[1] >= results[0])
                _lastTimings.Add((_timedNames[slot, i] ?? $"Pass{i}", (results[1] - results[0]) * (double)_vk.TimestampPeriod / 1_000_000.0));
        }
        _hasQueriesPending[slot] = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var queryPool in _queryPools)
        {
            if (queryPool != VkQueryPool.Zero)
                Vk.DestroyQueryPool(_vk.Device, queryPool, null);
        }
    }
}
