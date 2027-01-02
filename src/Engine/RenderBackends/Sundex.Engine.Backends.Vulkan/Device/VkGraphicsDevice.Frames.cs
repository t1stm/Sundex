using System.Diagnostics;
using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    // When this frame's recording started, and how long it has waited for the GPU or the display since.
    private long _frameStart;
    private long _frameWaitTicks;

    public ICommandList BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_inFrame) throw new InvalidOperationException("A frame is already open.");

        if (_window.Host is { } host && host.VSync != _vsync)
        {
            _vsync = host.VSync;
            _swapchainDirty = true;
        }

        ApplyMipLodBias();
        var frame = CurrentFrame;
        WaitForTimeline(frame.TimelineValue);
        _frameStart = Stopwatch.GetTimestamp();
        _frameWaitTicks = 0;
        frame.Reset();
        BlasCompactor?.OnFrameSlotCompleted(CurrentFrameIndex);
        AsScratchPool?.BeginFrame(CurrentFrameIndex);

        while (_crossThreadRetire.TryDequeue(out var action))
            frame.AddRetired(action);

        HasAcquiredSwapchainImage = false;
        SwapchainWaitConsumedThisFrame = false;
        HasRecordedUploadsThisFrame = false;
        SwapchainImageLayout = VkImageLayout.ImageLayoutUndefined;
        SwapchainLastStage = VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit;
        SwapchainLastAccess = 0;

        _inFrame = true;
        FrameCounter++;
        _commands.BeginFrame();
        while (_pendingBindlessUploads.TryDequeue(out var pending))
            lock (pending.Backing)
                if (!pending.Backing.IsDisposed)
                    pending.Backing.Get<VkTextureResource>(this)?.Prepare(pending, _commands);
        FlushCompletedStreams();
        return _commands;
    }

    public void EndFrame()
    {
        if (!_inFrame) throw new InvalidOperationException("No frame is open.");
        _commands.EndFrame();

        if (HasAcquiredSwapchainImage && Swapchain.IsValid)
        {
            if (UsesFallbackWindowTarget && _fallbackImage != VkImage.Zero)
                CopyFallbackToSwapchain(_commands.MainCommandBuffer);
            TransitionSwapchainToPresent(_commands.MainCommandBuffer);
        }

        SubmitCurrentCommandBuffers();
        LastFrameCpuMs = Stopwatch.GetElapsedTime(_frameStart + _frameWaitTicks).TotalMilliseconds;

        if (HasAcquiredSwapchainImage && Swapchain.IsValid)
        {
            var presentRes = Swapchain.Present(_graphicsQueue, AcquiredImageIndex);
            if (presentRes == VkResult.ErrorOutOfDateKhr || (presentRes == VkResult.SuboptimalKhr && !Swapchain.IsRotated))
                _swapchainDirty = true;
            else if (presentRes is not (VkResult.Success or VkResult.SuboptimalKhr))
                Check(presentRes, "vkQueuePresentKHR");
        }

        _inFrame = false;
        CurrentFrameIndex = (CurrentFrameIndex + 1) % FramesInFlight;
    }

    internal void TrackPendingReadback(VkReadbackResource rb) => _pendingReadbacks.Add(rb);

    /// <summary>Submits what was recorded so far, waits for the GPU and logs how long it took.</summary>
    internal void FinishStep(string name)
    {
        var start = Stopwatch.GetTimestamp();
        WaitForTimeline(FlushGraphicsMidFrame());
        _logger.Information("[GPU] {Name} took {Milliseconds:F1} ms", name, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <param name="overlapsCompute">Whether what was recorded can run while the compute queue still works.</param>
    internal ulong FlushGraphicsMidFrame(bool overlapsCompute = false)
    {
        _commands.FlushPendingForSplit();
        _commands.InFrameEndSubmit = false;
        var timeline = SubmitCurrentCommandBuffers(overlapsCompute);
        _commands.InFrameEndSubmit = true;
        _commands.BeginNextMainSegment(resetUpload: true);
        return timeline;
    }

    private ulong SubmitCurrentCommandBuffers(bool overlapsCompute = false)
    {
        _commands.FinishCommandBuffers();

        var frame = CurrentFrame;
        var nextTimeline = ++_timelineCounter;
        frame.TimelineValue = nextTimeline;
        foreach (var rb in _pendingReadbacks)
        {
            rb.ReadyTimeline = nextTimeline;
            rb.ReadyFrame = FrameCounter;
            rb.HasPendingCopy = true;
        }
        _pendingReadbacks.Clear();

        var pending = frame.PendingGraphicsCommands;
        var maxCmds = pending.Count + 2;
        var cmdInfos = stackalloc VkCommandBufferSubmitInfo[maxCmds];
        uint cmdCount = 0;
        if (HasRecordedUploadsThisFrame)
        {
            cmdInfos[cmdCount++] = new VkCommandBufferSubmitInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferSubmitInfo,
                commandBuffer = frame.CurrentUploadCommandBuffer
            };
        }
        for (var i = 0; i < pending.Count; i++)
        {
            cmdInfos[cmdCount++] = new VkCommandBufferSubmitInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferSubmitInfo,
                commandBuffer = pending[i]
            };
        }
        cmdInfos[cmdCount++] = new VkCommandBufferSubmitInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferSubmitInfo,
            commandBuffer = frame.CurrentMainCommandBuffer
        };
        frame.ClearPendingGraphicsCommands();

        var waitAcquire = HasAcquiredSwapchainImage && !SwapchainWaitConsumedThisFrame;
        if (waitAcquire) SwapchainWaitConsumedThisFrame = true;

        var waitSems = stackalloc VkSemaphoreSubmitInfo[2];
        uint waitCount = 0;
        if (waitAcquire)
        {
            waitSems[waitCount++] = new VkSemaphoreSubmitInfo
            {
                sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
                semaphore = frame.AcquireSemaphore,
                stageMask = VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit
                          | VkPipelineStageFlagBits2.PipelineStage2CopyBit
                          | VkPipelineStageFlagBits2.PipelineStage2BlitBit
            };
        }
        // Uploads can go to anything, also to what the compute queue reads right now.
        if (_computeTimelineValue > _computeTimelineWaited && (!overlapsCompute || HasRecordedUploadsThisFrame))
        {
            _computeTimelineWaited = _computeTimelineValue;
            waitSems[waitCount++] = new VkSemaphoreSubmitInfo
            {
                sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
                semaphore = _computeTimeline,
                value = _computeTimelineValue,
                stageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit
            };
        }

        var sigSems = stackalloc VkSemaphoreSubmitInfo[2];
        uint sigCount = 0;
        if (!_usesSubmitFences)
        {
            sigSems[sigCount++] = new VkSemaphoreSubmitInfo
            {
                sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
                semaphore = _timeline,
                value = nextTimeline,
                stageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit
            };
        }
        if (HasAcquiredSwapchainImage && Swapchain.IsValid && _commands.InFrameEndSubmit)
        {
            sigSems[sigCount++] = new VkSemaphoreSubmitInfo
            {
                sType = VkStructureType.StructureTypeSemaphoreSubmitInfo,
                semaphore = Swapchain.RenderFinishedSemaphore(AcquiredImageIndex),
                stageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit
            };
        }

        var submitInfo = new VkSubmitInfo2
        {
            sType = VkStructureType.StructureTypeSubmitInfo2,
            waitSemaphoreInfoCount = waitCount,
            pWaitSemaphoreInfos = waitSems,
            commandBufferInfoCount = cmdCount,
            pCommandBufferInfos = cmdInfos,
            signalSemaphoreInfoCount = sigCount,
            pSignalSemaphoreInfos = sigSems
        };
        Check(Vk.QueueSubmit2(_graphicsQueue, 1, &submitInfo, _usesSubmitFences ? RentSubmitFence(nextTimeline) : VkFence.Zero), "vkQueueSubmit2");
        return nextTimeline;
    }
}
