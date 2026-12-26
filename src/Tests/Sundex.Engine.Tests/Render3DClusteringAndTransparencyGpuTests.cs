using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DClusteringAndTransparencyGpuTests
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
    public void DepthBoundedClustering_CullsClustersBehindOpaqueDepth_SyncValidationClean()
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
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "DepthBoundedClusterTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = BuildOpenSkyClusterScene();
            using var renderer = new ReferenceRenderer3D(device);

            // Look slightly upward across a flat ground plane: the lights behind the ground are culled. Sky tiles stay
            // unbounded, since a transparent surface there has no opaque depth to bound it.
            var camera = new PerspectiveCamera(new Vector3(0f, 2f, 20f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 6f, 0f));

            var unboundedCount = MeasureNonZeroClusters(device, renderer, scene, camera, useDepthBounds: false);
            var boundedCount = MeasureNonZeroClusters(device, renderer, scene, camera, useDepthBounds: true);

            Assert.True(unboundedCount > 200, $"Expected >200 active clusters without depth bounds, got {unboundedCount}.");
            Assert.True(boundedCount < unboundedCount,
                $"Expected depth bounds to cull clusters behind the ground, got {unboundedCount} -> {boundedCount}.");
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    // The fog volume ends at 160 m, but water and glass in front of the sky can be farther away.
    [Fact]
    public void DepthBoundedClustering_KeepsLightsBeyondTheFogVolumeAgainstTheSky()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "SkyClusterTest", StartVisible = false };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        var lights = new LightTable();
        lights.AddPointLight(new Vector3(0f, 0f, -300f), 20f, Vector3.One, 500f);
        using var scene = new Scene3DData
        {
            MeshPool = new MeshPool(), OpaqueScene = new GpuScene(1), TransparentScene = new GpuScene(1),
            Materials = new MaterialTable(), Lights = lights, Textures = []
        };
        using var renderer = new ReferenceRenderer3D(device);
        renderer.Atmosphere.HazeDensity = 0.002f;
        renderer.Atmosphere.VolumetricFog = FogVolume.Fine;
        var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(256, 256)) { NearPlane = 0.1f };
        camera.LookAt(-Vector3.UnitZ);

        var unbounded = MeasureNonZeroClusters(device, renderer, scene, camera, useDepthBounds: false);
        var bounded = MeasureNonZeroClusters(device, renderer, scene, camera, useDepthBounds: true);
        Assert.True(unbounded > 0, "The light is in no cluster at all.");
        Assert.Equal(unbounded, bounded);
    }

    // Transparents aren't in the depth prepass that bounds the clusters; water above a lake bed lost its local light
    // in tile-sized blocks when the near bound culled clusters in front of the opaque depth.
    [Fact]
    public void DepthBoundedClustering_LightsTransparentsInFrontOfOpaqueDepth()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "TransparentClusterTest", StartVisible = false };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        using var scene = BuildPaneOverGroundScene();
        using var renderer = new ReferenceRenderer3D(device);
        renderer.Atmosphere.Enabled = false;
        var camera = new PerspectiveCamera(new Vector3(0f, 14f, 22f), new Vector2i(256, 256)) { NearPlane = 0.1f };
        camera.LookAt(new Vector3(0f, 4f, 0f));

        renderer.UseDepthBoundedClustering = false;
        var unbounded = RenderPixels(device, renderer, scene, camera);
        renderer.UseDepthBoundedClustering = true;
        var bounded = RenderPixels(device, renderer, scene, camera);

        var differing = 0;
        var brightest = 0;
        for (var i = 0; i < unbounded.Length; i += 4)
        {
            brightest = Math.Max(brightest, unbounded[i]);
            for (var c = 0; c < 3; c++)
            {
                if (Math.Abs(unbounded[i + c] - bounded[i + c]) <= 24) continue;
                differing++;
                break;
            }
        }
        Assert.True(brightest > 120, $"The light didn't reach the pane (brightest red {brightest}).");
        Assert.True(differing < 256 * 256 / 100,
            $"Depth-bounded clusters changed {differing} of {256 * 256} pixels.");
    }

    [Fact]
    public void TransparentSorting_OverlappingDifferentlyMeshedPanes_BlendsCorrectlyFromBothSides_SyncValidationClean()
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
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "TransparentSortTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = BuildTwoPaneTransparentScene();
            using var renderer = new ReferenceRenderer3D(device);
            renderer.Atmosphere.Enabled = false;

            // Front camera (+Z looking toward -Z): Blue pane (z = +1) is in front of Red pane (z = -1) => B > R.
            var frontCam = new PerspectiveCamera(new Vector3(0f, 0f, 5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(50f),
                NearPlane = 0.1f
            };
            frontCam.LookAt(Vector3.Zero);
            var frontPixel = RenderAndReadCenterPixel(device, renderer, scene, frontCam);

            // Back camera (-Z looking toward +Z): Red pane (z = -1) is in front of Blue pane (z = +1) => R > B.
            var backCam = new PerspectiveCamera(new Vector3(0f, 0f, -5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(50f),
                NearPlane = 0.1f
            };
            backCam.LookAt(Vector3.Zero);
            var backPixel = RenderAndReadCenterPixel(device, renderer, scene, backCam);

            Assert.True(frontPixel.B > frontPixel.R + 20,
                $"From +Z (blue closer), expected blue > red at center, got RGBA=({frontPixel.R},{frontPixel.G},{frontPixel.B},{frontPixel.A}).");
            Assert.True(backPixel.R > backPixel.B + 20,
                $"From -Z (red closer), expected red > blue at center, got RGBA=({backPixel.R},{backPixel.G},{backPixel.B},{backPixel.A}).");
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    private static int MeasureNonZeroClusters(
        IGraphicsDevice device,
        ReferenceRenderer3D renderer,
        Scene3DData scene,
        PerspectiveCamera camera,
        bool useDepthBounds)
    {
        renderer.UseDepthBoundedClustering = useDepthBounds;
        var byteSize = LightTable.TotalClusters * sizeof(uint);
        using var readback = new ReadbackBuffer(byteSize);
        var bytes = new byte[byteSize];

        for (var f = 0; f < 5; f++)
        {
            var cmd = device.BeginFrame();
            renderer.RenderFrame(cmd, scene, camera, 256, 256);
            if (f == 2)
                cmd.CopyToReadback(scene.Lights.ClusterCountsBuffer, 0, readback, byteSize);
            device.EndFrame();
        }

        Assert.True(readback.TryRead(bytes, out _),
            "ClusterCountsBuffer readback was not ready.");
        var counts = MemoryMarshal.Cast<byte, uint>(bytes);
        var nonZero = 0;
        for (var i = 0; i < counts.Length; i++)
            if (counts[i] > 0) nonZero++;
        return nonZero;
    }

    private static (byte R, byte G, byte B, byte A) RenderAndReadCenterPixel(
        IGraphicsDevice device,
        ReferenceRenderer3D renderer,
        Scene3DData scene,
        PerspectiveCamera camera)
    {
        var pixels = new byte[256 * 256 * 4];
        for (var f = 0; f < 4; f++)
        {
            var cmd = device.BeginFrame();
            renderer.RenderFrame(cmd, scene, camera, 256, 256);
            if (f == 3)
                device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
            device.EndFrame();
        }
        var idx = (128 * 256 + 128) * 4;
        return (pixels[idx], pixels[idx + 1], pixels[idx + 2], pixels[idx + 3]);
    }

    private static byte[] RenderPixels(IGraphicsDevice device, ReferenceRenderer3D renderer, Scene3DData scene, PerspectiveCamera camera)
    {
        var pixels = new byte[256 * 256 * 4];
        for (var f = 0; f < 6; f++)
        {
            var cmd = device.BeginFrame();
            renderer.RenderFrame(cmd, scene, camera, 256, 256);
            if (f == 5) device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
            device.EndFrame();
        }
        return pixels;
    }

    // A blended pane 6 m above opaque ground with a warm point light just over it.
    private static Scene3DData BuildPaneOverGroundScene()
    {
        var pool = new MeshPool();
        var ground = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(60f, 0.5f, 60f));
        var pane = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(30f, 0.08f, 30f));
        var materials = new MaterialTable();
        var matGround = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.3f, 0.3f, 0.3f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.9f)
        });
        var matPane = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.9f, 0.9f, 0.9f, 0.8f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.6f),
            AlphaMode = MaterialAlphaMode.Blend
        });

        var opaque = new GpuScene(16);
        opaque.AddInstance(Matrix4.CreateTranslation(0f, -0.25f, 0f), ground, matGround);
        var transparent = new GpuScene(16);
        transparent.AddInstance(Matrix4.CreateTranslation(0f, 6f, 0f), pane, matPane);

        var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0.05f, ClusterFar = 100f };
        lights.AddPointLight(new Vector3(0f, 8f, 0f), 14f, new Vector3(1f, 0.6f, 0.3f), 600f);

        return new Scene3DData
        {
            MeshPool = pool,
            Materials = materials,
            OpaqueScene = opaque,
            TransparentScene = transparent,
            Lights = lights,
            Textures = []
        };
    }

    private static Scene3DData BuildOpenSkyClusterScene()
    {
        var pool = new MeshPool();
        var ground = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(60f, 0.5f, 60f));
        var materials = new MaterialTable();
        var matGround = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.45f, 0.5f, 0.4f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.85f)
        });

        var opaque = new GpuScene(16);
        opaque.AddInstance(Matrix4.CreateTranslation(0f, -0.25f, 0f), ground, matGround);

        var lights = new LightTable { ClusterFar = 100f };
        // Place large lights across the whole view (including upper sky and far air behind the ground)
        for (var x = -24; x <= 24; x += 8)
        for (var y = 1; y <= 25; y += 8)
        for (var z = -30; z <= 10; z += 10)
            lights.AddPointLight(new Vector3(x, y, z), 12f, new Vector3(1f, 0.85f, 0.6f), 150f);

        return new Scene3DData
        {
            MeshPool = pool,
            Materials = materials,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(16),
            Lights = lights,
            Textures = []
        };
    }

    private static Scene3DData BuildTwoPaneTransparentScene()
    {
        var pool = new MeshPool();
        // Two DISTINCT meshes in the MeshPool so mesh-batching alone can never sort them across meshes!
        var meshRed = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(3.2f, 3.2f, 0.08f));
        var meshBlue = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(3.4f, 3.4f, 0.08f));

        var materials = new MaterialTable();
        // Use emissive + alpha = 0.65 so lighting angle doesn't bias front vs back brightness.
        var matRed = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.95f, 0.05f, 0.05f, 0.65f),
            EmissiveAndRoughness = new Vector4(1.4f, 0.0f, 0.0f, 0.5f),
            AlphaMode = MaterialAlphaMode.Blend
        });
        var matBlue = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.05f, 0.05f, 0.95f, 0.65f),
            EmissiveAndRoughness = new Vector4(0.0f, 0.0f, 1.4f, 0.5f),
            AlphaMode = MaterialAlphaMode.Blend
        });

        var transparent = new GpuScene(16);
        // Red pane at z = -1, Blue pane at z = +1
        transparent.AddInstance(Matrix4.CreateTranslation(0f, 0f, -1f), meshRed, matRed);
        transparent.AddInstance(Matrix4.CreateTranslation(0f, 0f, 1f), meshBlue, matBlue);

        var lights = new LightTable { SunIntensity = 0.5f, AmbientIntensity = 0.5f };

        return new Scene3DData
        {
            MeshPool = pool,
            Materials = materials,
            OpaqueScene = new GpuScene(16),
            TransparentScene = transparent,
            Lights = lights,
            Textures = []
        };
    }
}
