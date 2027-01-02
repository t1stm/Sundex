using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using OpenTK.Windowing.Common;
using Serilog;
using Sundex.Engine.Backends.Vulkan.RayTracing;
using Sundex.Engine.Renderer.Debug;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

public sealed unsafe partial class VkGraphicsDevice : IGraphicsDevice
{
    internal const int FramesInFlight = 2;

    private readonly VulkanWindow _window;
    private readonly ILogger _logger;
    private readonly DeviceRequirements _requirements;
    private readonly FrameSlot[] _frames = new FrameSlot[FramesInFlight];
    private readonly ConcurrentQueue<Action> _crossThreadRetire = new();
    private readonly List<VkShaderResource> _shaderResources = [];
    private readonly HashSet<VkAccelerationStructureResource> _asResources = [];
    private readonly HashSet<VkOpacityMicromapResource> _ommResources = [];
    private readonly List<VkReadbackResource> _pendingReadbacks = [];
    private readonly Lock _shaderLock = new();
    private readonly Lock _rtResourceLock = new();
    private readonly RenderMarker.MarkerSink _markerSink;
    private GCHandle _selfHandle;
    private readonly VkSampler[] _samplers = new VkSampler[7];
    private float _appliedMipLodBias;

    /// <inheritdoc />
    public float MipLodBias { get; set; }
    private readonly ConcurrentQueue<GPUTexture> _pendingBindlessUploads = new();

    private VkInstance _instance;
    private VkDebugUtilsMessengerEXT _debugMessenger;
    private VkSurfaceKHR _surface;
    private VkDevice _device;
    private VkQueue _graphicsQueue;
    private VkQueue _computeQueue;
    private VkQueue _transferQueue;
    private VkSemaphore _timeline;
    private VkSemaphore _computeTimeline;
    private VkSemaphore _transferTimeline;
    private VkCommandList _commands = null!;
    private VkPipelineCacheStore _pipelineCache = null!;
    private ulong _timelineCounter;
    private ulong _computeTimelineValue;
    private ulong _computeTimelineWaited; // the last value a graphics submission waits for
    private bool _inFrame;
    private bool _swapchainDirty = true;
    private VSyncMode _vsync;
    private volatile bool _disposed;

    internal VkGraphicsDevice(VulkanWindow window, ILogger logger, DeviceRequirements requirements)
    {
        _window = window;
        _logger = logger.ForContext("SourceContext", "Vulkan");
        _requirements = requirements;
        Width = Math.Max(0, window.FramebufferSize.X);
        Height = Math.Max(0, window.FramebufferSize.Y);
        _vsync = window.Host?.VSync ?? VSyncMode.On;
        _markerSink = InsertMarker;
        _selfHandle = GCHandle.Alloc(this);
    }

    // Populated in V3
    internal VkMemoryAllocator? Allocator { get; private set; }

    internal bool MeshShadersEnabled { get; private set; }
    internal bool PrimitiveIdEnabled { get; private set; }
    internal bool SampleShadingEnabled { get; private set; }

    public DeviceCapabilities Capabilities { get; private set; } = new();
    public ReadOnlySpan<MemoryHeapStats> MemoryStats => Allocator?.QueryMemoryStats();
    public IReadOnlyList<GpuPassTiming> LastPassTimings => RenderGraph.LastPassTimings;
    public double LastFrameGpuMs => RenderGraph.LastFrameGpuMs;
    public double LastFrameCpuMs { get; private set; }

    internal VkDevice Device => _device;
    internal VkPhysicalDevice PhysicalDevice { get; private set; }

    internal VkQueue GraphicsQueue => _graphicsQueue;
    internal VkQueue ComputeQueue => _computeQueue;
    internal VkSemaphore TimelineSemaphore => _timeline;

    internal VkSemaphore ComputeTimelineSemaphore => _computeTimeline;
    internal ulong NextComputeTimelineValue() => ++_computeTimelineValue;
    internal long FrameCounter { get; private set; }
    internal uint GraphicsFamily { get; private set; }
    internal uint ComputeFamily { get; private set; }
    internal uint TransferFamily { get; private set; }
    internal bool HasAsyncComputeQueue { get; private set; }
    internal bool HasTransferQueue { get; private set; }
    internal bool GraphicsSupportsTimestamps { get; private set; }
    internal bool ComputeSupportsTimestamps { get; private set; }
    internal VkRenderGraph RenderGraph { get; private set; } = null!;
    internal VkPassMarks? PassMarks { get; private set; }
    private bool _marksPasses;

    internal bool IsVulkan14 { get; private set; }
    internal ulong MinUniformBufferOffsetAlignment { get; private set; }
    internal float TimestampPeriod { get; private set; }
    internal uint MaxVertexInputBindings { get; private set; }
    internal uint VendorId { get; private set; }
    internal uint DeviceId { get; private set; }
    internal uint DriverVersion { get; private set; }
    internal bool SupportsDivisor { get; private set; }
    internal bool SupportsInt64 { get; private set; }
    internal bool SupportsMemoryBudget { get; private set; }
    internal bool SupportsAccelerationStructure { get; private set; }
    internal bool RayQueryEnabled { get; private set; }
    internal bool OpacityMicromapEnabled { get; private set; }
    internal bool ShadingRateEnabled { get; private set; }
    internal bool SubgroupSizeControlEnabled { get; private set; }
    internal uint MinAsScratchOffsetAlignment { get; private set; }
    internal ulong MaxGeometryCount { get; private set; }
    internal ulong MaxInstanceCount { get; private set; }
    internal VkRayTracingFunctions? RayTracing { get; private set; }
    internal VkAsScratchPool? AsScratchPool { get; private set; }
    internal VkBlasCompactor? BlasCompactor { get; private set; }
    internal VkBindless? Bindless { get; private set; }
    internal bool SupportsDebugUtils { get; private set; }

    internal IReadOnlySet<string> DisabledFeatures { get; private set; } = new HashSet<string>();
    internal int CurrentFrameIndex { get; private set; }

    internal FrameSlot CurrentFrame => _frames[CurrentFrameIndex];
    internal VkSwapchain Swapchain { get; private set; } = null!;

    internal VkPipelineManager Pipelines { get; private set; } = null!;

    internal bool HasHdrMetadata { get; private set; }

    /// <summary>Whether sets are allocated from a pool each frame, because the driver has no push descriptors.</summary>
    internal bool PoolsDescriptors { get; private set; }

    /// <summary>Whether shaders sample block-compressed textures. Without it, uploads unpack them.</summary>
    internal bool SamplesBlocks { get; private set; }

    internal VkSampler GetSampler(Sampler sampler) => _samplers[(int)sampler];
    internal int Width { get; private set; }

    internal int Height { get; private set; }


    internal bool HasRecordedUploadsThisFrame { get; set; }

    private readonly ConcurrentDictionary<VkFormat, bool> _fetchable = new();

    // Whether vertices can have attributes of a format. Asked at every change of pipeline, on every recording thread.
    internal bool CanFetch(VkFormat format)
    {
        if (_fetchable.TryGetValue(format, out var known)) return known;
        VkFormatProperties properties;
        Vk.GetPhysicalDeviceFormatProperties(PhysicalDevice, format, &properties);
        return _fetchable[format] = properties.bufferFeatures.HasFlag(VkFormatFeatureFlagBits.FormatFeatureVertexBufferBit);
    }

    public void WarmPipeline(Pipeline pipeline, in AttachmentSignature signature)
    {
        var shaderRes = VkShaderResource.GetOrCreate(this, pipeline.Shader, _logger);
        var attachments = new VkAttachmentFormats(
            signature.SecondColorFormat is null ? 1 : 2,
            MapFormat(signature.ColorFormat),
            signature.SecondColorFormat is { } second ? MapFormat(second) : VkFormat.FormatUndefined,
            0, 0, 0, 0, 0, 0,
            signature.HasDepth ? VkTextureResource.MapTextureFormat(signature.DepthFormat) : VkFormat.FormatUndefined,
            (uint)Math.Max(1, signature.SampleCount),
            signature.ShadingRate);
        Pipelines.Warm(pipeline, shaderRes, in attachments, VertexPulling.ShouldPull(this, pipeline, shaderRes));

        VkFormat MapFormat(TextureFormat format) => format switch
        {
            // What draws to an HDR window draws into its stand-in (HdrWindow).
            TextureFormat.Rgba8Unorm when Capabilities.HdrOutput => VkFormat.FormatR16g16b16a16Sfloat,
            TextureFormat.Rgba8Unorm => Swapchain.IsValid && Swapchain.Format != 0
                ? Swapchain.Format
                : VkFormat.FormatR8g8b8a8Unorm,
            _ => VkTextureResource.MapTextureFormat(format)
        };
    }

    public void WarmPipeline(ComputePipeline pipeline) =>
        Pipelines.Warm(pipeline, VkShaderResource.GetOrCreate(this, pipeline.Shader, _logger));

    public int RegisterBindless(GPUTexture texture)
    {
        if (Bindless is null) return -1;
        VkTextureResource texRes;
        lock (texture.Backing)
        {
            texRes = texture.Backing.Get<VkTextureResource>(this)
                  ?? texture.Backing.Set(this, new VkTextureResource(this));
            if (_inFrame)
            {
                texRes.Prepare(texture, _commands);
            }
            else
            {
                // BeginFrame resets the upload command buffer, so an upload recorded now would be lost.
                texRes.EnsureAllocated(texture);
                _pendingBindlessUploads.Enqueue(texture);
            }
        }
        var isCube = texture.Dimension is TextureDimension.Cube or TextureDimension.CubeArray;
        var slot = Bindless.RegisterTexture(texRes, isCube);
        texture.BindlessIndex = slot;
        return slot;
    }

    internal void SetAllocator(VkMemoryAllocator allocator)
    {
        Allocator = allocator;
        foreach (var frame in _frames)
            frame.InitializeHostRing(allocator);
    }

    public void Resize(int framebufferWidth, int framebufferHeight)
    {
        Width = Math.Max(0, framebufferWidth);
        Height = Math.Max(0, framebufferHeight);
        _swapchainDirty = true;
    }

    /// <summary>
    ///     Lets go of the surface, for when the system takes the window away. Call it between frames. Frames draw to
    ///     nothing until <see cref="RestoreSurface" />.
    /// </summary>
    public void ReleaseSurface()
    {
        if (_surface == VkSurfaceKHR.Zero) return;
        Vk.DeviceWaitIdle(_device);
        Swapchain.Recreate(0, 0, _vsync);
        Vk.DestroySurfaceKHR(_instance, _surface, null);
        _surface = VkSurfaceKHR.Zero;
        (Width, Height) = (0, 0);
    }

    /// <summary>Saves the compiled pipelines for the next start. Disposing the device does too, but a phone may end the app before that.</summary>
    public void SavePipelines() => _pipelineCache.Save();

    /// <summary>Draws to the window again after <see cref="ReleaseSurface" />.</summary>
    public void RestoreSurface()
    {
        ReleaseSurface();
        _surface = _window.CreateSurface(_instance);
        Swapchain.Surface = _surface;
        var size = _window.FramebufferSize;
        Resize(size.X, size.Y);
    }

    public GpuTimer CreateGpuTimer() => new VkGpuTimer(this, _commands);

    internal void TrackShaderResource(VkShaderResource res)
    {
        lock (_shaderLock) _shaderResources.Add(res);
    }

    internal void TrackAccelerationStructure(VkAccelerationStructureResource res)
    {
        lock (_rtResourceLock) _asResources.Add(res);
    }

    internal void UntrackAccelerationStructure(VkAccelerationStructureResource res)
    {
        lock (_rtResourceLock) _asResources.Remove(res);
    }

    internal void TrackOpacityMicromap(VkOpacityMicromapResource res)
    {
        lock (_rtResourceLock) _ommResources.Add(res);
    }

    internal void UntrackOpacityMicromap(VkOpacityMicromapResource res)
    {
        lock (_rtResourceLock) _ommResources.Remove(res);
    }

    internal void Retire(Action destroyAction)
    {
        if (_disposed)
        {
            // Statics, such as a UI blur's pooled targets, let go of their resources only once the next device is set
            // up. This device is gone by then, and destroying anything on it would crash.
            if (_device != VkDevice.Zero) destroyAction();
            return;
        }
        _crossThreadRetire.Enqueue(destroyAction);
    }

    internal void WaitForTimeline(ulong value)
    {
        if (value == 0) return;
        var start = Stopwatch.GetTimestamp();
        if (_usesSubmitFences) WaitForSubmitFences(value);
        else WaitForTimelineSemaphore(value);
        _frameWaitTicks += Stopwatch.GetTimestamp() - start;
    }

    private void WaitForTimelineSemaphore(ulong value)
    {
        var tl = _timeline;
        var waitInfo = new VkSemaphoreWaitInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreWaitInfo,
            semaphoreCount = 1,
            pSemaphores = &tl,
            pValues = &value
        };
        Check(Vk.WaitSemaphores(_device, &waitInfo, ulong.MaxValue), "vkWaitSemaphores");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_device != VkDevice.Zero)
        {
            Pipelines.WaitForWarming();
            Vk.DeviceWaitIdle(_device);
            lock (_shaderLock)
            {
                foreach (var sr in _shaderResources) sr.Dispose();
                _shaderResources.Clear();
            }
            VkAccelerationStructureResource[] liveAs;
            VkOpacityMicromapResource[] liveOmm;
            lock (_rtResourceLock)
            {
                liveAs = [.. _asResources];
                liveOmm = [.. _ommResources];
                _asResources.Clear();
                _ommResources.Clear();
            }
            foreach (var asRes in liveAs) asRes.Dispose();
            foreach (var ommRes in liveOmm) ommRes.Dispose();
            BlasCompactor?.Dispose();
            AsScratchPool?.Dispose();
            while (_crossThreadRetire.TryDequeue(out var action)) action();
            foreach (var frame in _frames) frame.Dispose();
            RenderGraph.Dispose();
            PassMarks?.Dispose();
            Pipelines.Dispose();
            _pipelineCache.Dispose();
            for (var i = 0; i < _samplers.Length; i++)
            {
                if (_samplers[i] == VkSampler.Zero) continue;
                Vk.DestroySampler(_device, _samplers[i], null);
                _samplers[i] = VkSampler.Zero;
            }
            Bindless?.Dispose();
            foreach (var ps in _pendingStreams)
            {
                if (ps.StagingBuffer != VkBuffer.Zero) Vk.DestroyBuffer(_device, ps.StagingBuffer, null);
                Allocator?.Free(ps.StagingAlloc);
            }
            _pendingStreams.Clear();
            if (_transferPool != VkCommandPool.Zero) Vk.DestroyCommandPool(_device, _transferPool, null);
            Swapchain.Dispose();
            if (_fallbackView != VkImageView.Zero) Vk.DestroyImageView(_device, _fallbackView, null);
            if (_fallbackImage != VkImage.Zero) Vk.DestroyImage(_device, _fallbackImage, null);
            if (_fallbackAlloc is not null) Allocator?.Free(_fallbackAlloc);
            Allocator?.Dispose();
            if (_transferTimeline != VkSemaphore.Zero) Vk.DestroySemaphore(_device, _transferTimeline, null);
            if (_computeTimeline != VkSemaphore.Zero) Vk.DestroySemaphore(_device, _computeTimeline, null);
            DestroySubmitFences();
            if (_timeline != VkSemaphore.Zero) Vk.DestroySemaphore(_device, _timeline, null);
            Vk.DestroyDevice(_device, null);
            _device = VkDevice.Zero;
        }

        if (_surface != VkSurfaceKHR.Zero) Vk.DestroySurfaceKHR(_instance, _surface, null);
        if (_debugMessenger != VkDebugUtilsMessengerEXT.Zero)
            Vk.DestroyDebugUtilsMessengerEXT(_instance, _debugMessenger, null);
        if (_instance != VkInstance.Zero) VkInstances.Destroy(_instance);
        if (RenderMarker.Sink == _markerSink) RenderMarker.Sink = null;
        if (_selfHandle.IsAllocated) _selfHandle.Free();
    }

    internal static void Check(VkResult result, string operation)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Vulkan call {operation} failed with {result}. {VkPassMarks.Current?.Describe()}".TrimEnd());
    }

    private void InsertMarker(ReadOnlySpan<char> message, MarkerType type)
    {
        if (!SupportsDebugUtils || !_inFrame) return;
        _commands.InsertMarker(message);
    }
}
