using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D;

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
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return;
        }

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D | DeviceRequirements.AsyncCompute);
        if (!backend.Probe(out _))
            return;

        var prevVal = Environment.GetEnvironmentVariable("SUNDEX_VULKAN_VALIDATION");
        Environment.SetEnvironmentVariable("SUNDEX_VULKAN_VALIDATION", "sync");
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

            AssertNoValidationErrors(sink);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUNDEX_VULKAN_VALIDATION", prevVal);
        }
    }
}
