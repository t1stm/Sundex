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
        WithRenderer(samples, (device, renderer) =>
        {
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
                return (Mean(pixels, Size / 2, 0), Mean(pixels, Size / 8, 0));
            }
        });
    }

    /// <summary>
    ///     A mirror shows a wall lit by every lamp that reaches it: two equal lamps are as bright as one of twice the
    ///     intensity, and a lamp behind a wall doesn't hide a weaker one that isn't.
    /// </summary>
    [Fact]
    public void Mirror_ShowsTheLightOfSeveralLamps()
    {
        WithRenderer(1, (device, renderer) =>
        {
            renderer.RtReflections = true;
            // Both lamps are 2 m in front of the wall behind the camera, whose middle the mirror's middle shows.
            var (left, right) = (new Vector3(-1.5f, 0f, 6f), new Vector3(1.5f, 0f, 6f));

            (double Red, double Green) Render(bool blocked, params ReadOnlySpan<(Vector3 At, Vector3 Color)> lamps)
            {
                var pool = new MeshPool();
                var pane = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(10f, 10f, 0.2f));
                var blocker = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 6f, 0.2f));
                var materials = new MaterialTable();
                var mirror = materials.Add(new MaterialRecord
                {
                    BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.05f), MetallicFactor = 1f
                });
                var white = materials.Add(new MaterialRecord
                {
                    BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
                });
                var opaque = new GpuScene(3);
                var mirrorAt = Matrix4.CreateTranslation(0f, 0f, -0.1f);
                var wallAt = Matrix4.CreateTranslation(0f, 0f, 8.1f);
                var blockerAt = Matrix4.CreateTranslation(-0.75f, 0f, 7f);
                opaque.AddInstance(in mirrorAt, in pane, mirror);
                opaque.AddInstance(in wallAt, in pane, white);
                if (blocked) opaque.AddInstance(in blockerAt, in blocker, white);
                var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
                foreach (var (at, color) in lamps) lights.AddPointLight(at, 12f, color, 15f);
                using var scene = new Scene3DData
                {
                    MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
                };
                var camera = new PerspectiveCamera(new Vector3(0f, 0f, 4f), new Vector2i(Size, Size))
                {
                    FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
                };
                camera.LookAt(Vector3.Zero);
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < 8; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 7) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                return (Mean(pixels, Size / 2, 0), Mean(pixels, Size / 2, 1));
            }

            var one = Render(false, (left, Vector3.One));
            var two = Render(false, (left, Vector3.One), (right, Vector3.One));
            var twice = Render(false, (left, 2f * Vector3.One));
            var colors = Render(false, (left, 1.1f * Vector3.UnitX), (right, Vector3.UnitY));
            var visible = Render(true, (right, Vector3.One));
            var hidden = Render(true, (left, 3f * Vector3.One));
            var both = Render(true, (left, 3f * Vector3.One), (right, Vector3.One));
            output.WriteLine($"one {one}, two {two}, twice {twice}, colors {colors}, visible {visible}, hidden {hidden}, both {both}");
            Assert.True(two.Green > one.Green + 10, "The mirror shows the light of one lamp only.");
            Assert.Equal(twice.Green, two.Green, 6.0);
            Assert.True(colors is { Red: > 20, Green: > 20 }, "The mirror shows the color of one lamp only.");
            Assert.True(hidden.Green < visible.Green * 0.7, "Nothing hides the stronger lamp, so this shows nothing.");
            Assert.True(both.Green > visible.Green - 6, "A lamp behind a wall hides the one that isn't.");
        });
    }

    // The mean of a color channel over the 4x4 pixels around a place on the diagonal.
    private static double Mean(byte[] pixels, int at, int channel)
    {
        var sum = 0;
        for (var y = at - 2; y < at + 2; y++)
        for (var x = at - 2; x < at + 2; x++)
            sum += pixels[(y * Size + x) * 4 + channel];
        return sum / 16.0;
    }

    /// <summary>Runs something with a renderer that traces rays, and fails if the validation layers find anything.</summary>
    private static void WithRenderer(int samples, Action<IGraphicsDevice, ReferenceRenderer3D> body)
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

            body(device, renderer);
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
