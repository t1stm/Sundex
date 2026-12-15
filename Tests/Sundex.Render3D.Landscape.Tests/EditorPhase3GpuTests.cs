using System.Collections.Concurrent;
using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Editor.Gizmos;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorPhase3GpuTests(ITestOutputHelper output)
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [Fact]
    public void LevelWith32PointLights_AndSpotLights_AndVolumes_RendersCleanly_InLevelRuntimeAndEditorOverlay()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();
        try
        {
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "Phase3LightsTest", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);

            // Build a flat midnight level with 32 placed point lights + 2 spot lights + volumes of multiple kinds.
            var level = new Level
            {
                Name = "LanternPlaza",
                Generator = LevelGenerator.Flat,
                Seed = 1337,
                Spawn = new LevelSpawn(Vector2.Zero, -90f, 0f),
                Environment = new LevelEnvironment(
                    Season: Seasons.Summer,
                    Time: 0.5f, // Midnight so nightOnly lights are active
                    Year: 2027,
                    Weather: WeatherMode.Clear,
                    DayLengthMinutes: 0f,
                    WindDirectionDeg: 90f,
                    WindStrength: 1.2f,
                    HazeDensity: 0.0004f,
                    HazeHeightFalloff: 0.02f,
                    CloudCoverage: 0.35f,
                    Tonemapper: Tonemapper.AgX)
            };

            // Place 32 point lights in a 4x8 grid in front of the camera.
            for (var row = 0; row < 4; row++)
            for (var col = 0; col < 8; col++)
            {
                var idx = row * 8 + col;
                var kelvin = 1900f + (idx % 4) * 1400f;
                level.Lights.Add(new LevelLight
                {
                    Name = $"PointLight_{idx:D2}",
                    Type = LevelLightType.Point,
                    Position = new Vector3((col - 3.5f) * 4.5f, 2.2f, -6f - row * 5.0f),
                    Color = LevelLight.KelvinToLinearRgb(kelvin),
                    Intensity = 220f,
                    Radius = 14f,
                    NightOnly = (idx & 1) == 0
                });
            }

            // Plus 2 downward-aimed spot lights.
            level.Lights.Add(new LevelLight
            {
                Name = "Spot_Left",
                Type = LevelLightType.Spot,
                Position = new Vector3(-5f, 6f, -10f),
                Rotation = new Vector3(15f, 0f, 0f),
                Color = LevelLight.KelvinToLinearRgb(LevelLight.DaylightKelvin),
                Intensity = 400f,
                Radius = 22f,
                InnerConeDegrees = 20f,
                OuterConeDegrees = 35f
            });
            level.Lights.Add(new LevelLight
            {
                Name = "Spot_Right",
                Type = LevelLightType.Spot,
                Position = new Vector3(5f, 6f, -10f),
                Rotation = new Vector3(-10f, 0f, 0f),
                Color = LevelLight.KelvinToLinearRgb(LevelLight.SodiumKelvin),
                Intensity = 400f,
                Radius = 22f,
                InnerConeDegrees = 18f,
                OuterConeDegrees = 32f
            });

            // Volumes: Trigger, Blocker, Audio, Fog, VegetationExclusion.
            var fogVol = new LevelVolume
            {
                Name = "PlazaMist",
                Kind = LevelVolumeKind.Fog,
                Shape = LevelVolumeShape.Box,
                Position = new Vector3(0f, 4f, -14f),
                Extents = new Vector3(12f, 5f, 12f)
            };
            var blockerVol = new LevelVolume
            {
                Name = "BoundaryWall",
                Kind = LevelVolumeKind.Blocker,
                Shape = LevelVolumeShape.Box,
                Position = new Vector3(0f, 2f, -30f),
                Extents = new Vector3(20f, 4f, 1f)
            };
            var exclVol = new LevelVolume
            {
                Name = "PlazaClearing",
                Kind = LevelVolumeKind.VegetationExclusion,
                Shape = LevelVolumeShape.Box,
                Position = new Vector3(0f, 0f, -14f),
                Extents = new Vector3(22f, 3f, 14f)
            };
            level.Volumes.Add(fogVol);
            level.Volumes.Add(blockerVol);
            level.Volumes.Add(exclVol);

            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level,
                new LevelRuntimeOptions { EnableGrass = false, EnablePhysics = true });

            // Verify all 34 lights (32 point + 2 spot) are live in LightTable at midnight.
            Assert.Equal(34, runtime.Scene.Lights.Count);
            Assert.Equal(Tonemapper.AgX, renderer.Tonemapper);
            Assert.True(runtime.Level.IsVegetationExcluded(0f, -14f));
            Assert.True(runtime.ValidateSpawn(level.Spawn).IsValid);

            var foundVols = new List<LevelVolume>();
            runtime.QueryVolumesContaining(new Vector3(0f, 3f, -14f), foundVols, LevelVolumeKind.Fog);
            Assert.Single(foundVols);

            var camera = new PerspectiveCamera(new Vector3(0f, 8f, 6f), new Vector2i(256, 256))
            {
                Front = Vector3.Normalize(new Vector3(0f, -0.35f, -1f)),
                Up = Vector3.UnitY
            };
            camera.UpdateMatrix();
            var pixels = new byte[256 * 256 * 4];

            // Pass 1: Pure LevelRuntime clustered lighting render (4 frames), reading back the last frame.
            for (var f = 0; f < 4; f++)
            {
                runtime.Update(1f / 60f);
                runtime.PrepareFrame(camera.Position);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, runtime.Scene, camera, 256, 256, 1f / 60f);
                if (f == 3) device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }

            // Read back pixels to verify clustered point lights illuminated the midnight flat ground.
            var litPixels = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] > 10 || pixels[i + 1] > 10 || pixels[i + 2] > 10)
                    litPixels++;
            }
            output.WriteLine($"Midnight 32-light plaza lit pixels: {litPixels} / {256 * 256}");
            Assert.True(litPixels > 500, $"Expected clustered lights to illuminate ground, got only {litPixels} non-dark pixels.");

            // Pass 2: Editor overlay pass (DebugDraw3D with light spheres, spot cones, volume wireframes & resize handles).
            using var debug = new DebugDraw3D();
            runtime.Scene.CustomGeometry.Add(debug);
            var gizmoView = new GizmoView(camera.Position, Vector3.Normalize(camera.Front),
                Vector3.UnitX, Vector3.UnitY, camera.FieldOfViewY, 256f);
            var volResize = new VolumeResizeGizmo();

            debug.Clear();
            foreach (var l in level.Lights)
                debug.WireSphere(l.Position, 0.3f, new Vector4(1f, 0.85f, 0.4f, 1f), DebugDepth.OnTop);
            debug.WireBox(fogVol.BuildWorldMatrix(), -fogVol.Extents, fogVol.Extents, new Vector4(0.45f, 0.85f, 0.95f, 0.9f));
            debug.SolidBox(fogVol.BuildWorldMatrix(), -fogVol.Extents, fogVol.Extents, new Vector4(0.45f, 0.85f, 0.95f, 0.12f));
            volResize.Draw(debug, gizmoView, fogVol);

            for (var f = 0; f < 2; f++)
            {
                runtime.Update(1f / 60f);
                runtime.PrepareFrame(camera.Position);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, runtime.Scene, camera, 256, 256, 1f / 60f);
                device.EndFrame();
            }
            runtime.Scene.CustomGeometry.Remove(debug);

            // Switch to noon and confirm all 16 nightOnly lights turn off automatically!
            level.Environment = level.Environment with { Time = 12.0f };
            runtime.ApplyEnvironment();
            Assert.Equal(18, runtime.Scene.Lights.Count); // 16 non-nightOnly point lights + 2 spot lights

            var validationErrors = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RenderMessage())
                .ToList();
            foreach (var err in validationErrors) output.WriteLine("VALIDATION: " + err);
            Assert.Empty(validationErrors);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
        }
    }
}
