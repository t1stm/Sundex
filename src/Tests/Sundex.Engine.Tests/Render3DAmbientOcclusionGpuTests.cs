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
public class Render3DAmbientOcclusionGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>A pipeline ignores a constant that its shader doesn't have, which would leave the bent normals black.</summary>
    [Theory]
    [InlineData("gtao_main")]
    [InlineData("gtao_denoise")]
    public void Shaders_KnowBentNormals(string shader) =>
        Assert.Contains(Render3DShaders.LoadOwned(shader).Bundle.Reflection.Constants, c => c.Name == "BentNormals");

    /// <summary>
    ///     A floor meets a wall on its left. Ambient light is redder on the sun's side, so with bent normals the floor by the
    ///     wall is redder with the sun on the right, where it is open, than with the sun behind the wall. It has to be so from
    ///     either side, since the bent normals come in the camera's space. The floor in the open stays as it was.
    /// </summary>
    [Theory]
    [InlineData(1, 4f)]
    [InlineData(1, -4f)]
    [InlineData(4, 4f)]
    public void FloorByAWall_TakesTheLightOfItsOpenSide(int samples, float cameraZ)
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
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "BentNormalsTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.Off, AmbientOcclusion = true,
                // Far enough to find most of the wall, whose tint on the floor is otherwise too faint for 8 bits.
                AmbientOcclusionRadius = 2f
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
            var floorAt = Matrix4.CreateTranslation(0f, -0.2f, 0f);
            opaque.AddInstance(in floorAt, in floor, gray);
            var wallAt = Matrix4.CreateTranslation(-0.2f, 1.5f, 0f);
            opaque.AddInstance(in wallAt, in wall, gray);
            var lights = new LightTable { SunIntensity = 0f, AmbientSky = new Vector3(0.5f), AmbientGround = new Vector3(0.5f), AmbientIntensity = 0.6f };
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(3f, 3f, cameraZ), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(Vector3.Zero);

            // How red the floor is by the wall and in the open, as red over blue.
            (double Corner, double Open) Render(bool bentNormals, float sunX)
            {
                renderer.BentNormals = bentNormals;
                lights.SunDirection = new Vector3(-sunX, -1f, 0f).Normalized();
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < 3; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 2) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                return (Redness(pixels, 0.12f), Redness(pixels, 1.5f));
            }
            double Redness(byte[] pixels, float x)
            {
                var clip = new Vector4(x, 0f, 0f, 1f) * camera.GetVPMatrix();
                var px = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
                var py = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
                var (red, blue) = (0, 0);
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    red += pixels[((py + dy) * Size + px + dx) * 4];
                    blue += pixels[((py + dy) * Size + px + dx) * 4 + 2];
                }
                Assert.True(blue > 9 * 20, "The floor isn't lit.");
                return red / (double)blue;
            }

            var plainRight = Render(bentNormals: false, sunX: 1f);
            var plainLeft = Render(bentNormals: false, sunX: -1f);
            var bentRight = Render(bentNormals: true, sunX: 1f);
            var bentLeft = Render(bentNormals: true, sunX: -1f);
            output.WriteLine($"by the wall: {plainRight.Corner:F3} / {plainLeft.Corner:F3} -> {bentRight.Corner:F3} / {bentLeft.Corner:F3}");
            output.WriteLine($"in the open: {plainRight.Open:F3} -> {bentRight.Open:F3}");
            Assert.Equal(plainRight.Corner, plainLeft.Corner, 0.01);
            Assert.True(bentRight.Corner > bentLeft.Corner + 0.02, "The bent normals don't point away from the wall.");
            Assert.Equal(plainRight.Open, bentRight.Open, 0.01);
            Assert.Equal(plainLeft.Open, bentLeft.Open, 0.01);
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
