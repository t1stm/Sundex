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
using Sundex.Engine.Renderer.Shaders;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DScreenSpaceLightGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>The descriptors this shader gets by number, next to those of the modules it imports.</summary>
    [Fact]
    public void Shader_HasItsBindings()
    {
        var reflection = Render3DShaders.LoadOwned("ssgi").Bundle.Reflection;
        Assert.True(reflection.TryGetBinding(10, out var info));
        Assert.Equal((ShaderBindingType.UniformBuffer, 64), (info.Type, info.BlockSize));
        for (var binding = 11; binding <= 14; binding++)
        {
            Assert.True(reflection.TryGetBinding(binding, out var texture));
            Assert.Equal(ShaderBindingType.Texture, texture.Type);
        }
        Assert.True(reflection.TryGetBinding(15, out var output));
        Assert.Equal(ShaderBindingType.StorageImage, output.Type);
    }

    /// <summary>
    ///     A lamp lights a red wall and nothing else. With screen-space light the floor in front of the wall turns red, and the
    ///     light that bounces on from there settles instead of adding up from frame to frame.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void LitWall_LightsTheFloor_AndSettles(int samples)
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
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "ScreenSpaceLightTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.Off, AmbientOcclusion = true
            };
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(12f, 0.4f, 12f));
            var wall = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(0.4f, 3f, 12f));
            var opaque = new GpuScene(4);
            var materials = new MaterialTable();
            var gray = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var red = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.8f, 0.05f, 0.05f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var floorAt = Matrix4.CreateTranslation(0f, -0.2f, 0f);
            opaque.AddInstance(in floorAt, in floor, gray);
            var wallAt = Matrix4.CreateTranslation(-0.2f, 1.5f, 0f);
            opaque.AddInstance(in wallAt, in wall, red);
            var lights = new LightTable { SunIntensity = 0f, AmbientSky = new Vector3(0.5f), AmbientGround = new Vector3(0.5f), AmbientIntensity = 0.1f };
            lights.AddSpotLight(new Vector3(4f, 1.5f, 0f), -Vector3.UnitX, 12f, Vector3.One, 1500f, 8f, 12f);
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(3f, 3f, 4f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(Vector3.Zero);

            // The mean red and green of the floor by the wall.
            (double Red, double Green) Render(int frames)
            {
                var pixels = new byte[Size * Size * 4];
                for (var f = 1; f <= frames; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == frames) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                var clip = new Vector4(0.4f, 0f, 0f, 1f) * camera.GetVPMatrix();
                var px = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
                var py = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
                var (red, green) = (0, 0);
                for (var dy = -3; dy <= 3; dy++)
                for (var dx = -3; dx <= 3; dx++)
                {
                    red += pixels[((py + dy) * Size + px + dx) * 4];
                    green += pixels[((py + dy) * Size + px + dx) * 4 + 1];
                }
                return (red / 49.0, green / 49.0);
            }

            var off = Render(3);
            renderer.ScreenSpaceGi = true;
            var on = Render(120);
            var later = Render(240);
            output.WriteLine($"red {off.Red:F1} -> {on.Red:F1} -> {later.Red:F1}, green {off.Green:F1} -> {on.Green:F1} -> {later.Green:F1}");
            Assert.True(on.Red - on.Green > off.Red - off.Green + 10, "The wall's light doesn't reach the floor.");
            Assert.Equal(on.Red, later.Red, 3.0);
            Assert.Equal(on.Green, later.Green, 3.0);
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
