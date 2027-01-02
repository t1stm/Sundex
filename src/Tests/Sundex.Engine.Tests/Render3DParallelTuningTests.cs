using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Components.Panels;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Debug;
using Sundex.Render3D;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DParallelTuningTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void ReferenceRenderer3D_AsyncCompute_And_ParallelShadowCascades_SyncValidationClean()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D | DeviceRequirements.AsyncCompute);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device with AsyncCompute unavailable.");

        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "Render3DParallelTuningTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
            using var renderer = new ReferenceRenderer3D(device)
            {
                UseAsyncCompute = true,
                UseParallelShadows = true
            };

            var camera = new PerspectiveCamera(new Vector3(0f, 3.2f, 11.5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 2.2f, 0f));

            var pixels = new byte[256 * 256 * 4];
            for (var f = 0; f < 5; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 4)
                    device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }

            var uniqueColors = new HashSet<uint>();
            for (var i = 0; i < pixels.Length; i += 4)
                uniqueColors.Add((uint)(pixels[i] | (pixels[i + 1] << 8) | (pixels[i + 2] << 16) | (pixels[i + 3] << 24)));
            Assert.True(uniqueColors.Count > 50, $"Expected rich 3D rendered image, got only {uniqueColors.Count} unique colors.");

            var timings = device.LastPassTimings;
            Assert.NotEmpty(timings);
            var clusterTiming = timings.FirstOrDefault(t => t.Name == "ClusterLights");
            Assert.Equal("ClusterLights", clusterTiming.Name);
            Assert.Equal(GpuPassQueue.AsyncCompute, clusterTiming.Queue);
            Assert.True(clusterTiming.GpuMs > 0.0, $"Expected non-zero AsyncCompute ClusterLights timing, got {clusterTiming.GpuMs}");

            var parallelShadow = timings.FirstOrDefault(t => t.Queue == GpuPassQueue.ParallelBatch && t.Name.Contains("ShadowCascade", StringComparison.Ordinal));
            Assert.False(string.IsNullOrEmpty(parallelShadow.Name), "Expected a ParallelBatch timing entry for ShadowCascades.");
            Assert.True(parallelShadow.GpuMs > 0.0, $"Expected non-zero ParallelBatch timing, got {parallelShadow.GpuMs}");

            var seqSum = timings.Where(t => t.Queue == GpuPassQueue.Graphics).Sum(t => t.GpuMs);
            Assert.True(device.LastFrameGpuMs >= seqSum * 0.99,
                $"Expected LastFrameGpuMs ({device.LastFrameGpuMs:F4} ms) >= sum(sequential) ({seqSum:F4} ms)");

            var recorder = new FrameProfilerRecorder();
            var snap = recorder.Record(device, 8.0, scene.OpaqueScene.InstanceCount, 1000);
            Assert.True(snap.FrameGpuMs > 0.0);
            Assert.Equal(device.LastFrameCpuMs, snap.FrameCpuMs);
            Assert.Equal(8.0, snap.TotalMs);
            Assert.Equal(timings.Count, snap.Passes.Count);
            Assert.Single(snap.HistoryMs);

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    [Fact]
    public void ReferenceRenderer3D_Sponza_WholeFrameTimings_AsyncAndParallelMatrix()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        var sponzaDir = FindRepoAssetDir("Assets3D", "cooked", "Sponza");
        Assert.SkipUnless(sponzaDir is not null && File.Exists(Path.Combine(sponzaDir, "Sponza.snx.mesh")),
            "Cooked Sponza not available.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D | DeviceRequirements.AsyncCompute);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device with AsyncCompute unavailable.");

        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(1280, 720), Title = "D8TuningMatrix", StartVisible = false };
        backend.ConfigureWindow(nws);

        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        using var scene = CookedSceneLoader.Load(device, sponzaDir!);
        using var renderer = new ReferenceRenderer3D(device);

        var camera = new PerspectiveCamera(new Vector3(-7f, 2.5f, 0f), new Vector2i(1280, 720))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(60f),
            NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(4f, 2.5f, 0f));

        var configs = new (string Label, bool AsyncCompute, bool ParallelShadows)[]
        {
            ("Sequential", false, false),
            ("AsyncCompute", true, false),
            ("ParallelShadows", false, true),
            ("Async+Parallel", true, true)
        };

        var lines = new List<string> { $"GPU={device.Capabilities.Renderer} ({device.Capabilities.Version})" };
        foreach (var (label, asyncCompute, parallelShadows) in configs)
        {
            renderer.UseAsyncCompute = asyncCompute;
            renderer.UseParallelShadows = parallelShadows;
            var frameSamples = new List<double>();
            var clusterSamples = new List<double>();
            var shadowSamples = new List<double>();

            for (var f = 0; f < 40; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 1280, 720);
                device.EndFrame();
                if (f >= 10 && device.LastFrameGpuMs > 0.0)
                {
                    frameSamples.Add(device.LastFrameGpuMs);
                    var c = device.LastPassTimings.FirstOrDefault(t => t.Name == "ClusterLights");
                    if (!string.IsNullOrEmpty(c.Name)) clusterSamples.Add(c.GpuMs);
                    var s = parallelShadows
                        ? device.LastPassTimings.Where(t => t.Queue == GpuPassQueue.ParallelBatch).Sum(t => t.GpuMs)
                        : device.LastPassTimings.Where(t => t.Name.StartsWith("ShadowCascade", StringComparison.Ordinal)).Sum(t => t.GpuMs);
                    shadowSamples.Add(s);
                }
            }

            Assert.NotEmpty(frameSamples);
            var p50 = GpuTimer.Percentile(frameSamples, 50);
            var p95 = GpuTimer.Percentile(frameSamples, 95);
            var c50 = clusterSamples.Count > 0 ? GpuTimer.Percentile(clusterSamples, 50) : 0.0;
            var s50 = shadowSamples.Count > 0 ? GpuTimer.Percentile(shadowSamples, 50) : 0.0;
            lines.Add($"{label}: frame p50={p50:F3}ms p95={p95:F3}ms cluster p50={c50:F3}ms shadows p50={s50:F3}ms");
        }

        Console.WriteLine(string.Join(Environment.NewLine, lines));
    }

    private static string? FindRepoAssetDir(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}
