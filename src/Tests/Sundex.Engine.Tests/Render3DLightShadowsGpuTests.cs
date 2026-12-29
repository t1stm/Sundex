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
public class Render3DLightShadowsGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>
    ///     A point light on the left and a spot light on the right, each in a small housing over a slab: the floor under the
    ///     slabs goes dark with the shadows on, and the floor beside them stays as it was. Without ray-traced lighting the
    ///     shadows come from shadow maps.
    /// </summary>
    [Theory]
    [InlineData(1, RtGiQuality.CacheOnly, "")]
    [InlineData(4, RtGiQuality.CacheOnly, "")]
    [InlineData(4, RtGiQuality.FinalGatherHalfRes, "")]
    [InlineData(4, RtGiQuality.FinalGatherHalfRes, "wave64")]
    [InlineData(1, RtGiQuality.Off, "ray-query")]
    [InlineData(4, RtGiQuality.Off, "")]
    public void PointAndSpotLights_CastShadows(int samples, RtGiQuality quality, string disabledFeature)
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");

        var previousValidation = SundexEnvironment.VulkanValidation;
        var previousDisabled = SundexEnvironment.DisabledFeatures;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        if (disabledFeature.Length > 0)
            SundexEnvironment.DisabledFeatures = new HashSet<string>(previousDisabled) { disabledFeature };
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "LightShadowsTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = quality
            };
            Assert.SkipUnless(quality == RtGiQuality.Off || renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(20f, 0.4f, 12f));
            var slab = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 0.1f, 1f));
            var housing = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(0.3f, 0.3f, 0.3f));
            var opaque = new GpuScene(8);
            var materials = new MaterialTable();
            var gray = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            void Place(in MeshHandle mesh, float x, float y)
            {
                var transform = Matrix4.CreateTranslation(x, y, 0f);
                opaque.AddInstance(in transform, in mesh, gray);
            }
            Place(in floor, 0f, -0.2f);
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            lights.AddPointLight(new Vector3(-4f, 4f, 0f), 12f, Vector3.One, 300f);
            lights.AddSpotLight(new Vector3(4f, 4f, 0f), -Vector3.UnitY, 12f, Vector3.One, 300f, 40f, 50f);
            foreach (var x in (ReadOnlySpan<float>)[-4f, 4f])
            {
                Place(in slab, x, 2f);
                Place(in housing, x, 4f);
            }
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 7f, 9f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(Vector3.Zero);

            byte[] Render(bool shadows)
            {
                renderer.RtLightShadows = renderer.LightShadowMaps = shadows;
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
            // The mean green of the 5x5 pixels around a point on the floor. Rows may start at either end, so the caller's
            // points are checked against the unshadowed picture first.
            double FloorAt(byte[] pixels, float x, float z)
            {
                var clip = new Vector4(x, 0f, z, 1f) * camera.GetVPMatrix();
                var px = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
                var py = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
                var sum = 0;
                for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                    sum += pixels[((py + dy) * Size + px + dx) * 4 + 1];
                return sum / 25.0;
            }

            var open = Render(shadows: false);
            var shadowed = Render(shadows: true);
            foreach (var x in (ReadOnlySpan<float>)[-4f, 4f])
            {
                // The slab halves the light's height, so its shadow reaches 1 m from the light's axis.
                var (underOff, underOn) = (FloorAt(open, x, 0.7f), FloorAt(shadowed, x, 0.7f));
                var (besideOff, besideOn) = (FloorAt(open, x, 2f), FloorAt(shadowed, x, 2f));
                output.WriteLine($"x={x}: under the slab {underOff:F0} -> {underOn:F0}, beside it {besideOff:F0} -> {besideOn:F0}");
                Assert.True(underOff > 60 && besideOff > 60, "The floor isn't lit without shadows.");
                Assert.True(underOn < underOff * 0.5, "The slab casts no shadow.");
                Assert.InRange(besideOn, besideOff - 3, besideOff + 3);
            }
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
            SundexEnvironment.DisabledFeatures = previousDisabled;
        }
    }

    /// <summary>
    ///     A light bounces off the floor onto the underside of a slab, which it can't reach directly. It has to do so
    ///     as well when it's the last of many lights as when it's the first, and when the radiance cache holds the light on the
    ///     floor as when rays are traced for it.
    /// </summary>
    [Fact]
    public void BouncedLight_DoesNotDependOnTheLightsOrder_OrOnTheCache()
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");

        var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "BouncedLightTest", StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var device = backend.CreateDevice(window, logger);
        var first = Render(nearLightFirst: true, cached: false);
        var last = Render(nearLightFirst: false, cached: false);
        var cached = Render(nearLightFirst: false, cached: true);
        output.WriteLine($"underside with the light first {first:F1}, last {last:F1}, cached {cached:F1}");
        Assert.True(first > 20, "The floor bounces no light onto the slab.");
        Assert.InRange(last, first * 0.85, first * 1.15);
        Assert.InRange(cached, first * 0.85, first * 1.15);
        return;

        double Render(bool nearLightFirst, bool cached)
        {
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = 4, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.FinalGatherHalfRes,
                RtCacheDirectLight = cached
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(20f, 0.4f, 20f));
            var slab = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(6f, 0.2f, 6f));
            var opaque = new GpuScene(2);
            var materials = new MaterialTable();
            var white = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var floorTransform = Matrix4.CreateTranslation(0f, -0.2f, 0f);
            var slabTransform = Matrix4.CreateTranslation(0f, 5f, 0f);
            opaque.AddInstance(in floorTransform, in floor, white);
            opaque.AddInstance(in slabTransform, in slab, white);

            // The spot light hangs under the slab and points down, so only the floor gets it directly.
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            if (nearLightFirst) AddNearLight();
            for (var i = 0; i < 100; i++)
                lights.AddPointLight(new Vector3(1000f + i * 10f, 2f, 0f), 5f, Vector3.One, 300f);
            if (!nearLightFirst) AddNearLight();
            void AddNearLight() => lights.AddSpotLight(new Vector3(0f, 4f, 0f), -Vector3.UnitY, 12f, Vector3.One, 1500f, 40f, 50f);

            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 1f, 6f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(40f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 4.9f, 0f));

            var pixels = new byte[Size * Size * 4];
            const int frames = 40;
            for (var f = 0; f < frames; f++)
            {
                var commands = device.BeginFrame();
                renderer.RenderFrame(commands, scene, camera, Size, Size);
                if (f == frames - 1) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                device.EndFrame();
            }
            var sum = 0;
            for (var y = Size / 2 - 10; y < Size / 2 + 10; y++)
            for (var x = Size / 2 - 10; x < Size / 2 + 10; x++)
                sum += pixels[(y * Size + x) * 4 + 1];
            return sum / 400.0;
        }
    }

    /// <summary>
    ///     The far shadow cascades take turns being redrawn. The sun's shadows have to stay where they are, also in the
    ///     frames right after the camera turns.
    /// </summary>
    [Fact]
    public void FarSunShadows_AreTheSameWhenCascadesTakeTurns()
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");

        var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "FarShadowsTest", StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var device = backend.CreateDevice(window, logger);
        var everyFrame = Render(interval: 1, shadows: true);
        var turns = Render(interval: 2, shadows: true);
        var unshadowed = Render(interval: 1, shadows: false);
        for (var f = 0; f < everyFrame.Length; f++)
        {
            var shadowPixels = Different(everyFrame[f], unshadowed[f]);
            var wrongPixels = Different(everyFrame[f], turns[f]);
            output.WriteLine($"frame {f}: {shadowPixels} pixels in shadow, {wrongPixels} differ");
            Assert.True(shadowPixels > 500, "The boxes cast no shadows.");
            // The cascades' texels may land a little differently along the shadows' edges.
            Assert.True(wrongPixels < shadowPixels * 0.1, "The shadows moved.");
        }
        return;

        static int Different(byte[] a, byte[] b)
        {
            var count = 0;
            for (var i = 1; i < a.Length; i += 4)
                if (Math.Abs(a[i] - b[i]) > 40) count++;
            return count;
        }

        byte[][] Render(int interval, bool shadows)
        {
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = 1, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.Off,
                LastCascadeUpdateInterval = interval, SunShadowDistance = shadows ? ShadowCascades.MaxDistance : 0f
            };
            renderer.Atmosphere.Enabled = false;
            var pool = new MeshPool();
            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(300f, 0.4f, 300f));
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(3f, 6f, 3f));
            var opaque = new GpuScene(64);
            var materials = new MaterialTable();
            var gray = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var floorTransform = Matrix4.CreateTranslation(0f, -0.2f, 0f);
            opaque.AddInstance(in floorTransform, in floor, gray);
            for (var x = -40; x <= 40; x += 10)
            for (var z = -60; z <= -30; z += 10)
            {
                var transform = Matrix4.CreateTranslation(x, 3f, z);
                opaque.AddInstance(in transform, in box, gray);
            }
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials,
                Lights = new LightTable { SunDirection = Vector3.Normalize(new Vector3(0.5f, -1f, 0.3f)), SunIntensity = 3f, AmbientIntensity = 0.1f },
                Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 14f, 0f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(50f), NearPlane = 0.1f
            };
            const int still = 6, turning = 6;
            var frames = new byte[turning][];
            for (var f = 0; f < still + turning; f++)
            {
                var angle = MathHelper.DegreesToRadians(Math.Max(0, f - still + 1) * 2f);
                camera.LookAt(new Vector3(MathF.Sin(angle) * 40f, 0f, -MathF.Cos(angle) * 40f));
                var commands = device.BeginFrame();
                renderer.RenderFrame(commands, scene, camera, Size, Size);
                if (f >= still) device.ReadPixels(new Box2i(0, 0, Size, Size), frames[f - still] = new byte[Size * Size * 4]);
                device.EndFrame();
            }
            return frames;
        }
    }

    /// <summary>
    ///     Moving a caster inside a lamp's reach refits LightTlas cleanly across frames (while ignoring distant static
    ///     geometry) and moves its ray-traced shadow without Vulkan sync validation warnings.
    /// </summary>
    [Fact]
    public void MovingCaster_RefitsLightTlas_And_MovesShadowCleanly()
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
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "LightTlasRefitTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = 1, AutoExposure = false, BloomIntensity = 0f,
                RtGiQuality = RtGiQuality.FinalGatherHalfRes, RtLightShadows = true, RtLightShadowSoftness = 1f
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(20f, 0.4f, 12f));
            var slab = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1.4f, 0.15f, 1.4f));
            var opaque = new GpuScene(32);
            var materials = new MaterialTable();
            var gray = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.45f, 0.45f, 0.45f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });

            var floorTransform = Matrix4.CreateTranslation(0f, -0.2f, 0f);
            opaque.AddInstance(in floorTransform, in floor, gray);
            for (var i = 0; i < 20; i++)
            {
                var farTransform = Matrix4.CreateTranslation(500f + i * 10f, 2f, 0f);
                opaque.AddInstance(in farTransform, in slab, gray);
            }
            var slabTransform = Matrix4.CreateTranslation(-1.5f, 2f, 0f);
            var mover = opaque.AddInstance(in slabTransform, in slab, gray);

            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            lights.AddPointLight(new Vector3(0f, 4f, 0f), 14f, Vector3.One, 400f);
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 7f, 9f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(Vector3.Zero);

            byte[] RenderAt(float slabX, int frames)
            {
                var pixels = new byte[Size * Size * 4];
                for (var f = 0; f < frames; f++)
                {
                    var t = Matrix4.CreateTranslation(slabX, 2f, 0f);
                    opaque.UpdateTransform(mover, in t);
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == frames - 1) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                return pixels;
            }

            double FloorAt(byte[] pixels, float x, float z)
            {
                var clip = new Vector4(x, 0f, z, 1f) * camera.GetVPMatrix();
                var px = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
                var py = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
                var sum = 0;
                for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                    sum += pixels[((py + dy) * Size + px + dx) * 4 + 1];
                return sum / 25.0;
            }

            // Slab at x = -1.5 casts shadow centered at x = -3.0 on the floor (y = 0, light at (0, 4, 0)).
            var left = RenderAt(-1.5f, 6);
            // Smoothly slide slab across several frames (exercising multi-frame TLAS refit) to x = +1.5.
            _ = RenderAt(-0.5f, 2);
            _ = RenderAt(0.5f, 2);
            var right = RenderAt(1.5f, 6);

            var (leftShadow, leftLit) = (FloorAt(left, -3f, 0f), FloorAt(left, 3f, 0f));
            var (rightLit, rightShadow) = (FloorAt(right, -3f, 0f), FloorAt(right, 3f, 0f));
            output.WriteLine($"slab left: (-3)={leftShadow:F0}, (+3)={leftLit:F0}; slab right: (-3)={rightLit:F0}, (+3)={rightShadow:F0}");
            Assert.True(leftLit > 50 && rightLit > 50, "Lit side of the floor should remain bright.");
            Assert.True(leftShadow < leftLit * 0.5, "Slab at x=-1.5 should shadow x=-3.");
            Assert.True(rightShadow < rightLit * 0.5, "Refit slab at x=+1.5 should shadow x=+3.");

            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
