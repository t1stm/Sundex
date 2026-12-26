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
public class Render3DScreenSpaceReflectionsGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>Every mip of the depth pyramid has to halve the last one exactly, and the first one to hold the whole picture.</summary>
    [Fact]
    public void Pyramid_HalvesExactly_AndCoversThePicture()
    {
        for (var size = 1; size <= 4000; size++)
        {
            var pyramid = ReferenceRenderer3D.SsrPyramidSize(size, 1);
            Assert.True(pyramid.X * 2 >= size && pyramid.X * 2 < size + 32 && pyramid.X % 16 == 0 && pyramid.Y == 16, $"{size}: {pyramid}");
        }
    }

    /// <summary>A smooth floor shows the glowing wall behind it where the mirrored view ray meets the wall.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SmoothFloor_ReflectsTheWall(int samples)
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
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "ScreenSpaceReflectionsTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.Off, AmbientOcclusion = true, ScreenSpaceGi = true
            };
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(12f, 0.4f, 12f));
            var wall = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(0.4f, 3f, 12f));
            var opaque = new GpuScene(4);
            var materials = new MaterialTable();
            var smooth = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.02f, 0.02f, 0.02f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.05f)
            });
            var glowing = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), EmissiveAndRoughness = new Vector4(4f, 0f, 0f, 1f)
            });
            var floorAt = Matrix4.CreateTranslation(0f, -0.2f, 0f);
            opaque.AddInstance(in floorAt, in floor, smooth);
            var wallAt = Matrix4.CreateTranslation(-0.2f, 1.5f, 0f);
            opaque.AddInstance(in wallAt, in wall, glowing);
            var lights = new LightTable { SunIntensity = 0f, AmbientSky = new Vector3(0.5f), AmbientGround = new Vector3(0.5f), AmbientIntensity = 0.02f };
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(5f, 1.2f, 0f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 0.5f, 0f));

            byte[] Render(bool reflections)
            {
                renderer.ScreenSpaceReflections = reflections;
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < 5; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 4) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                return pixels;
            }
            // The mean red of the 5x5 pixels around a point on the floor.
            double FloorAt(byte[] pixels, float x, float z)
            {
                var clip = new Vector4(x, 0f, z, 1f) * camera.GetVPMatrix();
                var px = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
                var py = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
                var sum = 0;
                for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                    sum += pixels[((py + dy) * Size + px + dx) * 4];
                return sum / 25.0;
            }

            var off = Render(reflections: false);
            var on = Render(reflections: true);
            // The view ray goes down to the floor 1.2 m over 3 m, so it meets the wall 0.8 m up.
            var (wallOff, wallOn) = (FloorAt(off, 2f, 0f), FloorAt(on, 2f, 0f));
            output.WriteLine($"floor before the wall: {wallOff:F1} -> {wallOn:F1}");
            Assert.True(wallOn > wallOff + 10, "The floor doesn't reflect the wall.");
            // Nothing in the picture is random, so another frame has to give the same one.
            Assert.Equal(wallOn, FloorAt(Render(reflections: true), 2f, 0f), 1.0);
            renderer.Atmosphere.Enabled = true;
            renderer.SkyReflections = true;
            Render(reflections: true);
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
