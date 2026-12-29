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
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DPathTracedGpuTests(ITestOutputHelper output)
{
    private const int Size = 128;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    [Fact]
    public void PathSettings_ReadFromAVariable()
    {
        Assert.Equal(new RtPathSettings { MaxHits = 12, CacheFrom = 13 }, RtPathSettings.Parse("12, 13"));
        Assert.Equal(new RtPathSettings { CacheSamples = 8f, Paths = 2, GuideChance = 0.25f }, RtPathSettings.Parse(",-1,8,2,0.25"));
        Assert.Equal(new RtPathSettings { Restir = false }, RtPathSettings.Parse(",,,,,0"));
    }

    /// <summary>
    ///     A closed gray room where all walls glow the same, or only the one behind the camera. Each further bounce brings a
    ///     part of the light of the one before, and what the cache and the denoiser make of it has to be as bright as all
    ///     bounces together. So has the light of rays that go where they like.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void GlowingRoom_GetsTheLightOfAllBounces(int samples, bool oneWall) =>
        InClosedRoom(samples, oneWall ? 1f : 0.1f, oneWall ? 0f : 0.1f, 0f, (renderer, render) =>
        {
            var shown = render(120);
            renderer.RtDebugMode = RtDebugMode.AveragedPaths;
            var bounces = new[] { 1u, 2u, 4u, 12u }.Select(hits =>
            {
                renderer.RtPath = new RtPathSettings { MaxHits = hits, CacheFrom = hits + 1 };
                return render(32);
            }).ToArray();
            renderer.RtPath = new RtPathSettings { MaxHits = 12, CacheFrom = 13, GuideChance = 0f };
            var unguided = render(32);
            output.WriteLine($"{shown:F1}, unguided {unguided:F1}, after 1, 2, 4 and 12 hits {string.Join(", ", bounces.Select(value => value.ToString("F1")))}");
            Assert.True(bounces[1] > bounces[0] + 5 && bounces[2] > bounces[1] + 2 && bounces[3] > bounces[2], "Bounces are missing.");
            Assert.True(bounces[3] - bounces[2] < bounces[2] - bounces[0], "The light grows without end.");
            Assert.True(Math.Abs(shown - bounces[3]) < 3, "The cache and the denoiser change how bright the room is.");
            Assert.True(Math.Abs(unguided - bounces[3]) < 2, "Guided rays change how bright the room is.");
        });

    /// <summary>
    ///     A closed room without any light stays black, however bright the sky is outside, also in the first frame, when no ray
    ///     has found light and the cache has no cells yet.
    /// </summary>
    [Theory]
    [InlineData(RtGiQuality.FinalGatherHalfRes)]
    [InlineData(RtGiQuality.FinalGatherFullRes)]
    [InlineData(RtGiQuality.PathTraced)]
    public void DarkRoom_StaysBlack(RtGiQuality quality) =>
        InClosedRoom(1, 0f, 0f, 1f, (renderer, render) =>
        {
            renderer.RtGiQuality = RtGiQuality.Off;
            var ambient = render(2);
            renderer.RtGiQuality = quality;
            var first = render(1);
            var settled = render(30);
            output.WriteLine($"no rays {ambient:F1}, first frame {first:F1}, settled {settled:F1}");
            Assert.True(ambient > 20, "The sky's ambient light is missing.");
            Assert.True(first < 3 && settled < 3, "The room is lit by the sky outside.");
        });

    /// <summary>
    ///     Soft RT shadows (with upscaler jitter), glossy RT reflections, cache gradients, and switching into path tracing
    ///     mid-session all run cleanly under Vulkan sync validation.
    /// </summary>
    [Fact]
    public void SoftShadowsGlossyAndModeSwitch_PassSyncValidation() =>
        InClosedRoom(1, 1f, 0f, 0f, (renderer, render) =>
        {
            renderer.RtGiQuality = RtGiQuality.FinalGatherHalfRes;
            renderer.RtLightShadows = true;
            renderer.RtLightShadowSoftness = 1f;
            renderer.RtReflections = true;
            renderer.RtGlossyReflections = true;
            renderer.RtCacheGradients = true;
            renderer.Upscaler = Upscaler.Fsr3;
            renderer.RenderScale = 0.75f;
            render(6);
            renderer.RtGiQuality = RtGiQuality.PathTraced;
            var switched = render(12);
            output.WriteLine($"after switching to PathTraced with soft shadows/glossy/FSR3: {switched:F1}");
            Assert.True(switched > 5, "Switched path-traced room is unexpectedly dark.");
        }, addLight: true);

    /// <summary>
    ///     A closed room with a window opening covered by a thin-dielectric glass pane (Blend material in TransparentScene)
    ///     still lets exterior sunlight illuminate the interior walls when TransparentScene is in the TLAS.
    /// </summary>
    [Fact]
    public void WindowGlass_TransmitsSunlightIntoRoom()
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
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "WindowGlassTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = 1, AutoExposure = false, Exposure = 2f, BloomIntensity = 0f, RtGiQuality = RtGiQuality.PathTraced
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.RtScene!.IncludeTransparentScene = true;
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
            var materials = new MaterialTable();
            var wallMat = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.9f)
            });
            var glassMat = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.95f, 0.98f, 1f, 0.15f),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.05f),
                AlphaMode = MaterialAlphaMode.Blend
            });

            var opaque = new GpuScene(8);
            var transparent = new GpuScene(2);
            void Place(GpuScene target, Vector3 size, Vector3 center, uint mat)
            {
                var transform = Matrix4.CreateScale(size) * Matrix4.CreateTranslation(center);
                target.AddInstance(in transform, in box, mat);
            }
            // Floor, ceiling, back wall (-Z), front wall (+Z), left wall (-X); right wall (+X) is open with a glass window.
            Place(opaque, new Vector3(5f, 0.4f, 5f), new Vector3(0f, -2.2f, 0f), wallMat);
            Place(opaque, new Vector3(5f, 0.4f, 5f), new Vector3(0f, 2.2f, 0f), wallMat);
            Place(opaque, new Vector3(5f, 5f, 0.4f), new Vector3(0f, 0f, -2.2f), wallMat);
            Place(opaque, new Vector3(5f, 5f, 0.4f), new Vector3(0f, 0f, 2.2f), wallMat);
            Place(opaque, new Vector3(0.4f, 5f, 5f), new Vector3(-2.2f, 0f, 0f), wallMat);
            // Thin glass pane spanning the entire +X window opening.
            Place(transparent, new Vector3(0.05f, 4.4f, 4.4f), new Vector3(2.2f, 0f, 0f), glassMat);

            var lights = new LightTable
            {
                SunDirection = new Vector3(-0.85f, -0.52f, 0f).Normalized(),
                SunColor = Vector3.One,
                SunIntensity = 8f,
                AmbientIntensity = 0.25f
            };
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = transparent, Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0.5f, 0.4f, 1.5f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(-1.2f, 0.8f, -2.0f));

            var pixels = new byte[Size * Size * 4];
            for (var f = 0; f < 36; f++)
            {
                var commands = device.BeginFrame();
                renderer.RenderFrame(commands, scene, camera, Size, Size);
                if (f == 35) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                device.EndFrame();
            }
            var sum = 0L;
            for (var y = Size / 4; y < Size * 3 / 4; y++)
            for (var x = Size / 4; x < Size * 3 / 4; x++)
                sum += pixels[(y * Size + x) * 4 + 1];
            var brightness = sum / (Size * Size / 4.0);
            output.WriteLine($"sunlit room behind glass window: {brightness:F1}");
            Assert.True(brightness > 25, $"Glass window blocked sunlight from lighting the room ({brightness:F1}).");
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }

    /// <summary>
    ///     A bright flashlight aimed straight at a flat wall inside a dark room must not cover the surrounding dark wall in
    ///     bright 2nd-bounce firefly speckles either right after toggling on or after settling.
    /// </summary>
    [Fact]
    public void FlashlightOnWall_HasNoFireflySpeckles()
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
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "FlashlightSpeckleTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = 1, AutoExposure = false, Exposure = 1f, BloomIntensity = 0f, RtGiQuality = RtGiQuality.PathTraced
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
            var materials = new MaterialTable();
            var wallMat = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.35f, 0.30f, 0.25f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.9f)
            });
            var opaque = new GpuScene(6);
            for (var axis = 0; axis < 3; axis++)
            {
                foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
                {
                    var (size, center) = (new Vector3(5f), Vector3.Zero);
                    size[axis] = 0.4f;
                    center[axis] = side * 2.2f;
                    var transform = Matrix4.CreateScale(size) * Matrix4.CreateTranslation(center);
                    opaque.AddInstance(in transform, in box, wallMat);
                }
            }
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 0f, 0.2f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 0f, -2.0f));

            var pixels = new byte[Size * Size * 4];
            void Step(int count)
            {
                for (var f = 0; f < count; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == count - 1) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
            }
            // Measure peak-above-median speckle brightness on the dark left margin outside the flashlight cone.
            (double Mean, double MaxSpike) MarginStats()
            {
                var values = new List<int>();
                for (var y = 16; y < Size - 16; y++)
                for (var x = 8; x < 28; x++)
                    values.Add(pixels[(y * Size + x) * 4]);
                values.Sort();
                var median = values[values.Count / 2];
                return (values.Average(), values[^1] - median);
            }

            // Settle dark, then toggle a bright narrow flashlight straight onto the wall ahead.
            Step(16);
            lights.AddSpotLight(new Vector3(0f, 0f, 0.2f), -Vector3.UnitZ, 20f, Vector3.One, 1200f, 10f, 18f);
            Step(1);
            var afterToggleOn = MarginStats();
            Step(45);
            var settled = MarginStats();
            lights.Clear();
            lights.AddPointLight(new Vector3(0f, 2f, 2f), 14f, Vector3.One, 0.08f);
            Step(1);
            var afterToggleOff = MarginStats();
            output.WriteLine($"dark wall margin — toggle on: mean {afterToggleOn.Mean:F1}, max spike +{afterToggleOn.MaxSpike:F1}; settled: mean {settled.Mean:F1}, max spike +{settled.MaxSpike:F1}; toggle off: mean {afterToggleOff.Mean:F1}, max spike +{afterToggleOff.MaxSpike:F1}");
            Assert.True(afterToggleOn.MaxSpike < 15, $"Too much speckle noise right after toggling flashlight on (+{afterToggleOn.MaxSpike:F1}).");
            Assert.True(settled.MaxSpike < 10, $"Too much speckle noise on settled dark wall (+{settled.MaxSpike:F1}).");
            Assert.True(afterToggleOff.MaxSpike < 15, $"Too much speckle noise right after toggling flashlight off (+{afterToggleOff.MaxSpike:F1}).");
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }

    /// <summary>
    ///     Diffuse bounce rays must select coarser texture mips via ray-cone width rather than forcing MIP 0, while
    ///     exercising textured BaseColor, MR, Normal, and Emissive fetches cleanly under Vulkan sync validation.
    /// </summary>
    [Theory]
    [InlineData(RtGiQuality.PathTraced)]
    [InlineData(RtGiQuality.FinalGatherFullRes)]
    public void DiffuseBounce_SelectsCoarserMip_FromRayCone(RtGiQuality quality)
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
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "RayConeMipTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = 1, AutoExposure = false, Exposure = 2f, BloomIntensity = 0f, RtGiQuality = quality
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            // Mip 0 is pure red; mips 1..8 are pure green. Ray-cone mip selection on bounce hits (~4 m away)
            // must read the coarse green mips instead of MIP 0 red.
            const int texSize = 256;
            const int mipCount = 9;
            var mipProbeTex = new GPUTexture
            {
                Width = texSize, Height = texSize, Format = TextureFormat.Rgba8Srgb,
                MipLevels = mipCount, MipmapMode = MipmapMode.Disabled
            };
            var normalTex = new GPUTexture
            {
                Width = 64, Height = 64, Format = TextureFormat.Rgba8Unorm, MipmapMode = MipmapMode.Enabled
            };
            var mrTex = new GPUTexture
            {
                Width = 64, Height = 64, Format = TextureFormat.Rgba8Unorm, MipmapMode = MipmapMode.Enabled
            };

            for (var mip = 0; mip < mipCount; mip++)
            {
                var dim = Math.Max(1, texSize >> mip);
                var data = new byte[dim * dim * 4];
                var isMip0 = mip == 0;
                for (var i = 0; i < data.Length; i += 4)
                {
                    data[i] = isMip0 ? (byte)255 : (byte)0;
                    data[i + 1] = isMip0 ? (byte)0 : (byte)255;
                    data[i + 2] = 0;
                    data[i + 3] = 255;
                }
                mipProbeTex.QueueUpload(mip, 0, data);
            }

            var flatNormal = new byte[64 * 64 * 4];
            var roughData = new byte[64 * 64 * 4];
            for (var i = 0; i < flatNormal.Length; i += 4)
            {
                flatNormal[i] = 128; flatNormal[i + 1] = 128; flatNormal[i + 2] = 255; flatNormal[i + 3] = 255;
                roughData[i] = 0; roughData[i + 1] = 230; roughData[i + 2] = 0; roughData[i + 3] = 255;
            }
            normalTex.QueueUpload(0, 0, flatNormal);
            mrTex.QueueUpload(0, 0, roughData);
            device.RegisterBindless(mipProbeTex);
            device.RegisterBindless(normalTex);
            device.RegisterBindless(mrTex);

            var pool = new MeshPool();
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
            var materials = new MaterialTable();
            var receiverWall = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.75f, 0.75f, 0.75f, 1f),
                NormalTex = MaterialRecord.Texture(normalTex),
                MrTex = MaterialRecord.Texture(mrTex),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var emitterWall = materials.Add(new MaterialRecord
            {
                BaseColorFactor = Vector4.One,
                BaseColorTex = MaterialRecord.Texture(mipProbeTex),
                NormalTex = MaterialRecord.Texture(normalTex),
                MrTex = MaterialRecord.Texture(mrTex),
                EmissiveTex = MaterialRecord.Texture(mipProbeTex),
                EmissiveAndRoughness = new Vector4(2f, 2f, 2f, 1f)
            });

            var opaque = new GpuScene(6);
            for (var axis = 0; axis < 3; axis++)
            {
                foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
                {
                    var (size, center) = (new Vector3(5f), Vector3.Zero);
                    size[axis] = 0.4f;
                    center[axis] = side * 2.2f;
                    var transform = Matrix4.CreateScale(size) * Matrix4.CreateTranslation(center);
                    opaque.AddInstance(in transform, in box, axis == 2 && side > 0f ? emitterWall : receiverWall);
                }
            }

            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials,
                Lights = lights, Textures = [mipProbeTex, normalTex, mrTex]
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 0f, 1.5f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 0f, -2f));

            var pixels = new byte[Size * Size * 4];
            for (var f = 0; f < 32; f++)
            {
                var commands = device.BeginFrame();
                renderer.RenderFrame(commands, scene, camera, Size, Size);
                if (f == 31) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                device.EndFrame();
            }

            double sumR = 0, sumG = 0;
            var count = 0;
            for (var y = Size / 4; y < Size * 3 / 4; y++)
            for (var x = Size / 4; x < Size * 3 / 4; x++)
            {
                var idx = (y * Size + x) * 4;
                sumR += pixels[idx];
                sumG += pixels[idx + 1];
                count++;
            }
            var meanR = sumR / count;
            var meanG = sumG / count;
            output.WriteLine($"{quality} textured bounce: R={meanR:F1}, G={meanG:F1}");
            Assert.True(meanG > 30, $"Expected coarse green mip bounce on receiver wall, got R={meanR:F1}, G={meanG:F1}.");
            Assert.True(meanG > meanR * 3.0, $"Bounce sampled MIP 0 red instead of coarser green mip (R={meanR:F1}, G={meanG:F1}).");
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }

    private static void InClosedRoom(int samples, float glowBehind, float glowElsewhere, float ambient,
        Action<ReferenceRenderer3D, Func<int, double>> check, bool addLight = false)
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
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "PathTracedTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            using var renderer = new ReferenceRenderer3D(device)
            {
                Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.PathTraced
            };
            Assert.SkipUnless(renderer.SupportsRayTracing, "The device has no ray queries.");
            renderer.Atmosphere.Enabled = false;

            var pool = new MeshPool();
            var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
            var materials = new MaterialTable();
            uint Gray(float glow) => materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f), EmissiveAndRoughness = new Vector4(glow, glow, glow, 1f)
            });
            var (glowing, other) = (Gray(glowBehind), Gray(glowElsewhere));
            var opaque = new GpuScene(6);
            for (var axis = 0; axis < 3; axis++)
            {
                foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
                {
                    var (size, center) = (new Vector3(5f), Vector3.Zero);
                    size[axis] = 0.4f;
                    center[axis] = side * 2.2f;
                    var transform = Matrix4.CreateScale(size) * Matrix4.CreateTranslation(center);
                    opaque.AddInstance(in transform, in box, axis == 2 && side > 0f ? glowing : other);
                }
            }
            var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = ambient };
            if (addLight) lights.AddPointLight(new Vector3(0.5f, 1.2f, 0.5f), 10f, Vector3.One, 8f);
            using var scene = new Scene3DData
            {
                MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials,
                Lights = lights, Textures = []
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 0f, 1.5f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(65f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0.4f, 0.3f, -2f));

            check(renderer, Render);
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
            return;

            // The mean green of the picture's middle.
            double Render(int frames)
            {
                var pixels = new byte[Size * Size * 4];
                for (var f = 1; f <= frames; f++)
                {
                    var commands = device.BeginFrame();
                    renderer.RenderFrame(commands, scene, camera, Size, Size);
                    if (f == frames) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                    device.EndFrame();
                }
                var sum = 0;
                for (var y = Size / 4; y < Size * 3 / 4; y++)
                for (var x = Size / 4; x < Size * 3 / 4; x++)
                    sum += pixels[(y * Size + x) * 4 + 1];
                return sum / (Size * Size / 4.0);
            }
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
