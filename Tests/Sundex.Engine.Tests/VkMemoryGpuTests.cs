using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public unsafe class VkMemoryGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool TryOpenVulkan(out NativeWindow? window, out VkGraphicsDevice? device, out CaptureSink sink, out ILogger logger)
    {
        window = null;
        device = null;
        sink = new CaptureSink();
        logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();

        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(128, 128),
            Title = "VkMemoryGpuTests",
            StartVisible = false
        };
        var backend = new VulkanBackend();
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        backend.ConfigureWindow(nws);
        window = new NativeWindow(nws);
        device = (VkGraphicsDevice)backend.CreateDevice(window, logger);
        return true;
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan validation/warning logs:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void MemoryStats_Textures_And_Placements_RoundTrip()
    {
        if (!TryOpenVulkan(out var window, out var device, out var sink, out _))
            return;

        try
        {
            var cmds = (VkCommandList)device!.BeginFrame();
            var initialStats = device.MemoryStats.ToArray();
            Assert.NotEmpty(initialStats);
            Assert.Contains(initialStats, h => h.DeviceLocal && h.Size > 0);
            Assert.All(initialStats, h => Assert.True(h.Size > 0 && h.Budget > 0));

            // 1. Textures: RGBA8 with mipmaps + subrect update, and RGBA32F without mipmaps.
            using var tex8 = new GPUTexture { Width = 32, Height = 32, Format = TextureFormat.Rgba8Unorm, MipmapMode = MipmapMode.Enabled };
            using var img8 = new Image<Rgba32>(32, 32, new Rgba32(10, 20, 30, 255));
            tex8.QueueUploadToGPU(img8.Frames.RootFrame);
            var vkTex8 = new VkTextureResource(device);
            vkTex8.Prepare(tex8, cmds);

            using var subImg = new Image<Rgba32>(8, 8, new Rgba32(200, 100, 50, 255));
            tex8.QueueUploadToGPU(subImg.Frames.RootFrame, new Rectangle(4, 4, 8, 8));
            vkTex8.Prepare(tex8, cmds);

            using var texF = new GPUTexture { Width = 16, Height = 16, Format = TextureFormat.Rgba32Float, MipmapMode = MipmapMode.Disabled };
            using var imgF = new Image<RgbaVector>(16, 16, new RgbaVector(0.25f, 0.5f, 0.75f, 1.0f));
            texF.QueueUploadToGPU(imgF.Frames.RootFrame);
            var vkTexF = new VkTextureResource(device);
            vkTexF.Prepare(texF, cmds);

            // 2. All 5 MemoryPlacements: flags + GPU copy round-trip.
            var placements = new[]
            {
                MemoryPlacement.Auto,
                MemoryPlacement.Device,
                MemoryPlacement.DeviceMapped,
                MemoryPlacement.Host,
                MemoryPlacement.HostCached
            };

            var expected = Enumerable.Range(100, 64).ToArray();
            var resources = new List<(MemoryPlacement Placement, VkBufferResource Resource, GpuBuffer<int> Buffer)>();
            foreach (var placement in placements)
            {
                var buf = new GpuBuffer<int>(BufferUsage.Vertex) { Placement = placement };
                buf.SetData(expected);
                var res = new VkBufferResource(device, placement);
                res.Prepare(buf, cmds);
                resources.Add((placement, res, buf));

                var flags = res.MemoryPropertyFlags;
                switch (placement)
                {
                    case MemoryPlacement.Device:
                    case MemoryPlacement.Auto:
                        Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit));
                        break;
                    case MemoryPlacement.DeviceMapped:
                        Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit));
                        if (!device.Allocator!.IsSharedMemory &&
                            !SundexEnvironment.DisabledFeatures.Contains("rebar"))
                        {
                            Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit));
                        }
                        break;
                    case MemoryPlacement.Host:
                        Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit));
                        Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit));
                        if (!device.Allocator!.IsSharedMemory)
                            Assert.False(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit));
                        break;
                    case MemoryPlacement.HostCached:
                        Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit));
                        Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostCachedBit));
                        break;
                }
            }

            device.EndFrame();

            // Refresh MemoryStats on next BeginFrame and verify SundexUsage > 0
            cmds = (VkCommandList)device.BeginFrame();
            var afterStats = device.MemoryStats.ToArray();
            Assert.Contains(afterStats, h => h.SundexUsage > 0);

            foreach (var (placement, res, buf) in resources)
            {
                var readback = new GpuBuffer<int>(BufferUsage.Vertex) { Placement = MemoryPlacement.HostCached };
                readback.SetData(new int[expected.Length]);
                var rbRes = new VkBufferResource(device, MemoryPlacement.HostCached);
                rbRes.Prepare(readback, cmds);

                var region = new VkBufferCopy { srcOffset = 0, dstOffset = 0, size = (ulong)(expected.Length * sizeof(int)) };
                Vk.CmdCopyBuffer(cmds.MainCommandBuffer, res.ActiveBuffer, rbRes.ActiveBuffer, 1, &region);

                var barrier = new VkMemoryBarrier2
                {
                    sType = VkStructureType.StructureTypeMemoryBarrier2,
                    srcStageMask = VkPipelineStageFlagBits2.PipelineStage2TransferBit,
                    srcAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
                    dstStageMask = VkPipelineStageFlagBits2.PipelineStage2HostBit,
                    dstAccessMask = VkAccessFlagBits2.Access2HostReadBit
                };
                var dep = new VkDependencyInfo
                {
                    sType = VkStructureType.StructureTypeDependencyInfo,
                    memoryBarrierCount = 1,
                    pMemoryBarriers = &barrier
                };
                Vk.CmdPipelineBarrier2(cmds.MainCommandBuffer, &dep);

                device.EndFrame();
                Vk.DeviceWaitIdle(device.Device);

                var actual = new int[expected.Length];
                Marshal.Copy((nint)rbRes.ActiveMappedPtr, actual, 0, actual.Length);
                Assert.True(expected.SequenceEqual(actual), $"Data mismatch for placement {placement}");

                rbRes.Dispose();
                readback.Dispose();
                cmds = (VkCommandList)device.BeginFrame();
            }

            // 3. Multi-frame partial update sync on WithCPUCache (DeviceMapped & Host).
            foreach (var placement in new[] { MemoryPlacement.DeviceMapped, MemoryPlacement.Host })
            {
                var cacheBuf = new GpuBuffer<int>.WithCPUCache(BufferUsage.Vertex) { Placement = placement };
                cacheBuf.ResizeCPUBuffer(16);
                for (var i = 0; i < 16; i++) cacheBuf[i] = i + 1;

                var cacheRes = new VkBufferResource(device, placement);
                cacheRes.Prepare(cacheBuf, cmds); // Frame A: full replace
                device.EndFrame();

                cmds = (VkCommandList)device.BeginFrame(); // Frame B (other slot!)
                cacheBuf[3] = 999; // Partial update only on index 3
                cacheRes.Prepare(cacheBuf, cmds);
                device.EndFrame();

                cmds = (VkCommandList)device.BeginFrame(); // Frame A again: partial update on index 7
                cacheBuf[7] = 777;
                cacheRes.Prepare(cacheBuf, cmds);

                var rbBuf = new GpuBuffer<int>(BufferUsage.Vertex) { Placement = MemoryPlacement.HostCached };
                rbBuf.SetData(new int[16]);
                var rbRes = new VkBufferResource(device, MemoryPlacement.HostCached);
                rbRes.Prepare(rbBuf, cmds);

                var region = new VkBufferCopy { srcOffset = 0, dstOffset = 0, size = 16 * sizeof(int) };
                Vk.CmdCopyBuffer(cmds.MainCommandBuffer, cacheRes.ActiveBuffer, rbRes.ActiveBuffer, 1, &region);

                var barrier = new VkMemoryBarrier2
                {
                    sType = VkStructureType.StructureTypeMemoryBarrier2,
                    srcStageMask = VkPipelineStageFlagBits2.PipelineStage2TransferBit,
                    srcAccessMask = VkAccessFlagBits2.Access2TransferWriteBit,
                    dstStageMask = VkPipelineStageFlagBits2.PipelineStage2HostBit,
                    dstAccessMask = VkAccessFlagBits2.Access2HostReadBit
                };
                var dep = new VkDependencyInfo
                {
                    sType = VkStructureType.StructureTypeDependencyInfo,
                    memoryBarrierCount = 1,
                    pMemoryBarriers = &barrier
                };
                Vk.CmdPipelineBarrier2(cmds.MainCommandBuffer, &dep);

                device.EndFrame();
                Vk.DeviceWaitIdle(device.Device);

                var actual = new int[16];
                Marshal.Copy((nint)rbRes.ActiveMappedPtr, actual, 0, 16);
                Assert.Equal(999, actual[3]);
                Assert.Equal(777, actual[7]);
                Assert.Equal(1, actual[0]);
                Assert.Equal(16, actual[15]);

                rbRes.Dispose();
                rbBuf.Dispose();
                cacheRes.Dispose();
                cacheBuf.Dispose();
                cmds = (VkCommandList)device.BeginFrame();
            }

            device.EndFrame();

            foreach (var (_, res, buf) in resources)
            {
                res.Dispose();
                buf.Dispose();
            }
            vkTex8.Dispose();
            vkTexF.Dispose();

            AssertNoValidationErrors(sink);
        }
        finally
        {
            device?.Dispose();
            window?.Dispose();
        }
    }

    /// <summary>
    ///     A static that outlives the device, such as a UI blur's pooled targets, lets go of its textures when the next
    ///     device is set up. Destroying them on the device that's gone would take the process down.
    /// </summary>
    [Fact]
    public void ResourcesDisposed_AfterTheirDevice_DestroyNothing()
    {
        if (!TryOpenVulkan(out var window, out var device, out _, out _))
            return;

        using (window)
        {
            var commands = device!.BeginFrame();
            var texture = new GPUTexture
            {
                Width = 16, Height = 16, Usage = TextureUsage.Sampled | TextureUsage.RenderTarget, MipmapMode = MipmapMode.Disabled
            };
            commands.BeginPass(new PassDescription(texture, Vector4.Zero));
            commands.EndPass();
            device.EndFrame();
            Assert.NotNull(texture.Backing.Get<VkTextureResource>(device));

            device.Dispose();
            texture.Dispose();

            var ran = false;
            device.Retire(() => ran = true);
            Assert.False(ran);
        }
    }

    [Fact]
    public void DisableRebar_FallsBack_DeviceMapped_To_Host()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        var prev = SundexEnvironment.DisabledFeatures;
        SundexEnvironment.DisabledFeatures = new HashSet<string> { "rebar" };
        try
        {
            if (!TryOpenVulkan(out var window, out var device, out var sink, out _))
                return;

            try
            {
                var cmds = (VkCommandList)device!.BeginFrame();
                var buf = new GpuBuffer<int>(BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };
                buf.SetData([1, 2, 3, 4]);
                var res = new VkBufferResource(device, MemoryPlacement.DeviceMapped);
                res.Prepare(buf, cmds);

                var flags = res.MemoryPropertyFlags;
                Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit));
                Assert.True(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit));
                if (!device.Allocator!.IsSharedMemory)
                    Assert.False(flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit));

                device.EndFrame();
                res.Dispose();
                buf.Dispose();
                AssertNoValidationErrors(sink);
            }
            finally
            {
                device?.Dispose();
                window?.Dispose();
            }
        }
        finally
        {
            SundexEnvironment.DisabledFeatures = prev;
        }
    }
}
