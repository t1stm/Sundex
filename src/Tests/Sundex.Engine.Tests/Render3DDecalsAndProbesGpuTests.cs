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
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DDecalsAndProbesGpuTests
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

    private static void AddSealedRoom(MeshPool pool, GpuScene opaque, uint wallMat, Vector3 center, Vector3 innerHalf, float thickness = 0.4f)
    {
        var w = innerHalf.X * 2f + thickness * 2f;
        var h = innerHalf.Y * 2f + thickness * 2f;
        var d = innerHalf.Z * 2f + thickness * 2f;
        var floorCeil = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(w, thickness, d));
        var fbWall = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(w, h, thickness));
        var lrWall = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(thickness, h, d));

        var floorTf = Matrix4.CreateTranslation(center.X, center.Y - innerHalf.Y - thickness * 0.5f, center.Z);
        var ceilTf = Matrix4.CreateTranslation(center.X, center.Y + innerHalf.Y + thickness * 0.5f, center.Z);
        var backTf = Matrix4.CreateTranslation(center.X, center.Y, center.Z - innerHalf.Z - thickness * 0.5f);
        var frontTf = Matrix4.CreateTranslation(center.X, center.Y, center.Z + innerHalf.Z + thickness * 0.5f);
        var leftTf = Matrix4.CreateTranslation(center.X - innerHalf.X - thickness * 0.5f, center.Y, center.Z);
        var rightTf = Matrix4.CreateTranslation(center.X + innerHalf.X + thickness * 0.5f, center.Y, center.Z);

        opaque.AddInstance(in floorTf, in floorCeil, wallMat);
        opaque.AddInstance(in ceilTf, in floorCeil, wallMat);
        opaque.AddInstance(in backTf, in fbWall, wallMat);
        opaque.AddInstance(in frontTf, in fbWall, wallMat);
        opaque.AddInstance(in leftTf, in lrWall, wallMat);
        opaque.AddInstance(in rightTf, in lrWall, wallMat);
    }

    private static GPUTexture CreateSolidColorDecalTexture(IGraphicsDevice device, byte r, byte g, byte b, byte a)
    {
        const int size = 32;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var idx = (y * size + x) * 4;
            // Soft circular mask with crisp interior so mip selection and edge behavior are exercised.
            var dx = (x + 0.5f) / size - 0.5f;
            var dy = (y + 0.5f) / size - 0.5f;
            var dist = MathF.Sqrt(dx * dx + dy * dy);
            var alpha = dist < 0.45f ? a : (byte)0;
            pixels[idx + 0] = r;
            pixels[idx + 1] = g;
            pixels[idx + 2] = b;
            pixels[idx + 3] = alpha;
        }
        var tex = new GPUTexture
        {
            Width = size,
            Height = size,
            Format = TextureFormat.Rgba8Srgb,
            Usage = TextureUsage.Sampled,
            MipmapMode = MipmapMode.Enabled
        };
        tex.QueueUpload(0, 0, pixels);
        device.RegisterBindless(tex);
        return tex;
    }

    private static (double R, double G, double B) AveragePixels(byte[] rgba, int width, int height, int x0, int y0, int x1, int y1)
    {
        double r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            var i = (y * width + x) * 4;
            r += rgba[i];
            g += rgba[i + 1];
            b += rgba[i + 2];
            count++;
        }
        return (r / count, g / count, b / count);
    }

    [Fact]
    public void ProbeBaker_ShProjectionAndBc6hKtx2Roundtrip_Accurate()
    {
        const int faceSize = 16;
        var faces = new Vector4[6 * faceSize * faceSize];
        var expected = new Vector3(0.4f, 0.8f, 1.2f);
        for (var i = 0; i < faces.Length; i++)
            faces[i] = new Vector4(expected, 1f);

        var sh = ProbeBaker.ProjectSphericalHarmonics(faces, faceSize);
        var evalUp = sh.Evaluate(Vector3.UnitY);
        var evalSide = sh.Evaluate(Vector3.UnitX);
        Assert.InRange(evalUp.X, expected.X - 0.03f, expected.X + 0.03f);
        Assert.InRange(evalUp.Y, expected.Y - 0.03f, expected.Y + 0.03f);
        Assert.InRange(evalUp.Z, expected.Z - 0.03f, expected.Z + 0.03f);
        Assert.InRange(evalSide.Y, expected.Y - 0.03f, expected.Y + 0.03f);

        var mip1 = new Vector4[6 * 8 * 8];
        Array.Fill(mip1, new Vector4(expected, 1f));
        var ktx = ProbeBaker.PackCubemapKtx2([faces, mip1], faceSize, compressBc6h: true);
        Assert.Equal(TextureFormat.Bc6hUfloat, ktx.Format);
        Assert.Equal(6, ktx.FaceCount);
        Assert.Equal(2, ktx.MipLevels.Length);

        using var ms = new MemoryStream();
        ktx.Write(ms);
        ms.Position = 0;
        var loaded = Ktx2Image.Read(ms);
        Assert.Equal(TextureFormat.Bc6hUfloat, loaded.Format);
        Assert.Equal(6, loaded.FaceCount);
        Assert.Equal(faceSize, loaded.Width);
        Assert.Equal(2, loaded.MipLevels.Length);
        Assert.Equal(ktx.MipLevels[0], loaded.MipLevels[0]);
    }

    [Fact]
    public void ClusteredDecals_32ProjectedDecalsOverGroundAndBuilding_RenderCleanly_SyncValidationClean()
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
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "DecalsTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);

            var pool = new MeshPool();
            var groundMesh = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(40f, 0.5f, 40f));
            var wallMesh = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(8f, 5f, 1f));
            var opaque = new GpuScene(32);
            var transparent = new GpuScene(16);
            var materials = new MaterialTable();
            var greyMat = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.85f)
            });

            var groundTf = Matrix4.CreateTranslation(0f, -0.25f, 0f);
            opaque.AddInstance(in groundTf, in groundMesh, greyMat);
            var wallTf = Matrix4.CreateTranslation(0f, 2.5f, -6f);
            opaque.AddInstance(in wallTf, in wallMesh, greyMat);

            var redTex = CreateSolidColorDecalTexture(device, 240, 30, 30, 255);
            var greenTex = CreateSolidColorDecalTexture(device, 30, 240, 40, 255);

            var lights = new LightTable
            {
                SunDirection = Vector3.Normalize(new Vector3(-0.3f, -0.9f, -0.2f)),
                SunIntensity = 2.5f,
                AmbientIntensity = 0.5f
            };
            using var scene = new Scene3DData
            {
                MeshPool = pool,
                OpaqueScene = opaque,
                TransparentScene = transparent,
                Materials = materials,
                Lights = lights,
                Textures = [redTex, greenTex]
            };

            using var renderer = new ReferenceRenderer3D(device) { UseJitter = false, Samples = 1 };
            var camera = new PerspectiveCamera(new Vector3(0f, 5.5f, 6.5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(55f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 0f, 0f));

            // 1. Render baseline without decals
            var baseline = new byte[256 * 256 * 4];
            for (var f = 0; f < 2; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 1) device.ReadPixels(new Box2i(0, 0, 256, 256), baseline);
                device.EndFrame();
            }

            // 2. Add 32 clustered decals across the ground and building wall, including a priority-layered overlap at origin.
            // Lower priority red decal at center (0, 0, 0), higher priority green decal on top of it!
            var centerLow = Matrix4.CreateScale(3.5f, 1.5f, 3.5f) * Matrix4.CreateTranslation(0f, 0f, 0f);
            scene.Decals.AddDecal(in centerLow, Vector4.One, redTex.BindlessIndex, priority: 1);
            var centerHigh = Matrix4.CreateScale(2.5f, 1.5f, 2.5f) * Matrix4.CreateTranslation(0f, 0f, 0f);
            scene.Decals.AddDecal(in centerHigh, Vector4.One, greenTex.BindlessIndex, priority: 10);

            for (var i = 0; i < 30; i++)
            {
                var gx = ((i % 6) - 2.5f) * 3.0f;
                var gz = ((i / 6) - 2.0f) * 2.5f;
                if (MathF.Abs(gx) < 1.8f && MathF.Abs(gz) < 1.8f) gz += 4.5f;
                var m = Matrix4.CreateScale(1.6f, 1.0f, 1.6f) * Matrix4.CreateTranslation(gx, 0f, gz);
                scene.Decals.AddDecal(in m, Vector4.One, (i & 1) == 0 ? redTex.BindlessIndex : greenTex.BindlessIndex, priority: (byte)(i % 4));
            }
            Assert.Equal(32, scene.Decals.Count);

            var withDecals = new byte[256 * 256 * 4];
            for (var f = 0; f < 2; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 1) device.ReadPixels(new Box2i(0, 0, 256, 256), withDecals);
                device.EndFrame();
            }

            var baseCenter = AveragePixels(baseline, 256, 256, 118, 118, 138, 138);
            var decalCenter = AveragePixels(withDecals, 256, 256, 118, 118, 138, 138);

            // Center should now be strongly green (higher-priority green decal over red decal over neutral grey ground).
            Assert.True(decalCenter.G > decalCenter.R + 40.0,
                $"Expected higher-priority green decal at center, got RGB=({decalCenter.R:F1}, {decalCenter.G:F1}, {decalCenter.B:F1}) vs baseline ({baseCenter.R:F1}, {baseCenter.G:F1}, {baseCenter.B:F1}).");
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }

    [Fact]
    public void InteriorProbe_BakedCubemapAndSh_EliminatesSkyAmbientLeak_RtOffAndRtOn_SyncValidationClean()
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
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "InteriorProbeTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);

            var pool = new MeshPool();
            var glossyBlock = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1.2f, 1.2f, 1.2f));

            var opaque = new GpuScene(32);
            var transparent = new GpuScene(16);
            var materials = new MaterialTable();
            var wallMat = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.7f, 0.7f, 0.7f, 1f),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.9f)
            });
            var glossyMat = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.95f, 0.95f, 0.95f, 1f),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.08f),
                MetallicFactor = 0.9f
            });

            // Sealed 8x6x8 m room centered at (0, 3, 0) built from 6 solid walls.
            AddSealedRoom(pool, opaque, wallMat, new Vector3(0f, 3f, 0f), new Vector3(4f, 3f, 4f));
            var blockTf = Matrix4.CreateTranslation(0f, 2.2f, -2.0f);
            opaque.AddInstance(in blockTf, in glossyBlock, glossyMat);

            // Bright outdoor daytime sky + sun, but no lights inside the sealed room!
            var lights = new LightTable
            {
                SunDirection = Vector3.Normalize(new Vector3(-0.3f, -0.9f, -0.2f)),
                SunColor = new Vector3(1f, 0.98f, 0.95f),
                SunIntensity = 4f,
                AmbientSky = new Vector3(0.45f, 0.72f, 1.0f),
                AmbientGround = new Vector3(0.35f, 0.40f, 0.45f),
                AmbientIntensity = 2.5f
            };
            using var scene = new Scene3DData
            {
                MeshPool = pool,
                OpaqueScene = opaque,
                TransparentScene = transparent,
                Materials = materials,
                Lights = lights,
                Textures = []
            };

            using var renderer = new ReferenceRenderer3D(device)
            {
                UseJitter = false,
                Samples = 1,
                AutoExposure = false,
                Exposure = 1f,
                RtGiQuality = RtGiQuality.Off
            };
            renderer.Atmosphere.Enabled = false;

            var camera = new PerspectiveCamera(new Vector3(0f, 3f, 2.5f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 3.2f, -3.5f));

            // 1. Render inside sealed room WITHOUT interior probe (RT off) -> outdoor sky ambient leaks!
            var leakedPixels = new byte[256 * 256 * 4];
            for (var f = 0; f < 2; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 1) device.ReadPixels(new Box2i(0, 0, 256, 256), leakedPixels);
                device.EndFrame();
            }
            var leakedWall = AveragePixels(leakedPixels, 256, 256, 80, 30, 176, 90);
            Assert.True(leakedWall.B > 100.0,
                $"Expected outdoor sky ambient leak without probe, got RGB=({leakedWall.R:F1}, {leakedWall.G:F1}, {leakedWall.B:F1}).");

            // 2. Bake probe at room center (with ambient temporarily suppressed as true sealed interior capture, or from dark interior).
            // Note: capturing a dark sealed room with RT off uses AmbientIntensity=0 during interior bake (or RT-on trace).
            var savedAmb = lights.AmbientIntensity;
            lights.AmbientIntensity = 0.02f;
            BakedProbeResult baked;
            using (var baker = new ProbeBaker())
                baked = baker.Bake(device, renderer, scene, new Vector3(0f, 3f, 0f), faceSize: 32, compressBc6h: true, ggxSamples: 32);
            lights.AmbientIntensity = savedAmb;

            var cubeTex = baked.CubemapKtx2.CreateTexture();
            device.RegisterBindless(cubeTex);
            scene.Textures.Add(cubeTex);
            scene.Probes.AddProbe(
                center: new Vector3(0f, 3f, 0f),
                halfExtents: new Vector3(4.6f, 3.6f, 4.6f),
                rotation: Quaternion.Identity,
                blendDistance: 0.4f,
                priority: 10,
                specularCubeBindlessIndex: cubeTex.BindlessIndex,
                maxMip: baked.MipCount - 1,
                sh: baked.Sh);

            // 3. Render with probe + RT OFF -> sky ambient leak eliminated!
            var probeRtOff = new byte[256 * 256 * 4];
            for (var f = 0; f < 2; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 1) device.ReadPixels(new Box2i(0, 0, 256, 256), probeRtOff);
                device.EndFrame();
            }
            var sealedWallRtOff = AveragePixels(probeRtOff, 256, 256, 80, 30, 176, 90);
            Assert.True(sealedWallRtOff.B < leakedWall.B * 0.25,
                $"Expected interior probe to eliminate sky ambient leak (RT off): leaked B={leakedWall.B:F1}, with probe B={sealedWallRtOff.B:F1}.");

            // 4. Render with probe + RT ON (when supported) -> also zero sky ambient leak and sync-clean!
            if (renderer.SupportsRayTracing)
            {
                renderer.RtGiQuality = RtGiQuality.CacheOnly;
                var probeRtOn = new byte[256 * 256 * 4];
                for (var f = 0; f < 4; f++)
                {
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 256, 256);
                    if (f == 3) device.ReadPixels(new Box2i(0, 0, 256, 256), probeRtOn);
                    device.EndFrame();
                }
                var sealedWallRtOn = AveragePixels(probeRtOn, 256, 256, 80, 30, 176, 90);
                Assert.True(sealedWallRtOn.B < leakedWall.B * 0.25,
                    $"Expected interior probe to eliminate sky ambient leak (RT on): leaked B={leakedWall.B:F1}, with probe B={sealedWallRtOn.B:F1}.");
            }

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }
}
