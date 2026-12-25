using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void ExposureTarget_OpensFurtherOnlyInDeepShade()
    {
        // Outdoors, a bit brighter or darker than noon, only the common share counts.
        Assert.Equal(-0.45f, ReferenceRenderer3D.ExposureTarget(1f, 0.45f, 0.9f), 4);
        Assert.Equal(0.9f, ReferenceRenderer3D.ExposureTarget(-2f, 0.45f, 0.9f), 4);
        // A room 7 EV darker gets the higher share of what is below deep shade.
        Assert.Equal(0.45f * 7f + 0.45f * 4.5f, ReferenceRenderer3D.ExposureTarget(-7f, 0.45f, 0.9f), 4);
        // At night there is no higher share.
        Assert.Equal(0.45f * 7f, ReferenceRenderer3D.ExposureTarget(-7f, 0.45f, 0f), 4);
    }

    [Fact]
    public void ReferenceRenderer3D_Renders_PBR_Shadows_Sky_Bloom_Velocity_WithZeroValidationErrors()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "Render3DGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
            using var renderer = new ReferenceRenderer3D(device);

            var camera = new PerspectiveCamera(new Vector3(0f, 3.2f, 11.5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 2.2f, 0f));

            var pixels = new byte[256 * 256 * 4];
            for (var f = 0; f < 4; f++)
            {
                camera.Position += new Vector3(0.05f * f, 0f, 0f);
                camera.LookAt(new Vector3(0f, 2.2f, 0f));
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 3)
                    device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }

            // Verify image has varied non-black pixels (lit geometry + sky + shadows)
            var uniqueColors = new HashSet<uint>();
            for (var i = 0; i < pixels.Length; i += 4)
            {
                uint packed = (uint)(pixels[i] | (pixels[i + 1] << 8) | (pixels[i + 2] << 16) | (pixels[i + 3] << 24));
                uniqueColors.Add(packed);
            }
            Assert.True(uniqueColors.Count > 50, $"Expected rich 3D rendered image, got only {uniqueColors.Count} unique colors.");
            Assert.NotNull(renderer.LastVelocityTexture);

            // The camera looks slightly down a lit courtyard: sky above, textured floor below.
            var top = (8 * 256 + 128) * 4;
            Assert.True(pixels[top + 2] > pixels[top] && pixels[top + 2] > 100,
                $"Expected blue sky at the top, got ({pixels[top]},{pixels[top + 1]},{pixels[top + 2]}).");
            var bottom = (248 * 256 + 128) * 4;
            Assert.True(pixels[bottom] > 120 && pixels[bottom + 1] > 120,
                $"Expected a lit floor at the bottom, got ({pixels[bottom]},{pixels[bottom + 1]},{pixels[bottom + 2]}).");

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    [Fact]
    public void ReferenceRenderer3D_Renders_Night_Sky_With_AutoExposure_WithZeroValidationErrors()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "Render3DGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
            using var renderer = new ReferenceRenderer3D(device) { AutoExposure = true, NightVision = new Vector2(0.03f, 0.003f) };
            // The sun 20° under the northern horizon, a full moon 30° up in the south.
            var toSun = new Vector3(0f, MathF.Sin(MathHelper.DegreesToRadians(-20f)), -MathF.Cos(MathHelper.DegreesToRadians(-20f)));
            var toMoon = new Vector3(0f, 0.5f, MathF.Sqrt(0.75f));
            renderer.Atmosphere.Celestial = new CelestialSky(-toSun, new Vector3(4f), -toMoon, new Vector3(0.1f, 0.11f, 0.15f),
                Matrix3.Identity, [new SkyPoint(Vector3.Normalize(new Vector3(0.3f, 0.2f, 0.4f)), -4f, 0.8f)]);

            var camera = new PerspectiveCamera(new Vector3(0f, 3.2f, 11.5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 2.2f, 0f));

            // The moon is the key light; its first frame renders the shadows, then the dark key skips them.
            scene.Lights.SunDirection = -toMoon;
            for (var f = 0; f < 8; f++)
            {
                scene.Lights.SunIntensity = f == 0 ? 0.1f : 0f;
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                device.EndFrame();
            }

            // The dark scene's histogram came back and opened the exposure.
            Assert.True(renderer.AutoExposureEv > 0f, $"Expected auto exposure to brighten a night frame, got {renderer.AutoExposureEv} EV.");
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    [Fact]
    public void ReferenceRenderer3D_Renders_CookedSponza_WithLodsAndBcTextures_ZeroValidationErrors()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        var sponzaDir = FindRepoAssetDir("Assets3D", "cooked", "Sponza");
        var sponzaMeshPath = sponzaDir is not null ? Path.Combine(sponzaDir, "Sponza.snx.mesh") : null;
        Assert.SkipUnless(sponzaMeshPath is not null && File.Exists(sponzaMeshPath),
            "Cooked Sponza.snx.mesh not found; run Sundex.Cook on Assets3D/raw/Sponza.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var cooked = CookedMesh.Load(sponzaMeshPath!);
        Assert.True(cooked.Lods.Length >= 4, $"Expected 4 QEM LODs in Sponza.snx.mesh, got {cooked.Lods.Length}.");
        var lod0SubmeshCount = cooked.Lods[0].SubmeshCount;
        Assert.True(lod0SubmeshCount > 0);
        for (var l = 1; l < cooked.Lods.Length; l++)
            Assert.Equal(lod0SubmeshCount, cooked.Lods[l].SubmeshCount);

        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "SponzaGpuTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = CookedSceneLoader.Load(device, sponzaDir!);
            Assert.True(scene.Lods.Count > 0, "Expected CookedSceneLoader to register Sponza LOD links into Scene.Lods.");
            Assert.True(scene.Textures.Count > 0, "Expected Sponza BC7/BC5 KTX2 textures to upload.");

            using var renderer = new ReferenceRenderer3D(device);
            var camera = new PerspectiveCamera(new Vector3(-7f, 2.5f, 0f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(4f, 2.5f, 0f));

            var pixels = new byte[256 * 256 * 4];
            for (var f = 0; f < 3; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 2)
                    device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }

            var uniqueColors = new HashSet<uint>();
            for (var i = 0; i < pixels.Length; i += 4)
                uniqueColors.Add((uint)(pixels[i] | (pixels[i + 1] << 8) | (pixels[i + 2] << 16) | (pixels[i + 3] << 24)));
            Assert.True(uniqueColors.Count > 100, $"Expected rich rendered Sponza frame, got only {uniqueColors.Count} unique colors.");
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    private static string? FindRepoAssetDir(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}
