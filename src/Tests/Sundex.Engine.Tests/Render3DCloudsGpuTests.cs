using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DCloudsGpuTests(ITestOutputHelper output)
{
    // An odd size, as the clouds' half resolution rounds up.
    private const int Size = 255;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>Asks for the scene's color as water does, for which the clouds behind geometry are drawn too.</summary>
    private sealed class ReadsSceneColor : ICustomGeometry3D
    {
        public bool NeedsSceneColor(in Render3DContext context) => true;
    }

    /// <summary>A wall with narrow gaps stands before a cloudy sky. Clouds only where the sky shows must not change the picture.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Clouds_LookTheSame_WhenLeftOutBehindGeometry(int samples)
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");

        var previousValidation = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var sink = new CaptureSink();
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "CloudsTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            var everywhere = Render(device, samples, cloudsEverywhere: true, coverage: 0.7f);
            var whereSeen = Render(device, samples, cloudsEverywhere: false, coverage: 0.7f);
            var clear = Render(device, samples, cloudsEverywhere: false, coverage: 0f);

            output.WriteLine($"clouds change {Changed(whereSeen, clear)} values, leaving them out behind geometry {Changed(whereSeen, everywhere)}");
            Assert.True(Changed(whereSeen, clear) > Size * Size / 20, "The picture has no clouds.");
            Assert.Equal(0, Changed(whereSeen, everywhere));

            // At a quarter of the rate the sky is whole from the first frame on, and grainier at most.
            foreach (var frames in new[] { 1, 12 })
            {
                var full = Render(device, samples, cloudsEverywhere: false, coverage: 0.7f, frames);
                var quarter = Render(device, samples, cloudsEverywhere: false, coverage: 0.7f, frames, quarterRate: true);
                var difference = full.Zip(quarter, (a, b) => Math.Abs(a - b)).Average();
                output.WriteLine($"a quarter of the rate changes a value by {difference:F2} after {frames} frames");
                Assert.True(difference < 2.5, $"The quarter rate differs by {difference:F2} after {frames} frames.");
            }
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }

    private static int Changed(byte[] a, byte[] b)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 2) count++;
        return count;
    }

    private static byte[] Render(IGraphicsDevice device, int samples, bool cloudsEverywhere, float coverage, int frames = 12,
        bool quarterRate = false)
    {
        using var renderer = new ReferenceRenderer3D(device)
        {
            Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.Off
        };
        renderer.Atmosphere.CloudCoverage = coverage;
        renderer.Atmosphere.CloudQuarterRate = quarterRate;

        var pool = new MeshPool();
        var plank = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1.9f, 30f, 0.2f));
        var opaque = new GpuScene(32);
        var materials = new MaterialTable();
        var gray = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
        });
        // Planks with gaps on the right, solid on the left.
        for (var x = -8; x <= 8; x++)
        {
            var transform = Matrix4.CreateTranslation(x * (x < 0 ? 1.8f : 2.05f), 0f, 0f);
            opaque.AddInstance(in transform, in plank, gray);
        }
        using var scene = new Scene3DData
        {
            MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = new LightTable(), Textures = []
        };
        if (cloudsEverywhere) scene.CustomGeometry.Add(new ReadsSceneColor());

        var pixels = new byte[Size * Size * 4];
        var camera = new PerspectiveCamera(new Vector3(0f, 2f, 9f), new Vector2i(Size, Size))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(75f), NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(6f, 9f, 0f));
        for (var f = 0; f < frames; f++)
        {
            var commands = device.BeginFrame();
            renderer.RenderFrame(commands, scene, camera, Size, Size, 1f / 60f);
            if (f == frames - 1) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
            device.EndFrame();
        }
        return pixels;
    }
}
