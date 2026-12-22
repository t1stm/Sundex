using System.Collections.Concurrent;
using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Editor.Terrain;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorWaterGpuTests(ITestOutputHelper output)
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
    public void LakeRiverAndUnderwaterPostProcess_RenderCleanly_Msaa4And1x_ZeroSyncValidationErrors()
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
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "WaterGpuTest", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);

            // Build a flat level with:
            // 1. A 4 m deep lake centered at (0, 0) with surface at Y = 4 m (terrain at Y = 0).
            // 2. A carved river spline flowing along Z = -40 m with linked river water body.
            // 3. Light rain enabled so interactive raindrop ripples simulate on the 256x256 ripple grid.
            var level = new Level
            {
                Name = "WaterValidationTest",
                Generator = LevelGenerator.Flat,
                Seed = 2026,
                Spawn = new LevelSpawn(new Vector2(0f, 0f), -90f, 0f),
                Environment = new LevelEnvironment(
                    Season: Seasons.Summer,
                    Time: 13.5f,
                    Year: 2027,
                    Weather: WeatherMode.LightRain)
            };

            var lake = new LevelWaterBody
            {
                Name = "TestLake",
                Kind = WaterBodyKind.Lake,
                Elevation = 4.0f,
                Center = Vector2.Zero,
                HalfExtents = new Vector2(28f, 28f),
                Clarity = 6.0f,
                WaveScale = 1.0f,
                FoamThreshold = 0.5f,
                ShallowColor = new Vector3(0.10f, 0.45f, 0.48f),
                DeepColor = new Vector3(0.01f, 0.08f, 0.18f)
            };
            var riverSpline = new LevelSpline
            {
                ChannelDepth = 2f,
                Name = "TestRiver",
                Kind = SplineKind.River,
                Width = 8f,
                BlendWidth = 3f,
                Points =
                [
                    new LevelSplinePoint(new Vector3(-30f, 0f, -45f)),
                    new LevelSplinePoint(new Vector3(30f, 0f, -45f))
                ]
            };
            var river = new LevelWaterBody
            {
                Name = "TestRiverWater",
                Kind = WaterBodyKind.River,
                SplineId = riverSpline.Id,
                Elevation = -0.1f,
                FlowSpeed = 2.0f
            };
            level.Splines.Add(riverSpline);
            level.WaterBodies.Add(lake);
            level.WaterBodies.Add(river);

            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level,
                new LevelRuntimeOptions { EnableGrass = true, EnablePhysics = false });

            // Carve the riverbed into the terrain chunks.
            SplineLayers.Stamp(runtime.World, level, riverSpline);

            // Verify spawn at (0, 0) inside the 4 m deep lake triggers SpawnIssues.Underwater!
            var spawnVal = runtime.ValidateSpawn(level.Spawn);
            Assert.True(spawnVal.Issues.HasFlag(SpawnIssues.Underwater),
                $"Expected underwater spawn issue, got: {spawnVal.Issues} ({spawnVal.Summary})");

            var validationReport = LevelValidator.Validate(level, assetsRoot: null, runtime: runtime);
            Assert.Contains(validationReport.Issues, i => i.Category == "Spawn" && i.Message.Contains("underwater", StringComparison.OrdinalIgnoreCase));

            // Verify grass density is strictly zero underwater inside the lake!
            Assert.Equal(0f, runtime.World.GrassDensityAt(0f, 0f));

            var aboveCam = new PerspectiveCamera(new Vector3(0f, 10f, 24f), new Vector2i(256, 256))
            {
                Front = Vector3.Normalize(new Vector3(0f, -0.35f, -1f)),
                Up = Vector3.UnitY
            };
            aboveCam.UpdateMatrix();

            var submergedCam = new PerspectiveCamera(new Vector3(0f, 2.0f, 0f), new Vector2i(256, 256))
            {
                Front = Vector3.Normalize(new Vector3(0f, 0.1f, -1f)),
                Up = Vector3.UnitY
            };
            submergedCam.UpdateMatrix();

            var abovePixels = new byte[256 * 256 * 4];
            var underwaterPixels = new byte[256 * 256 * 4];

            // Test BOTH 4x MSAA (default) and 1x single-sample paths for OpaqueColorSnapshot + DepthCopy + CustomPostProcess!
            foreach (var samples in new[] { 4, 1 })
            {
                renderer.Samples = samples;

                // 1. Above-water render (3 frames, with a dynamic wading interactor creating wakes)
                for (var f = 0; f < 3; f++)
                {
                    runtime.World.WindField?.ClearInteractors();
                    runtime.World.WindField?.AddInteractor(new Vector3(f * 0.5f, 4.0f, 0f), 0.8f, new Vector3(2f, 0f, 0f), 1.2f);
                    runtime.Update(1f / 60f);
                    runtime.PrepareFrame(aboveCam.Position);
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, runtime.Scene, aboveCam, 256, 256, 1f / 60f);
                    if (f == 2) device.ReadPixels(new Box2i(0, 0, 256, 256), abovePixels);
                    device.EndFrame();
                }

                var gpuWater = runtime.World.GpuWater;
                Assert.NotNull(gpuWater);
                Assert.True(gpuWater.HasWater);
                Assert.Equal(2, gpuWater.LastStats.ActiveBodies);
                Assert.True(gpuWater.LastStats.TriangleCount > 100);
                Assert.False(gpuWater.IsCameraUnderwater);

                // The copies of the scene that water reads are only made with water in view.
                bool InView(Vector3 front)
                {
                    var camera = new PerspectiveCamera(new Vector3(0f, 10f, 34f), new Vector2i(256, 256)) { Front = front, Up = Vector3.UnitY };
                    camera.UpdateMatrix();
                    var context = new Render3DContext
                    {
                        Camera = camera, Scene = runtime.Scene, View = Matrix4.Identity, ViewProjection = camera.GetVPMatrix(),
                        PrevViewProjection = Matrix4.Identity, ScreenProj = Vector4.One, CascadeViewProjections = default,
                        Time = 0f, DeltaTime = 0f, FrameIndex = 0, Samples = samples
                    };
                    return gpuWater.NeedsSceneColor(in context);
                }
                Assert.True(InView(-Vector3.UnitZ));
                Assert.False(InView(Vector3.UnitZ));

                // 2. Submerged underwater render (2 frames — verify frame-0 activation!)
                for (var f = 0; f < 2; f++)
                {
                    runtime.Update(1f / 60f);
                    runtime.PrepareFrame(submergedCam.Position);
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, runtime.Scene, submergedCam, 256, 256, 1f / 60f);
                    if (f == 1) device.ReadPixels(new Box2i(0, 0, 256, 256), underwaterPixels);
                    device.EndFrame();
                }

                Assert.True(gpuWater.IsCameraUnderwater);
                Assert.True(gpuWater.DrawsPostProcess);
                Assert.InRange(gpuWater.LastStats.CameraSubmergeDepth, 1.9f, 2.1f);

                // Verify the submerged frame is visually distinct and bluish-teal (B > R on average).
                long sumR = 0, sumG = 0, sumB = 0;
                for (var i = 0; i < underwaterPixels.Length; i += 4)
                {
                    sumR += underwaterPixels[i];
                    sumG += underwaterPixels[i + 1];
                    sumB += underwaterPixels[i + 2];
                }
                var pxCount = 256 * 256;
                var avgR = (float)sumR / pxCount;
                var avgG = (float)sumG / pxCount;
                var avgB = (float)sumB / pxCount;
                output.WriteLine($"Samples={samples}x underwater avg RGB=({avgR:F1}, {avgG:F1}, {avgB:F1})");
                Assert.True(avgB > avgR, $"Expected underwater post-process to absorb red relative to blue (Samples={samples}x), got RGB=({avgR:F1}, {avgG:F1}, {avgB:F1}).");
            }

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
