using OpenTK.Graphics.Vulkan;
using Serilog;
using Sundex.Engine.Renderer.Graph;
using Sundex.Reactive;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkRenderGraph : IDisposable
{
    private const int MaxTimedPasses = 128;
    private const uint FrameStartQuery = MaxTimedPasses * 2;
    private const uint FrameEndQuery = MaxTimedPasses * 2 + 1;
    private const uint MainQueryPoolCount = (MaxTimedPasses + 1) * 2;
    private const uint ComputeQueryPoolCount = MaxTimedPasses * 2;

    private readonly VkGraphicsDevice _vk;
    private readonly ILogger _logger;
    private readonly List<VkCommandList> _workerCommandLists = [];
    private readonly List<GpuPassTiming> _lastTimings = [];
    private readonly List<(int Order, GpuPassTiming Timing)> _collectedScratch = [];
    private readonly List<int> _parallelBatch = [];
    private readonly List<ScheduleStep> _schedule = [];

    private readonly string?[,] _timedNames = new string?[VkGraphicsDevice.FramesInFlight, MaxTimedPasses];
    private readonly GpuPassQueue[,] _timedQueues = new GpuPassQueue[VkGraphicsDevice.FramesInFlight, MaxTimedPasses];
    private readonly int[,] _timedOrders = new int[VkGraphicsDevice.FramesInFlight, MaxTimedPasses];
    private readonly VkQueryPool[] _queryPools = new VkQueryPool[VkGraphicsDevice.FramesInFlight];
    private readonly int[] _timedCounts = new int[VkGraphicsDevice.FramesInFlight];
    private readonly bool[] _hasQueriesPending = new bool[VkGraphicsDevice.FramesInFlight];

    private readonly string?[,] _computeTimedNames = new string?[VkGraphicsDevice.FramesInFlight, MaxTimedPasses];
    private readonly int[,] _computeTimedOrders = new int[VkGraphicsDevice.FramesInFlight, MaxTimedPasses];
    private readonly VkQueryPool[] _computeQueryPools = new VkQueryPool[VkGraphicsDevice.FramesInFlight];
    private readonly int[] _computeTimedCounts = new int[VkGraphicsDevice.FramesInFlight];
    private readonly bool[] _computePoolResetThisFrame = new bool[VkGraphicsDevice.FramesInFlight];

    private long _lastComputeFrame = -1; // the last frame that submitted work to the compute queue
    private bool _saidNoComputeQueue;
    private bool _disposed;

    public IReadOnlyList<GpuPassTiming> LastPassTimings => _lastTimings;
    public double LastFrameGpuMs { get; private set; }

    public VkRenderGraph(VkGraphicsDevice vk, ILogger logger)
    {
        _vk = vk;
        _logger = logger;
        var qInfo = new VkQueryPoolCreateInfo
        {
            sType = VkStructureType.StructureTypeQueryPoolCreateInfo,
            queryType = VkQueryType.QueryTypeTimestamp,
            queryCount = MainQueryPoolCount
        };
        for (var i = 0; i < VkGraphicsDevice.FramesInFlight; i++)
        {
            fixed (VkQueryPool* pPool = &_queryPools[i])
                VkGraphicsDevice.Check(Vk.CreateQueryPool(vk.Device, &qInfo, null, pPool), "vkCreateQueryPool(graph)");
        }

        if (vk.HasAsyncComputeQueue && vk.ComputeSupportsTimestamps)
        {
            var cqInfo = new VkQueryPoolCreateInfo
            {
                sType = VkStructureType.StructureTypeQueryPoolCreateInfo,
                queryType = VkQueryType.QueryTypeTimestamp,
                queryCount = ComputeQueryPoolCount
            };
            for (var i = 0; i < VkGraphicsDevice.FramesInFlight; i++)
            {
                fixed (VkQueryPool* pPool = &_computeQueryPools[i])
                    VkGraphicsDevice.Check(Vk.CreateQueryPool(vk.Device, &cqInfo, null, pPool), "vkCreateQueryPool(compute)");
            }
        }
    }

    public void Execute(RenderGraph graph, VkCommandList mainCommands)
    {
        var slot = _vk.CurrentFrameIndex;
        // A second graph of the same frame can't start the queries over once the first one's were submitted.
        var timed = _lastComputeFrame != _vk.FrameCounter;
        if (timed) CollectLastTimings(slot);

        var compiled = graph.CurrentCompiled;
        var live = compiled.LivePassIndices;
        var passes = graph.Passes;
        var res = new PassResources(graph);

        if (timed)
        {
            _timedCounts[slot] = 0;
            _computeTimedCounts[slot] = 0;
            _computePoolResetThisFrame[slot] = false;
        }
        var orderCounter = 0;

        var qPool = _queryPools[slot];
        if (timed && live.Count > 0)
        {
            Vk.ResetQueryPool(_vk.Device, qPool, 0, MainQueryPoolCount);
            Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                VkPipelineStageFlagBits2.PipelineStage2TopOfPipeBit, qPool, FrameStartQuery);
        }

        var steps = _vk.FrameCounter < SundexEnvironment.GpuSteps;
        _vk.PassMarks?.BeginFrame(slot, _vk.FrameCounter);
        if (steps) _vk.FinishStep("Before the graph");
        GraphSchedule.Build(graph, _vk.HasAsyncComputeQueue, serialize: steps, _schedule);
        var computeRuns = false; // whether what is recorded now runs beside a compute batch
        foreach (var step in _schedule)
        {
            if (step.Kind == ScheduleStepKind.Join)
            {
                // Submissions wait for the compute queue unless they are told to overlap it, so the wait lands on the next one.
                if (step.Count > 0) _vk.FlushGraphicsMidFrame(overlapsCompute: true);
                computeRuns = false;
                continue;
            }

            var i = step.First;
            var passIdx = live[i];
            var pass = passes[passIdx];
            if (steps && i > 0) _vk.FinishStep(passes[live[i - 1]].Name);
            if (steps) _logger.Information("[GPU] {Pass}", pass.Name);

            if (step.Kind == ScheduleStepKind.Compute)
            {
                ExecuteComputeBatch(graph, step, res, mainCommands, slot, timed, ref orderCounter, computeRuns);
                computeRuns = true;
                continue;
            }

            if (step.Kind == ScheduleStepKind.Parallel)
            {
                _parallelBatch.Clear();
                for (; i < step.First + step.Count; i++) _parallelBatch.Add(live[i]);
                ExecuteParallelGraphicsBatch(_parallelBatch, passes, res, mainCommands, slot, qPool, timed, orderCounter++);
                continue;
            }

            // Standard sequential pass on main command buffer
            if (_vk.SupportsAccelerationStructure)
                EmitPassRayTracingBarriers(graph, compiled, passIdx, pass, mainCommands);

            var qSlot = timed && _timedCounts[slot] < MaxTimedPasses ? _timedCounts[slot]++ : -1;
            if (qSlot >= 0)
            {
                _timedNames[slot, qSlot] = pass.Name;
                _timedQueues[slot, qSlot] = GpuPassQueue.Graphics;
                _timedOrders[slot, qSlot] = orderCounter++;
                Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                    VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, (uint)(qSlot * 2));
            }

            // Compute passes rely on what is between the passes of a batch, also where no compute queue runs them.
            var forCompute = pass.Queue == PassQueue.AsyncCompute;
            if (forCompute)
            {
                if (!_saidNoComputeQueue)
                    _logger.Information("Async compute runs on the graphics queue: there is no compute queue without SUNDEX_ASYNC_COMPUTE=1");
                _saidNoComputeQueue = true;
                mainCommands.FlushPendingForSplit();
            }

            mainCommands.PushLabel(pass.Name);
            mainCommands.ForgetComputePipeline();
            _vk.PassMarks?.BeginPass(mainCommands.MainCommandBuffer, pass.Name);
            pass.Invoke?.Invoke(mainCommands, res);
            _vk.PassMarks?.EndPass(mainCommands.MainCommandBuffer);
            mainCommands.PopLabel();
            if (forCompute) mainCommands.FlushPendingForSplit();

            if (qSlot >= 0)
                Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                    VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, (uint)(qSlot * 2 + 1));
        }

        if (steps && live.Count > 0) _vk.FinishStep(passes[live[^1]].Name);
        if (!timed) return;
        if (live.Count > 0)
        {
            Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, FrameEndQuery);
            _hasQueriesPending[slot] = true;
        }
        else
        {
            _hasQueriesPending[slot] = false;
        }
    }

    /// <summary>
    ///     Runs passes on the compute queue. The graphics work before them is submitted for them to wait on, on the GPU. What is
    ///     recorded after them waits for them once <see cref="GraphSchedule" /> says so.
    /// </summary>
    private void ExecuteComputeBatch(RenderGraph graph, ScheduleStep step, PassResources res, VkCommandList mainCommands, int slot,
        bool timed, ref int order, bool overlapsEarlierBatch)
    {
        var live = graph.CurrentCompiled.LivePassIndices;
        var passes = graph.Passes;
        // Graphics passes may read the same textures beside the batch, so they change their layout here and not within it.
        for (var i = step.First; i < step.First + step.Count; i++)
        {
            var pass = passes[live[i]];
            for (var a = pass.AccessStart; a < pass.AccessStart + pass.AccessCount; a++)
                if (graph.Accesses[a] is { Kind: GraphResourceKind.Texture, Access: GraphAccessKind.Read } read)
                    mainCommands.MakeReadable(graph.ResolveTexture(read.ResourceIndex));
        }
        mainCommands.FlushPendingForSplit();

        var cmd = _vk.CurrentFrame.RentComputeCommandBuffer();
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
        };
        VkGraphicsDevice.Check(Vk.BeginCommandBuffer(cmd, &begin), "vkBeginCommandBuffer(asyncCompute)");
        _vk.ComputeCommandBuffer = cmd;

        var cPool = timed ? _computeQueryPools[slot] : VkQueryPool.Zero;
        if (cPool != VkQueryPool.Zero && !_computePoolResetThisFrame[slot])
        {
            Vk.CmdResetQueryPool(cmd, cPool, 0, ComputeQueryPoolCount);
            _computePoolResetThisFrame[slot] = true;
        }

        // The graphics queue isn't recording anything meanwhile, so its uploads can still go before what is submitted below.
        var rec = RentWorkerCommandList(0, cmd);
        rec.ResetForSubCommandBuffer(cmd, uploadsTo: mainCommands);
        for (var i = step.First; i < step.First + step.Count; i++)
        {
            var pass = passes[live[i]];
            // After the last batch, or the last pass. Everything waits, for what the passes read by address or bindless index.
            EmitMainBarrier(cmd);
            var cSlot = -1;
            if (cPool != VkQueryPool.Zero && _computeTimedCounts[slot] < MaxTimedPasses)
            {
                cSlot = _computeTimedCounts[slot]++;
                _computeTimedNames[slot, cSlot] = pass.Name;
                _computeTimedOrders[slot, cSlot] = order;
                Vk.CmdWriteTimestamp2(cmd,
                    VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit, cPool, (uint)(cSlot * 2));
            }
            order++;

            rec.PushLabel(pass.Name);
            rec.ForgetComputePipeline();
            _vk.PassMarks?.BeginPass(cmd, pass.Name, compute: true);
            pass.Invoke?.Invoke(rec, res);
            _vk.PassMarks?.EndPass(cmd, compute: true);
            rec.PopLabel();
            rec.FlushPendingForSplit();

            if (cSlot >= 0)
            {
                Vk.CmdWriteTimestamp2(cmd,
                    VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, cPool, (uint)(cSlot * 2 + 1));
            }
        }

        _vk.ComputeCommandBuffer = VkCommandBuffer.Zero;
        VkGraphicsDevice.Check(Vk.EndCommandBuffer(cmd), "vkEndCommandBuffer(asyncCompute)");
        var graphicsTimeline = _vk.FlushGraphicsMidFrame(overlapsEarlierBatch);
        _lastComputeFrame = _vk.FrameCounter;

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
            // The batch ends with barriers and can end with a copy or a clear.
            stageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit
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
    }

    private void ExecuteParallelGraphicsBatch(
        List<int> batch,
        IReadOnlyList<RenderGraph.PassRecord> passes,
        PassResources res,
        VkCommandList mainCommands,
        int slot,
        VkQueryPool qPool,
        bool timed,
        int order)
    {
        var batchName = FormatParallelBatchName(batch, passes);
        var qSlot = timed && _timedCounts[slot] < MaxTimedPasses ? _timedCounts[slot]++ : -1;
        if (qSlot >= 0)
        {
            _timedNames[slot, qSlot] = batchName;
            _timedQueues[slot, qSlot] = GpuPassQueue.ParallelBatch;
            _timedOrders[slot, qSlot] = order;
            Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, (uint)(qSlot * 2));
        }

        _vk.PassMarks?.BeginPass(mainCommands.MainCommandBuffer, batchName);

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
        _vk.PassMarks?.EndPass(mainCommands.MainCommandBuffer);

        if (qSlot >= 0)
        {
            Vk.CmdWriteTimestamp2(mainCommands.MainCommandBuffer,
                VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, qPool, (uint)(qSlot * 2 + 1));
        }
    }

    private static string FormatParallelBatchName(List<int> batch, IReadOnlyList<RenderGraph.PassRecord> passes)
    {
        if (batch.Count == 1)
            return $"{passes[batch[0]].Name} (parallel)";

        var first = passes[batch[0]].Name;
        var prefixLen = first.Length;
        while (prefixLen > 0 && char.IsDigit(first[prefixLen - 1]))
            prefixLen--;

        if (prefixLen > 0)
        {
            var prefix = first[..prefixLen];
            var allMatch = true;
            for (var i = 1; i < batch.Count; i++)
            {
                var name = passes[batch[i]].Name;
                if (!name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
            {
                var plural = prefix.EndsWith('s') ? prefix : prefix + "s";
                return $"{plural} (parallel ×{batch.Count})";
            }
        }

        var names = new string[batch.Count];
        for (var i = 0; i < batch.Count; i++) names[i] = passes[batch[i]].Name;
        return $"{string.Join("+", names)} (parallel ×{batch.Count})";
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
        _collectedScratch.Clear();

        var nsToMs = (double)_vk.TimestampPeriod / 1_000_000.0;
        var results = stackalloc ulong[2];
        var qPool = _queryPools[slot];

        var hasSpan = false;
        ulong minTs = ulong.MaxValue;
        ulong maxTs = 0;

        var frameRes = Vk.GetQueryPoolResults(
            _vk.Device, qPool, FrameStartQuery, 2,
            2 * sizeof(ulong), results, sizeof(ulong),
            VkQueryResultFlagBits.QueryResult64Bit);
        if (frameRes == VkResult.Success && results[1] >= results[0])
        {
            hasSpan = true;
            minTs = results[0];
            maxTs = results[1];
        }

        var count = _timedCounts[slot];
        for (var i = 0; i < count; i++)
        {
            var res = Vk.GetQueryPoolResults(
                _vk.Device, qPool, (uint)(i * 2), 2,
                2 * sizeof(ulong), results, sizeof(ulong),
                VkQueryResultFlagBits.QueryResult64Bit);
            if (res == VkResult.Success && results[1] >= results[0])
            {
                var ms = (results[1] - results[0]) * nsToMs;
                _collectedScratch.Add((
                    _timedOrders[slot, i],
                    new GpuPassTiming(_timedNames[slot, i] ?? $"Pass{i}", ms, _timedQueues[slot, i])));
                if (!hasSpan || results[0] < minTs) minTs = results[0];
                if (!hasSpan || results[1] > maxTs) maxTs = results[1];
                hasSpan = true;
            }
        }

        var cPool = _computeQueryPools[slot];
        var cCount = _computeTimedCounts[slot];
        if (cPool != VkQueryPool.Zero && cCount > 0)
        {
            // Fold compute timestamps into whole-frame min/max only if they share the same clock epoch (< 10s delta).
            var epochToleranceTicks = _vk.TimestampPeriod > 0f ? (ulong)(10_000_000_000.0 / _vk.TimestampPeriod) : ulong.MaxValue;
            for (var i = 0; i < cCount; i++)
            {
                var res = Vk.GetQueryPoolResults(
                    _vk.Device, cPool, (uint)(i * 2), 2,
                    2 * sizeof(ulong), results, sizeof(ulong),
                    VkQueryResultFlagBits.QueryResult64Bit);
                if (res == VkResult.Success && results[1] >= results[0])
                {
                    var ms = (results[1] - results[0]) * nsToMs;
                    _collectedScratch.Add((
                        _computeTimedOrders[slot, i],
                        new GpuPassTiming(_computeTimedNames[slot, i] ?? $"Compute{i}", ms, GpuPassQueue.AsyncCompute)));
                    if (!hasSpan)
                    {
                        minTs = results[0];
                        maxTs = results[1];
                        hasSpan = true;
                    }
                    else
                    {
                        var diff = results[0] >= minTs ? results[0] - minTs : minTs - results[0];
                        if (diff < epochToleranceTicks)
                        {
                            if (results[0] < minTs) minTs = results[0];
                            if (results[1] > maxTs) maxTs = results[1];
                        }
                    }
                }
            }
        }

        _collectedScratch.Sort((a, b) => a.Order.CompareTo(b.Order));
        for (var i = 0; i < _collectedScratch.Count; i++)
            _lastTimings.Add(_collectedScratch[i].Timing);

        LastFrameGpuMs = hasSpan && maxTs >= minTs ? (maxTs - minTs) * nsToMs : 0.0;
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
        foreach (var queryPool in _computeQueryPools)
        {
            if (queryPool != VkQueryPool.Zero)
                Vk.DestroyQueryPool(_vk.Device, queryPool, null);
        }
    }
}
