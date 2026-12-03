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
public class Render3DGpuTests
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
    public void ReferenceRenderer3D_Renders_PBR_Shadows_Sky_Bloom_Velocity_WithZeroValidationErrors()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return;
        }

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        if (!backend.Probe(out _))
            return;

        var prevVal = Environment.GetEnvironmentVariable("SUNDEX_VULKAN_VALIDATION");
        Environment.SetEnvironmentVariable("SUNDEX_VULKAN_VALIDATION", "sync");
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "Render3DGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
            using var renderer = new ReferenceRenderer3D(device);

            var camera = new PerspectiveCamera(new Vector3(0f, 3.2f, 11.5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 2.2f, 0f));

            var pixels = new byte[256 * 256 * 4];
            for (var f = 0; f < 4; f++)
            {
                camera.Position += new Vector3(0.05f * f, 0f, 0f);
                camera.LookAt(new Vector3(0f, 2.2f, 0f));
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 3)
                    device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }

            // Verify image has varied non-black pixels (lit geometry + sky + shadows)
            var uniqueColors = new HashSet<uint>();
            for (var i = 0; i < pixels.Length; i += 4)
            {
                uint packed = (uint)(pixels[i] | (pixels[i + 1] << 8) | (pixels[i + 2] << 16) | (pixels[i + 3] << 24));
                uniqueColors.Add(packed);
            }
            Assert.True(uniqueColors.Count > 50, $"Expected rich 3D rendered image, got only {uniqueColors.Count} unique colors.");
            Assert.NotNull(renderer.LastVelocityTexture);

            // The camera looks slightly down a lit courtyard: sky above, textured floor below.
            var top = (8 * 256 + 128) * 4;
            Assert.True(pixels[top + 2] > pixels[top] && pixels[top + 2] > 100,
                $"Expected blue sky at the top, got ({pixels[top]},{pixels[top + 1]},{pixels[top + 2]}).");
            var bottom = (248 * 256 + 128) * 4;
            Assert.True(pixels[bottom] > 120 && pixels[bottom + 1] > 120,
                $"Expected a lit floor at the bottom, got ({pixels[bottom]},{pixels[bottom + 1]},{pixels[bottom + 2]}).");

            AssertNoValidationErrors(sink);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUNDEX_VULKAN_VALIDATION", prevVal);
        }
    }
}
