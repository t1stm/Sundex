using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DUpscalerGpuTests(ITestOutputHelper output)
{
    private const int Width = 640, Height = 360, Frames = 24;

    /// <summary>
    ///     Half-size frames from a moving camera resolve close to a full-size frame. Wrong motion vectors, jitter or
    ///     depth would smear the history over it, and the image would be no closer than a bilinear stretch.
    /// </summary>
    [Theory]
    [InlineData(Upscaler.Fsr3)]
    [InlineData(Upscaler.Fsr4)]
    public void Upscaler_ResolvesAMovingCameraCloserThanABilinearStretch(Upscaler upscaler)
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(Width, Height), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
        using var renderer = new ReferenceRenderer3D(device);
        var unavailable = renderer.UpscalerUnavailableReason(upscaler);
        Assert.SkipUnless(unavailable is null, unavailable ?? "");

        var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Width, Height)) { NearPlane = 0.1f };
        // Eight samples a pixel is the closest there is to what the upscalers accumulate.
        var reference = Render(Upscaler.Off, 1f, 8);
        var stretched = Difference(reference, Render(Upscaler.Off, 0.5f, 1));
        var upscaled = Difference(reference, Render(upscaler, 0.5f, 1));

        Assert.Equal(upscaler, renderer.ActiveUpscaler);
        Assert.Null(renderer.UpscalerUnavailableReason(upscaler));
        output.WriteLine($"Mean difference from full size: {upscaler} {upscaled:F2}, bilinear {stretched:F2}");
        Assert.True(upscaled < stretched, $"{upscaler} differs by {upscaled:F2}, a bilinear stretch by {stretched:F2}.");

        byte[] Render(Upscaler mode, float scale, int samples)
        {
            (renderer.Upscaler, renderer.RenderScale, renderer.Samples) = (mode, scale, samples);
            renderer.ResetTemporalHistory();
            var pixels = new byte[Width * Height * 4];
            for (var frame = 1; frame <= Frames; frame++)
            {
                camera.Position = new Vector3(-2f + 4f * frame / Frames, 4f, 14f);
                camera.LookAt(new Vector3(0f, 2f, 0f));
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, Width, Height);
                if (frame == Frames) device.ReadPixels(new Box2i(0, 0, Width, Height), pixels);
                device.EndFrame();
            }
            return pixels;
        }
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class SceneDepthConsumer : ICustomGeometry3D
    {
        public bool WantDepth { get; set; }
        public bool SawDepth { get; private set; }
        public bool NeedsSceneDepth(in Render3DContext context) => WantDepth;
        public void DrawTransparent(ICommandList commands, in Render3DContext context) =>
            SawDepth = context.SceneDepth is not null;
    }

    /// <summary>
    ///     When custom geometry requests <see cref="ICustomGeometry3D.NeedsSceneDepth" />, FSR 4 reuses the R32Float
    ///     <c>_hSceneDepthCopy</c> already produced by <c>OpaqueColorSnapshot</c> with zero Vulkan sync/layout errors
    ///     and identical upscaled output.
    /// </summary>
    [Fact]
    public void Fsr4_WithSceneDepthConsumer_ReusesSceneDepthCopy_WithoutValidationErrors()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        var prevValidation = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Width, Height), StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            var camera = new PerspectiveCamera(new Vector3(0f, 4f, 14f), new Vector2i(Width, Height)) { NearPlane = 0.1f };
            camera.LookAt(new Vector3(0f, 2f, 0f));

            byte[] baseline;
            using (var sceneBase = ProceduralSceneBuilder.BuildArchitecturalScene(device))
            using (var rBase = new ReferenceRenderer3D(device)
            {
                Upscaler = Upscaler.Fsr4,
                RenderScale = 0.75f,
                Samples = 1,
                RtGiQuality = RtGiQuality.Off,
                RtReflections = false,
                ContactShadows = false
            })
            {
                sceneBase.CustomGeometry.Add(new SceneDepthConsumer { WantDepth = false });
                var unavailable = rBase.UpscalerUnavailableReason(Upscaler.Fsr4);
                Assert.SkipUnless(unavailable is null, unavailable ?? "");
                baseline = RenderSixFrames(rBase, sceneBase);
                Assert.False(rBase.ReusesSceneDepthForUpscale);
            }

            var consumer = new SceneDepthConsumer { WantDepth = true };
            byte[] reused;
            using (var sceneReused = ProceduralSceneBuilder.BuildArchitecturalScene(device))
            using (var rReused = new ReferenceRenderer3D(device)
            {
                Upscaler = Upscaler.Fsr4,
                RenderScale = 0.75f,
                Samples = 1,
                RtGiQuality = RtGiQuality.Off,
                RtReflections = false,
                ContactShadows = false
            })
            {
                sceneReused.CustomGeometry.Add(consumer);
                reused = RenderSixFrames(rReused, sceneReused);
                Assert.Equal(Upscaler.Fsr4, rReused.ActiveUpscaler);
                Assert.True(rReused.ReusesSceneDepthForUpscale, "Expected FSR 4 to reuse _hSceneDepthCopy.");
            }

            byte[] baseline2;
            using (var sceneBase2 = ProceduralSceneBuilder.BuildArchitecturalScene(device))
            using (var rBase2 = new ReferenceRenderer3D(device)
            {
                Upscaler = Upscaler.Fsr4,
                RenderScale = 0.75f,
                Samples = 1,
                RtGiQuality = RtGiQuality.Off,
                RtReflections = false,
                ContactShadows = false
            })
            {
                sceneBase2.CustomGeometry.Add(new SceneDepthConsumer { WantDepth = false });
                baseline2 = RenderSixFrames(rBase2, sceneBase2);
            }

            Assert.True(consumer.SawDepth, "Expected custom geometry to receive SceneDepth.");
            Assert.Contains(reused, b => b > 16);
            var diff = Difference(baseline, reused);
            var selfDiff = Difference(baseline, baseline2);
            output.WriteLine($"FSR4 diff(base, reused)={diff:F4}, diff(base, base2)={selfDiff:F4}");
            Assert.True(diff <= Math.Max(0.01, selfDiff * 1.5),
                $"Reused SceneDepthCopy diverged by {diff:F4} (self-run diff={selfDiff:F4}).");

            // Check for zero Vulkan sync hazards or image layout errors (ignoring third-party FSR4 binary SPIR-V warnings).
            var problems = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains("SYNC-HAZARD", StringComparison.OrdinalIgnoreCase)
                            || m.Contains("imageLayout", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.True(problems.Count == 0, "Unexpected Vulkan sync/layout validation logs:\n" + string.Join('\n', problems));

            byte[] RenderSixFrames(ReferenceRenderer3D r, Scene3DData scene)
            {
                var pixels = new byte[Width * Height * 4];
                for (var frame = 0; frame < 6; frame++)
                {
                    var cmd = device.BeginFrame();
                    r.RenderFrame(cmd, scene, camera, Width, Height, dt: 0f);
                    if (frame == 5) device.ReadPixels(new Box2i(0, 0, Width, Height), pixels);
                    device.EndFrame();
                }
                return pixels;
            }
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevValidation;
        }
    }

    private static double Difference(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++)
            if (i % 4 != 3) sum += Math.Abs(a[i] - b[i]);
        return sum / (a.Length * 0.75);
    }
}
