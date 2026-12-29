using System.Collections.Concurrent;
using System.Globalization;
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
public class Render3DSharcCacheGpuTests(ITestOutputHelper output)
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class GpuHarness : IDisposable
    {
        private readonly IReadOnlySet<string> _previousValidation;
        private readonly NativeWindow _window;
        private readonly Logger _logger;
        private readonly CaptureSink _sink = new();

        public IGraphicsDevice Device { get; }
        public ReferenceRenderer3D Renderer { get; }
        public int Size { get; }

        public GpuHarness(int size, string title, RtGiQuality quality)
        {
            Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                              !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
                "No display server available for Vulkan GPU test.");
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");

            Size = size;
            _previousValidation = SundexEnvironment.VulkanValidation;
            SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
            try
            {
                _logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(_sink).CreateLogger();
                var settings = new NativeWindowSettings { ClientSize = new Vector2i(size, size), Title = title, StartVisible = false };
                backend.ConfigureWindow(settings);
                _window = new NativeWindow(settings);
                Device = backend.CreateDevice(_window, _logger);
                Renderer = new ReferenceRenderer3D(Device)
                {
                    Samples = 1,
                    AutoExposure = false,
                    Exposure = 1f,
                    BloomIntensity = 0f,
                    RtGiQuality = quality
                };
                if (!Renderer.SupportsRayTracing)
                {
                    Dispose();
                    Assert.Skip("The device has no ray queries.");
                }
                Renderer.Atmosphere.Enabled = false;
            }
            catch
            {
                SundexEnvironment.VulkanValidation = _previousValidation;
                throw;
            }
        }

        public void RenderFrame(Scene3DData scene, PerspectiveCamera camera, float dt = 1f / 60f, byte[]? readback = null)
        {
            var commands = Device.BeginFrame();
            Renderer.RenderFrame(commands, scene, camera, Size, Size, dt);
            if (readback is not null) Device.ReadPixels(new Box2i(0, 0, Size, Size), readback);
            Device.EndFrame();
        }

        public void AssertNoValidationWarnings()
        {
            var problems = _sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning)
                .Select(e => e.RenderMessage())
                .ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }

        public void Dispose()
        {
            try
            {
                Renderer?.Dispose();
                Device?.Dispose();
                _window?.Dispose();
                _logger?.Dispose();
            }
            finally
            {
                SundexEnvironment.VulkanValidation = _previousValidation;
            }
        }
    }

    private static double Luma(byte[] pixels, int width, int x, int y)
    {
        var idx = (y * width + x) * 4;
        return 0.2126 * pixels[idx] + 0.7152 * pixels[idx + 1] + 0.0722 * pixels[idx + 2];
    }

    private static (double Mean, double Min, double Max) RoiLumaStats(byte[] pixels, int width, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        var min = double.MaxValue;
        var max = double.MinValue;
        var count = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            var l = Luma(pixels, width, x, y);
            sum += l;
            if (l < min) min = l;
            if (l > max) max = l;
            count++;
        }
        return (sum / count, min, max);
    }

    private static (double Mean, double StdDev, double RelStdDev, double MaxStep, double PeakToPeak) SeriesStats(IReadOnlyList<double> values)
    {
        var mean = values.Average();
        var variance = values.Average(v => (v - mean) * (v - mean));
        var stdDev = Math.Sqrt(variance);
        var relStdDev = mean > 1e-6 ? stdDev / mean : 0.0;
        double maxStep = 0;
        for (var i = 1; i < values.Count; i++)
            maxStep = Math.Max(maxStep, Math.Abs(values[i] - values[i - 1]));
        var peakToPeak = values.Max() - values.Min();
        return (mean, stdDev, relStdDev, maxStep, peakToPeak);
    }

    /// <summary>
    ///     Static-camera temporal stability: after convergence (frames 40-60), per-cell MSME must lock down GI luminance
    ///     tightly instead of drifting at a fixed EMA noise floor.
    /// </summary>
    [Theory]
    [InlineData(RtGiQuality.CacheOnly)]
    [InlineData(RtGiQuality.FinalGatherFullRes)]
    [InlineData(RtGiQuality.PathTraced)]
    public void StaticCamera_TemporalStability_LocksDownAfterConvergence(RtGiQuality quality)
    {
        const int size = 128;
        const int totalFrames = 60;
        const int measureStart = 40;
        using var harness = new GpuHarness(size, $"SharcStaticStability_{quality}", quality);

        var pool = new MeshPool();
        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var materials = new MaterialTable();
        var diffuseWall = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.55f, 0.55f, 0.55f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.95f)
        });
        var emissiveBack = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f),
            EmissiveAndRoughness = new Vector4(1.4f, 1.4f, 1.4f, 1f)
        });

        var opaque = new GpuScene(6);
        for (var axis = 0; axis < 3; axis++)
        {
            foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
            {
                var (scale, center) = (new Vector3(5f), Vector3.Zero);
                scale[axis] = 0.4f;
                center[axis] = side * 2.2f;
                var transform = Matrix4.CreateScale(scale) * Matrix4.CreateTranslation(center);
                opaque.AddInstance(in transform, in box, axis == 2 && side > 0f ? emissiveBack : diffuseWall);
            }
        }

        using var scene = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(1),
            Materials = materials,
            Lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f },
            Textures = []
        };
        var camera = new PerspectiveCamera(new Vector3(0f, 0f, 1.4f), new Vector2i(size, size))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(65f),
            NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(0.25f, 0.2f, -2.0f));

        var pixels = new byte[size * size * 4];
        var frameMeans = new List<double>(totalFrames - measureStart + 1);
        var roiW = size / 2;
        var roiH = size / 2;
        var pixelSeries = new List<double[]>(totalFrames - measureStart + 1);

        for (var f = 1; f <= totalFrames; f++)
        {
            var capture = f >= measureStart;
            harness.RenderFrame(scene, camera, 1f / 60f, capture ? pixels : null);
            if (!capture) continue;

            var roi = RoiLumaStats(pixels, size, size / 4, size / 4, size * 3 / 4, size * 3 / 4);
            frameMeans.Add(roi.Mean);

            var sample = new double[roiW * roiH];
            var idx = 0;
            for (var y = size / 4; y < size * 3 / 4; y++)
            for (var x = size / 4; x < size * 3 / 4; x++)
                sample[idx++] = Luma(pixels, size, x, y);
            pixelSeries.Add(sample);
        }

        var stats = SeriesStats(frameMeans);
        double pixelStdSum = 0;
        var pixelCount = pixelSeries[0].Length;
        for (var i = 0; i < pixelCount; i++)
        {
            var mean = pixelSeries.Average(s => s[i]);
            pixelStdSum += Math.Sqrt(pixelSeries.Average(s => (s[i] - mean) * (s[i] - mean)));
        }
        var meanPixelStd = pixelStdSum / pixelCount;

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{quality} static frames {measureStart}-{totalFrames}: mean={stats.Mean:F2}, frameStd={stats.StdDev:F3} ({stats.RelStdDev * 100.0:F3}%), maxStep={stats.MaxStep:F3}, peakToPeak={stats.PeakToPeak:F3}, meanPixelStd={meanPixelStd:F3}"));

        Assert.True(stats.Mean > 20.0, $"{quality}: indirect room illumination is unexpectedly dark ({stats.Mean:F2}).");
        var maxRelStd = quality == RtGiQuality.CacheOnly ? 0.015 : 0.02;
        Assert.True(stats.RelStdDev < maxRelStd,
            $"{quality}: temporal relative std-dev {stats.RelStdDev * 100.0:F2}% exceeded {maxRelStd * 100.0:F1}% threshold.");
        harness.AssertNoValidationWarnings();
    }

    /// <summary>
    ///     Shadow-edge anchor-free stability: a hard shadow boundary splits LOD 0 voxels across a diffuse wall in CacheOnly.
    ///     Over 120 steady frames (evaluating frames 40-120), anchor-free averaging must show zero slow pulsing or step jumps.
    /// </summary>
    [Fact]
    public void ShadowEdge_CacheOnly_HasNoAnchorPulsing()
    {
        const int size = 192;
        const int totalFrames = 120;
        const int measureStart = 40;
        using var harness = new GpuHarness(size, "SharcShadowEdgeStability", RtGiQuality.CacheOnly);
        harness.Renderer.RtLightShadows = true;
        harness.Renderer.RtLightShadowSoftness = 0f;
        harness.Renderer.RtCacheDirectLight = true;

        var pool = new MeshPool();
        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var materials = new MaterialTable();
        var wallMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.95f)
        });
        var occluderMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.15f, 0.15f, 0.15f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.95f)
        });

        var opaque = new GpuScene(8);
        void Place(Vector3 scale, Vector3 center, uint mat)
        {
            var transform = Matrix4.CreateScale(scale) * Matrix4.CreateTranslation(center);
            opaque.AddInstance(in transform, in box, mat);
        }

        // Closed 10 x 4 x 10 m room (inner faces: X in [-5, 5], Y in [0, 4], Z in [-5, 5]).
        Place(new Vector3(10.6f, 0.4f, 10.6f), new Vector3(0f, -0.2f, 0f), wallMat);  // Floor
        Place(new Vector3(10.6f, 0.4f, 10.6f), new Vector3(0f, 4.2f, 0f), wallMat);   // Ceiling
        Place(new Vector3(0.4f, 4.4f, 10.6f), new Vector3(-5.2f, 2f, 0f), wallMat);   // Left wall
        Place(new Vector3(0.4f, 4.4f, 10.6f), new Vector3(5.2f, 2f, 0f), wallMat);    // Right wall
        Place(new Vector3(10.6f, 4.4f, 0.4f), new Vector3(0f, 2f, -5.2f), wallMat);   // Viewed front wall
        Place(new Vector3(10.6f, 4.4f, 0.4f), new Vector3(0f, 2f, 5.2f), wallMat);    // Back wall
        // Sharp vertical occluder outside the camera frustum casting a crisp shadow edge down the middle of the front wall (X ~= 0).
        Place(new Vector3(0.2f, 4.0f, 3.0f), new Vector3(-2.5f, 2f, -0.5f), occluderMat);

        var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
        lights.AddPointLight(new Vector3(-4.5f, 2.0f, 1.5f), 25f, Vector3.One, 180f);

        using var scene = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(1),
            Materials = materials,
            Lights = lights,
            Textures = []
        };
        var camera = new PerspectiveCamera(new Vector3(0.0f, 2.0f, 2.0f), new Vector2i(size, size))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(60f),
            NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(0.0f, 2.0f, -5.0f));

        var pixels = new byte[size * size * 4];
        var litMeans = new List<double>(totalFrames - measureStart + 1);
        var edgeMeans = new List<double>(totalFrames - measureStart + 1);
        var shadowMeans = new List<double>(totalFrames - measureStart + 1);

        for (var f = 1; f <= totalFrames; f++)
        {
            var capture = f >= measureStart;
            harness.RenderFrame(scene, camera, 1f / 60f, capture ? pixels : null);
            if (!capture) continue;

            litMeans.Add(RoiLumaStats(pixels, size, 16, 64, 48, 128).Mean);
            edgeMeans.Add(RoiLumaStats(pixels, size, 72, 64, 120, 128).Mean);
            shadowMeans.Add(RoiLumaStats(pixels, size, 136, 64, 176, 128).Mean);
        }

        var litStats = SeriesStats(litMeans);
        var edgeStats = SeriesStats(edgeMeans);
        var shadowStats = SeriesStats(shadowMeans);
        var edgeTail = SeriesStats(edgeMeans.Skip(20).ToList());
        var shadowTail = SeriesStats(shadowMeans.Skip(20).ToList());

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"CacheOnly shadow-edge frames {measureStart}-{totalFrames}: lit={litStats.Mean:F2} (±{litStats.RelStdDev * 100:F3}%), edge={edgeStats.Mean:F2} (std={edgeStats.StdDev:F3}, {edgeStats.RelStdDev * 100:F3}%, tail60-120={edgeTail.RelStdDev * 100:F3}%, maxStep={edgeStats.MaxStep:F3}, p2p={edgeStats.PeakToPeak:F3}), shadow={shadowStats.Mean:F2} (std={shadowStats.StdDev:F3}, {shadowStats.RelStdDev * 100:F3}%, tail60-120={shadowTail.RelStdDev * 100:F3}%, maxStep={shadowStats.MaxStep:F3}, p2p={shadowStats.PeakToPeak:F3})"));

        Assert.True(litStats.Mean > shadowStats.Mean + 20.0,
            $"Expected a sharp shadow contrast across the viewed wall (lit={litStats.Mean:F2}, shadow={shadowStats.Mean:F2}).");
        Assert.True(shadowStats.Mean > 8.0,
            $"Expected visible bounce GI in the shadowed side of the wall ({shadowStats.Mean:F2}).");
        Assert.True(edgeStats.RelStdDev < 0.02 && edgeTail.RelStdDev < 0.015,
            $"Shadow-edge temporal std-dev too high (40-120={edgeStats.RelStdDev * 100:F2}%, 60-120={edgeTail.RelStdDev * 100:F2}%), indicating pulsing.");
        Assert.True(edgeStats.MaxStep < 0.5,
            $"Shadow-edge frame-to-frame step jump too large ({edgeStats.MaxStep:F3} levels).");
        Assert.True(edgeStats.PeakToPeak < 4.0,
            $"Shadow-edge peak-to-peak drift too large ({edgeStats.PeakToPeak:F2} levels).");
        Assert.True(shadowStats.RelStdDev < 0.025 && shadowTail.RelStdDev < 0.015 && shadowStats.MaxStep < 0.5 && shadowStats.PeakToPeak < 4.0,
            $"Shadow-side GI stability degraded (40-120={shadowStats.RelStdDev * 100:F2}%, 60-120={shadowTail.RelStdDev * 100:F2}%, maxStep={shadowStats.MaxStep:F3}, p2p={shadowStats.PeakToPeak:F2}).");
        harness.AssertNoValidationWarnings();
    }

    /// <summary>
    ///     Walking LOD-boundary smoothness: walking smoothly from 20 m to 4 m across the 16 m (LOD 2 -> 1) and
    ///     8 m (LOD 1 -> 0) cache boundaries must exhibit zero black flashes or sharp frame-to-frame luminance spikes.
    /// </summary>
    [Theory]
    [InlineData(RtGiQuality.CacheOnly)]
    [InlineData(RtGiQuality.PathTraced)]
    public void WalkingAcrossLodBoundaries_HasNoFlashesOrSpikes(RtGiQuality quality)
    {
        const int size = 128;
        const int warmupFrames = 32;
        const int walkSteps = 64;
        const float startZ = 20f;
        const float endZ = 4f;
        using var harness = new GpuHarness(size, $"SharcLodWalk_{quality}", quality);

        var pool = new MeshPool();
        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var materials = new MaterialTable();
        var diffuseMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.95f)
        });
        var emissiveCeiling = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f),
            EmissiveAndRoughness = new Vector4(1.6f, 1.6f, 1.6f, 1f)
        });

        var opaque = new GpuScene(6);
        void Place(Vector3 scale, Vector3 center, uint mat)
        {
            var transform = Matrix4.CreateScale(scale) * Matrix4.CreateTranslation(center);
            opaque.AddInstance(in transform, in box, mat);
        }

        // Long uniform hall: width 16 m, height 8 m, length 28 m (far wall inner face at Z = 0).
        Place(new Vector3(16.8f, 0.4f, 28.8f), new Vector3(0f, -0.2f, 14f), diffuseMat);       // Floor
        Place(new Vector3(16.8f, 0.4f, 28.8f), new Vector3(0f, 8.2f, 14f), emissiveCeiling);   // Uniform glowing ceiling
        Place(new Vector3(0.4f, 8.8f, 28.8f), new Vector3(-8.2f, 4f, 14f), diffuseMat);        // Left wall
        Place(new Vector3(0.4f, 8.8f, 28.8f), new Vector3(8.2f, 4f, 14f), diffuseMat);         // Right wall
        Place(new Vector3(16.8f, 8.8f, 0.4f), new Vector3(0f, 4f, -0.2f), diffuseMat);         // Viewed far wall at Z = 0
        Place(new Vector3(16.8f, 8.8f, 0.4f), new Vector3(0f, 4f, 28.2f), diffuseMat);         // Back wall

        using var scene = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(1),
            Materials = materials,
            Lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f },
            Textures = []
        };

        var camera = new PerspectiveCamera(new Vector3(0f, 3.5f, startZ), new Vector2i(size, size))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(60f),
            NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(0f, 3.5f, 0f));

        for (var f = 0; f < warmupFrames; f++)
            harness.RenderFrame(scene, camera);

        var pixels = new byte[size * size * 4];
        var walkMeans = new List<double>(walkSteps);
        var minRoiPixel = double.MaxValue;
        var maxStepAt16m = 0.0;
        var maxStepAt8m = 0.0;

        for (var step = 0; step < walkSteps; step++)
        {
            var t = step / (float)(walkSteps - 1);
            var z = MathHelper.Lerp(startZ, endZ, t);
            camera.Position = new Vector3(0f, 3.5f, z);
            camera.LookAt(new Vector3(0f, 3.5f, 0f));

            harness.RenderFrame(scene, camera, 1f / 60f, pixels);
            var roi = RoiLumaStats(pixels, size, size / 3, size / 3, size * 2 / 3, size * 2 / 3);
            walkMeans.Add(roi.Mean);
            if (roi.Min < minRoiPixel) minRoiPixel = roi.Min;

            if (step > 0)
            {
                var delta = Math.Abs(walkMeans[step] - walkMeans[step - 1]);
                if (z is >= 14f and <= 18f) maxStepAt16m = Math.Max(maxStepAt16m, delta);
                if (z is >= 6f and <= 10f) maxStepAt8m = Math.Max(maxStepAt8m, delta);
            }
        }

        var stats = SeriesStats(walkMeans);
        var minFrameMean = walkMeans.Min();
        var maxRelStep = stats.MaxStep / Math.Max(stats.Mean, 1e-6);

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{quality} LOD walk 20m->4m: mean={stats.Mean:F2}, minFrame={minFrameMean:F2}, minPixel={minRoiPixel:F1}, maxStep={stats.MaxStep:F2} ({maxRelStep * 100.0:F2}%), maxStep@16m={maxStepAt16m:F2}, maxStep@8m={maxStepAt8m:F2}"));

        Assert.True(stats.Mean > 25.0, $"{quality}: far wall is unexpectedly dark ({stats.Mean:F2}).");
        Assert.True(minFrameMean > stats.Mean * 0.70,
            $"{quality}: luminance dipped sharply while walking across LOD boundaries (min={minFrameMean:F2}, mean={stats.Mean:F2}).");
        Assert.True(minRoiPixel > 5.0,
            $"{quality}: detected black flash pixel in center ROI during LOD walk (minPixel={minRoiPixel:F1}).");
        Assert.True(maxRelStep < 0.08,
            $"{quality}: frame-to-frame luminance spike too high during LOD walk ({maxRelStep * 100.0:F2}%, maxStep={stats.MaxStep:F2}).");
        harness.AssertNoValidationWarnings();
    }

    /// <summary>
    ///     Fixed-point overflow &amp; multi-frame eviction stress: saturates AccumBounce / AccumDirect / AccumGuides /
    ///     AccumGradients with extreme HDR (&gt;= 64.0 radiance) at high path density, teleports far beyond eviction distance
    ///     across multiple tombstone cleanup cycles, and teleports back to verify zero NaN/Inf/wraparound corruption.
    /// </summary>
    [Fact]
    public void FixedPointOverflowAndEviction_RecoversCleanlyWithoutCorruption()
    {
        const int size = 128;
        using var harness = new GpuHarness(size, "SharcOverflowAndEvictionStress", RtGiQuality.PathTraced);
        harness.Renderer.RtCacheDirectLight = true;
        harness.Renderer.RtCacheGradients = true;
        harness.Renderer.RtPath = new RtPathSettings
        {
            Paths = 4,
            GuideChance = 0.5f,
            CacheFrom = 1,
            MaxHits = 4,
            Restir = true
        };

        var pool = new MeshPool();
        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var materials = new MaterialTable();
        var neutralWall = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.55f, 0.55f, 0.55f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.95f)
        });
        var extremeEmitter = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f),
            EmissiveAndRoughness = new Vector4(120f, 120f, 120f, 1f)
        });
        var moderateEmitter = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f),
            EmissiveAndRoughness = new Vector4(1.4f, 1.4f, 1.4f, 1f)
        });

        var opaque = new GpuScene(8);
        for (var axis = 0; axis < 3; axis++)
        {
            foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
            {
                if (axis == 2 && side > 0f) continue;
                var (scale, center) = (new Vector3(5f), Vector3.Zero);
                scale[axis] = 0.4f;
                center[axis] = side * 2.2f;
                var transform = Matrix4.CreateScale(scale) * Matrix4.CreateTranslation(center);
                opaque.AddInstance(in transform, in box, neutralWall);
            }
        }

        static Matrix4 BackWallTransform(bool active) =>
            Matrix4.CreateScale(5f, 5f, 0.4f) * Matrix4.CreateTranslation(0f, active ? 0f : -80f, 2.2f);

        var extremeActive = BackWallTransform(true);
        var moderateHidden = BackWallTransform(false);
        var extremeIdx = opaque.AddInstance(in extremeActive, in box, extremeEmitter);
        var moderateIdx = opaque.AddInstance(in moderateHidden, in box, moderateEmitter);

        var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f };
        lights.AddPointLight(new Vector3(0f, 1.3f, 0.5f), 20f, Vector3.One, 50000f);

        using var scene = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(1),
            Materials = materials,
            Lights = lights,
            Textures = []
        };

        var camera = new PerspectiveCamera(new Vector3(0f, 0f, 1.4f), new Vector2i(size, size))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(65f),
            NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(0.2f, 0.1f, -2.0f));

        static (double MeanLuma, double MinLuma, double MeanChromaSpread, double MaxChromaSpread) InspectNeutralRoi(byte[] px, int w)
        {
            double lumaSum = 0, spreadSum = 0;
            var minLuma = double.MaxValue;
            double maxSpread = 0;
            var count = 0;
            for (var y = w / 4; y < w * 3 / 4; y++)
            for (var x = w / 4; x < w * 3 / 4; x++)
            {
                var idx = (y * w + x) * 4;
                int r = px[idx], g = px[idx + 1], b = px[idx + 2];
                var l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                var spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                lumaSum += l;
                spreadSum += spread;
                if (l < minLuma) minLuma = l;
                if (spread > maxSpread) maxSpread = spread;
                count++;
            }
            return (lumaSum / count, minLuma, spreadSum / count, maxSpread);
        }

        // Phase A: Extreme HDR stress (120-nit emissive wall + 50,000 intensity point light, 4 paths/px).
        harness.Renderer.Exposure = 0.02f;
        var pixels = new byte[size * size * 4];
        for (var f = 0; f < 24; f++)
            harness.RenderFrame(scene, camera, 1f / 60f, f == 23 ? pixels : null);
        var hdrStats = InspectNeutralRoi(pixels, size);

        // Phase B: Teleport far away (> 300 m >> RT_CACHE_EVICT_MAX_DIST = 145 m) for 16 frames (4 tombstone cycles).
        camera.Position = new Vector3(0f, 0f, 320f);
        camera.LookAt(new Vector3(0f, 0f, 310f));
        for (var f = 0; f < 16; f++)
            harness.RenderFrame(scene, camera);

        // Phase C: Swap back to moderate neutral lighting, teleport back, and verify clean recovery.
        lights.Clear();
        var extremeHidden = BackWallTransform(false);
        var moderateActive = BackWallTransform(true);
        opaque.UpdateTransform(extremeIdx, in extremeHidden);
        opaque.UpdateTransform(moderateIdx, in moderateActive);
        lights.NoteChange(Vector3.Zero, 10f);
        harness.Renderer.Exposure = 1.0f;
        camera.Position = new Vector3(0f, 0f, 1.4f);
        camera.LookAt(new Vector3(0.2f, 0.1f, -2.0f));
        for (var f = 0; f < 32; f++)
            harness.RenderFrame(scene, camera, 1f / 60f, f == 31 ? pixels : null);
        var recoveredStats = InspectNeutralRoi(pixels, size);

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"HDR stress: mean={hdrStats.MeanLuma:F1}, min={hdrStats.MinLuma:F1}, meanChroma={hdrStats.MeanChromaSpread:F2}, maxChroma={hdrStats.MaxChromaSpread:F1} | post-eviction recovery: mean={recoveredStats.MeanLuma:F1}, min={recoveredStats.MinLuma:F1}, meanChroma={recoveredStats.MeanChromaSpread:F2}, maxChroma={recoveredStats.MaxChromaSpread:F1}"));

        Assert.True(hdrStats.MeanLuma > 15.0, $"Extreme HDR phase unexpectedly dark ({hdrStats.MeanLuma:F1}).");
        Assert.True(hdrStats.MinLuma > 2.0, $"Detected black/NaN dropout pixel during extreme HDR stress (min={hdrStats.MinLuma:F1}).");
        Assert.True(hdrStats.MeanChromaSpread < 12.0 && hdrStats.MaxChromaSpread < 45.0,
            $"Detected color wraparound corruption during extreme HDR stress (meanSpread={hdrStats.MeanChromaSpread:F2}, maxSpread={hdrStats.MaxChromaSpread:F1}).");

        Assert.True(recoveredStats.MeanLuma > 20.0, $"Post-eviction room failed to recover brightness ({recoveredStats.MeanLuma:F1}).");
        Assert.True(recoveredStats.MinLuma > 5.0, $"Detected black/NaN dropout pixel after eviction recovery (min={recoveredStats.MinLuma:F1}).");
        Assert.True(recoveredStats.MeanChromaSpread < 10.0 && recoveredStats.MaxChromaSpread < 35.0,
            $"Detected color corruption after eviction recovery (meanSpread={recoveredStats.MeanChromaSpread:F2}, maxSpread={recoveredStats.MaxChromaSpread:F1}).");
        harness.AssertNoValidationWarnings();
    }

    /// <summary>
    ///     Covers CacheOnly, FinalGatherHalfRes, FinalGatherFullRes, PathTraced (+ ReSTIR PT and non-ReSTIR),
    ///     RT_Reflections, and RT_GlossyReflections under Vulkan sync validation, verifying valid finite non-black GI
    ///     and correct SHaRC pass scheduling (RT_CacheResolve active; RT_CacheSparseUpdate only in CacheOnly;
    ///     legacy Seed/Evict/Update/Blocks passes absent).
    /// </summary>
    [Fact]
    public void AllRtModes_RenderValidFiniteGi_WithZeroSyncValidationWarnings()
    {
        const int size = 128;
        using var harness = new GpuHarness(size, "SharcAllRtModes", RtGiQuality.CacheOnly);

        var pool = new MeshPool();
        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var materials = new MaterialTable();
        var diffuseWall = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.55f, 0.55f, 0.55f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.9f)
        });
        var glossyMetal = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.85f, 0.85f, 0.9f, 1f),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.18f),
            MetallicFactor = 1f
        });
        var emissiveBack = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f),
            EmissiveAndRoughness = new Vector4(2.0f, 1.8f, 1.5f, 1f)
        });

        var opaque = new GpuScene(7);
        for (var axis = 0; axis < 3; axis++)
        {
            foreach (var side in (ReadOnlySpan<float>)[-1f, 1f])
            {
                var (scale, center) = (new Vector3(5f), Vector3.Zero);
                scale[axis] = 0.4f;
                center[axis] = side * 2.2f;
                var transform = Matrix4.CreateScale(scale) * Matrix4.CreateTranslation(center);
                opaque.AddInstance(in transform, in box, axis == 2 && side > 0f ? emissiveBack : diffuseWall);
            }
        }
        // Glossy metallic panel on the right half of the viewed front wall to exercise RT_Reflections and RT_GlossyReflections.
        var glossyTransform = Matrix4.CreateScale(2.0f, 3.2f, 0.1f) * Matrix4.CreateTranslation(1.0f, 0f, -1.92f);
        opaque.AddInstance(in glossyTransform, in box, glossyMetal);

        using var scene = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = new GpuScene(1),
            Materials = materials,
            Lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0f },
            Textures = []
        };
        var camera = new PerspectiveCamera(new Vector3(0f, 0f, 1.4f), new Vector2i(size, size))
        {
            FieldOfViewY = MathHelper.DegreesToRadians(65f),
            NearPlane = 0.1f
        };
        camera.LookAt(new Vector3(0f, 0f, -2.0f));

        var configs = new (string Label, RtGiQuality Quality, bool Restir, bool Glossy)[]
        {
            ("CacheOnly+Refl", RtGiQuality.CacheOnly, false, false),
            ("FinalGatherHalf+Refl+Glossy", RtGiQuality.FinalGatherHalfRes, false, true),
            ("FinalGatherFull+Refl+Glossy", RtGiQuality.FinalGatherFullRes, false, true),
            ("PathTraced(ReSTIR)+Refl+Glossy", RtGiQuality.PathTraced, true, true),
            ("PathTraced(NoReSTIR)+Refl+Glossy", RtGiQuality.PathTraced, false, true)
        };

        var pixels = new byte[size * size * 4];
        foreach (var cfg in configs)
        {
            harness.Renderer.RtGiQuality = cfg.Quality;
            harness.Renderer.RtReflections = true;
            harness.Renderer.RtGlossyReflections = cfg.Glossy;
            harness.Renderer.RtPath = new RtPathSettings { Restir = cfg.Restir };
            harness.Renderer.ResetTemporalHistory();
            harness.Renderer.RtCache?.RequestClear();

            for (var f = 0; f < 20; f++)
                harness.RenderFrame(scene, camera, 1f / 60f, f == 19 ? pixels : null);

            var diffuseRoi = RoiLumaStats(pixels, size, 16, 32, 56, 96);
            var glossyRoi = RoiLumaStats(pixels, size, 72, 32, 112, 96);
            var passes = harness.Device.LastPassTimings.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{cfg.Label}: diffuseMean={diffuseRoi.Mean:F1} (min={diffuseRoi.Min:F1}), glossyMean={glossyRoi.Mean:F1} (min={glossyRoi.Min:F1}), passes={passes.Count}"));

            Assert.True(diffuseRoi.Mean > 15.0 && diffuseRoi.Min > 2.0,
                $"{cfg.Label}: diffuse GI unexpectedly dark or corrupted (mean={diffuseRoi.Mean:F1}, min={diffuseRoi.Min:F1}).");
            Assert.True(glossyRoi.Mean > 15.0 && glossyRoi.Min > 2.0,
                $"{cfg.Label}: glossy reflection unexpectedly dark or corrupted (mean={glossyRoi.Mean:F1}, min={glossyRoi.Min:F1}).");

            if (passes.Count > 0)
            {
                Assert.Contains("RT_CacheResolve", passes);
                Assert.DoesNotContain("RT_CacheSeed", passes);
                Assert.DoesNotContain("RT_CacheEvict", passes);
                Assert.DoesNotContain("RT_CacheUpdate", passes);
                Assert.DoesNotContain("RT_CacheBlocks", passes);

                if (cfg.Quality == RtGiQuality.CacheOnly)
                {
                    Assert.Contains("RT_CacheSparseUpdate", passes);
                }
                else
                {
                    Assert.DoesNotContain("RT_CacheSparseUpdate", passes);
                    Assert.Contains("RT_Reflections", passes);
                    if (cfg.Glossy)
                        Assert.Contains("RT_GlossyReflections", passes);
                }
            }
        }

        harness.AssertNoValidationWarnings();
    }
}
