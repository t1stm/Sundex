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
public class Render3DVolumetricFogGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>Over 8 frames every corner of a cell gets its turn, or part of each cell would never see the sun.</summary>
    [Fact]
    public void Jitter_VisitsEveryCorner()
    {
        var corners = Enumerable.Range(40, 8).Select(ReferenceRenderer3D.FogJitter).ToHashSet();
        Assert.Equal(8, corners.Count);
        Assert.All(corners, c => Assert.True(c.X is 0.25f or 0.75f && c.Y is 0.25f or 0.75f && c.Z is 0.25f or 0.75f));
    }

    /// <summary>A pipeline ignores a constant that its shader doesn't have, which would leave its light out of the fog.</summary>
    [Theory]
    [InlineData("LampShadows")]
    [InlineData("LampRays")]
    [InlineData("SkyRays")]
    public void Shader_KnowsTheConstants(string constant) =>
        Assert.Contains(Render3DShaders.LoadOwned("volumetric_fog").Bundle.Reflection.Constants, c => c.Name == constant);

    /// <summary>
    ///     At night a lamp shines sideways through the fog against a wall: its beam shows before the wall, against the sky, and
    ///     not behind it.
    /// </summary>
    [Theory]
    [InlineData(1, RtGiQuality.Off)]
    [InlineData(4, RtGiQuality.Off)]
    [InlineData(4, RtGiQuality.FinalGatherHalfRes)]
    public void LampBeam_EndsAtAWall(int samples, RtGiQuality quality)
    {
        WithFog(samples, quality, (device, renderer) =>
        {
            var pool = new MeshPool();
            var wall = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(0.4f, 6f, 6f));
            var opaque = new GpuScene(4);
            var materials = new MaterialTable();
            var gray = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var wallAt = Matrix4.CreateTranslation(0f, 0f, -10f);
            opaque.AddInstance(in wallAt, in wall, gray);
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            lights.AddSpotLight(new Vector3(-6f, 0f, -10f), Vector3.UnitX, 14f, Vector3.One, 1500f, 8f, 12f);
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(-Vector3.UnitZ);

            byte[] Render(float lampStrength)
            {
                renderer.Atmosphere.FogLampStrength = lampStrength;
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < 8; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 7) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                return pixels;
            }
            // The mean green of the 5x5 pixels around a point on the beam's axis.
            double AxisAt(byte[] pixels, float x)
            {
                var clip = new Vector4(x, 0f, -10f, 1f) * camera.GetVPMatrix();
                var px = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
                var sum = 0;
                for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                    sum += pixels[((Size / 2 + dy) * Size + px + dx) * 4 + 1];
                return sum / 25.0;
            }

            var dark = Render(0f);
            var lit = Render(20f);
            var before = AxisAt(lit, -3f) - AxisAt(dark, -3f);
            var behind = AxisAt(lit, 3f) - AxisAt(dark, 3f);
            output.WriteLine($"beam before the wall: +{before:F1}, behind it: +{behind:F1}");
            Assert.True(before > 8, "The lamp doesn't light the fog.");
            Assert.True(behind < 2, "The beam passes through the wall.");
        });
    }

    /// <summary>
    ///     A traced lamp that is smaller than the fog's cells are deep keeps glowing while the camera walks away from it. Without
    ///     history no earlier frame can cover up one that misses the lamp.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SmallTracedLamp_NeverBlinks(bool history)
    {
        WithFog(1, RtGiQuality.FinalGatherHalfRes, (device, renderer) =>
        {
            const float lampRadius = 0.8f;
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            lights.AddPointLight(Vector3.Zero, lampRadius, Vector3.One, 300f);
            using var scene = new Scene3DData
            {
                MeshPool = new MeshPool(), OpaqueScene = new GpuScene(1), TransparentScene = new GpuScene(1),
                Materials = new MaterialTable(), Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            var pixels = new byte[Size * Size * 4];

            // The mean green of the 5x5 pixels at the lamp, for each frame of the walk.
            double[] Walk(float lampStrength)
            {
                renderer.Atmosphere.FogLampStrength = lampStrength;
                const int settle = 8, steps = 160;
                var greens = new double[steps + 1];
                for (var f = -settle; f <= steps; f++)
                {
                    camera.Position = new Vector3(0f, 0f, 20f + 8f * Math.Max(f, 0) / steps);
                    camera.LookAt(Vector3.Zero);
                    if (!history) renderer.ResetTemporalHistory();
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f >= 0) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                    if (f < 0) continue;
                    var sum = 0;
                    for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                        sum += pixels[((Size / 2 + dy) * Size + Size / 2 + dx) * 4 + 1];
                    greens[f] = sum / 25.0;
                }
                return greens;
            }

            var dark = Walk(0f);
            var lit = Walk(20f);
            var glow = lit.Zip(dark, (a, b) => a - b).ToArray();
            output.WriteLine(string.Join(' ', glow.Select(g => g.ToString("F0"))));
            Assert.True(glow.Min() > 8, $"The lamp blinks out: +{glow.Min():F1} at its darkest, +{glow.Max():F1} at its brightest.");
        });
    }

    /// <summary>An all-sky screen tile still clusters lights up to the fog reach so lamp beams don't clip at tile edges.</summary>
    [Theory]
    [InlineData(RtGiQuality.Off)]
    [InlineData(RtGiQuality.FinalGatherHalfRes)]
    public void LampBeam_ShowsAgainstAllSky(RtGiQuality quality)
    {
        WithFog(1, quality, (device, renderer) =>
        {
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            lights.AddSpotLight(new Vector3(-4f, 0f, -10f), Vector3.UnitX, 14f, Vector3.One, 1500f, 12f, 20f);
            using var scene = new Scene3DData
            {
                MeshPool = new MeshPool(), OpaqueScene = new GpuScene(1), TransparentScene = new GpuScene(1),
                Materials = new MaterialTable(), Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(-Vector3.UnitZ);

            double RenderCenter(float lampStrength)
            {
                renderer.Atmosphere.FogLampStrength = lampStrength;
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < 6; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 5) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                var sum = 0;
                for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                    sum += pixels[((Size / 2 + dy) * Size + Size / 2 + dx) * 4 + 1];
                return sum / 25.0;
            }

            var dark = RenderCenter(0f);
            var lit = RenderCenter(20f);
            output.WriteLine($"all-sky beam: {dark:F1} -> {lit:F1}");
            Assert.True(lit - dark > 8, "The lamp beam is culled on an all-sky tile.");
        });
    }

    /// <summary>By day a room without windows stays dark in dense haze: the sky lights the air outside only.</summary>
    [Theory]
    [InlineData(RtGiQuality.CacheOnly)]
    [InlineData(RtGiQuality.FinalGatherHalfRes)]
    public void ClosedRoom_HasNoSkyInItsAir(RtGiQuality quality)
    {
        WithFog(1, quality, (device, renderer) =>
        {
            var pool = new MeshPool();
            var slab = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(12f, 0.5f, 12f));
            var opaque = new GpuScene(6);
            var materials = new MaterialTable();
            var gray = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            Matrix4[] turns =
            [
                Matrix4.Identity, Matrix4.CreateRotationX(MathF.PI), Matrix4.CreateRotationX(MathF.PI / 2f),
                Matrix4.CreateRotationX(-MathF.PI / 2f), Matrix4.CreateRotationZ(MathF.PI / 2f), Matrix4.CreateRotationZ(-MathF.PI / 2f)
            ];
            foreach (var turn in turns)
            {
                var at = Matrix4.CreateTranslation(0f, 5.5f, 0f) * turn;
                opaque.AddInstance(in at, in slab, gray);
            }
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials,
                Lights = new LightTable { AmbientIntensity = 0f }, Textures = []
            };
            var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Size, Size)) { NearPlane = 0.1f };
            camera.LookAt(-Vector3.UnitZ);
            var pixels = new byte[Size * Size * 4];
            double Middle()
            {
                for (var f = 0; f < 8; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == 7) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                var sum = 0L;
                for (var y = Size / 4; y < Size * 3 / 4; y++)
                for (var x = Size / 4; x < Size * 3 / 4; x++) sum += pixels[(y * Size + x) * 4 + 1];
                return sum / (Size * Size / 4.0);
            }

            var closed = Middle();
            renderer.RtGiQuality = RtGiQuality.Off;
            var untraced = Middle();
            output.WriteLine($"with rays {closed:F1}, without {untraced:F1}");
            Assert.True(untraced > 20, "The haze has no light to lose, so this shows nothing.");
            Assert.True(closed < 3, "The sky lights the air in a closed room.");
        });
    }

    /// <summary>Runs something with a renderer that draws dense fog, and fails if the validation layers find anything.</summary>
    private void WithFog(int samples, RtGiQuality quality, Action<IGraphicsDevice, ReferenceRenderer3D> body)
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
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "VolumetricFogTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = quality
            };
            Assert.SkipUnless(quality == RtGiQuality.Off || renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.CloudCoverage = 0f;
            renderer.Atmosphere.HazeDensity = 0.02f;
            renderer.Atmosphere.VolumetricFog = FogVolume.Fine;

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
