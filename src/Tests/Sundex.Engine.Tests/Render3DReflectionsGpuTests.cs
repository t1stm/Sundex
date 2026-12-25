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
public class Render3DReflectionsGpuTests(ITestOutputHelper output)
{
    private const int Size = 128;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>A pane in front of the camera shows a glowing box that is behind the camera, and shows it only where a mirror would.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void SmoothSurfaces_ReflectWhatIsBehindTheCamera(int samples, bool glass)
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
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "ReflectionsTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.FinalGatherFullRes
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var pane = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(10f, 10f, 0.2f));
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1.5f, 1.5f, 1.5f));
            var materials = new MaterialTable();
            var smooth = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, glass ? 0.2f : 1f),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.05f),
                MetallicFactor = glass ? 0f : 1f
            });
            var glowing = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), EmissiveAndRoughness = new Vector4(10f, 0f, 0f, 1f)
            });
            var black = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var (opaque, transparent) = (new GpuScene(3), new GpuScene(1));
            var paneTransform = Matrix4.CreateTranslation(0f, 0f, -0.1f);
            var wallTransform = Matrix4.CreateTranslation(0f, 0f, -1f);
            var boxTransform = Matrix4.CreateTranslation(0f, 0f, 6f);
            (glass ? transparent : opaque).AddInstance(in paneTransform, in pane, smooth);
            opaque.AddInstance(in boxTransform, in box, glowing);
            opaque.AddInstance(in wallTransform, in pane, black);
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = transparent, Materials = materials,
                Lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f }, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 0f, 4f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(Vector3.Zero);

            var (offCenter, _) = Render(reflections: false);
            var (center, corner) = Render(reflections: true);
            output.WriteLine($"center {offCenter:F0} -> {center:F0}, corner {corner:F0}");
            Assert.True(center > offCenter + 60, "The pane doesn't reflect the box.");
            Assert.True(corner < center * 0.5, "The pane reflects the box where a mirror wouldn't.");
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
            return;

            (double Center, double Corner) Render(bool reflections)
            {
                renderer.RtReflections = reflections;
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < 5; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 4) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                return (Red(Size / 2), Red(Size / 8));

                double Red(int at)
                {
                    var sum = 0;
                    for (var y = at - 2; y < at + 2; y++)
                    for (var x = at - 2; x < at + 2; x++)
                        sum += pixels[(y * Size + x) * 4];
                    return sum / 16.0;
                }
            }
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
