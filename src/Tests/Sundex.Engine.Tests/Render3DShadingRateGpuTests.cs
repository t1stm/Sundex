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
public class Render3DShadingRateGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>
    ///     A moving camera looks at boxes on a floor under a lamp. Variable rate shading has to shade the smooth floor in
    ///     blocks, and leave the picture as good as unchanged, the boxes' edges included.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void VariableRateShading_SharesColorsWithoutChangingThePicture(int samples)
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
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "ShadingRateTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            var full = Render(device, samples, coarse: false);
            var shared = Render(device, samples, coarse: true);

            long sum = 0;
            var visible = 0;
            for (var i = 0; i < full.Length; i++)
            {
                if (i % 4 == 3) continue;
                var difference = Math.Abs(full[i] - shared[i]);
                sum += difference;
                if (difference > 12) visible++;
            }
            var mean = sum / (Size * Size * 3.0);
            var (blocksFull, blocksShared) = (EqualBlocks(full), EqualBlocks(shared));
            output.WriteLine($"mean difference {mean:F3}, {visible} visible, equal blocks {blocksFull} -> {blocksShared} of {Size * Size / 4}");
            Assert.True(mean < 1.0, "The picture changed.");
            Assert.True(visible < Size * Size * 3 / 1000, "Parts of the picture changed visibly.");
            // The MSAA resolve blends neighbouring pixels, so the blocks don't show there.
            if (samples == 1) Assert.True(blocksShared > blocksFull * 1.5, "No pixels share a color.");
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
            Assert.True(problems.Count == 0, string.Join('\n', problems));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }

    private static int EqualBlocks(byte[] pixels)
    {
        var count = 0;
        for (var y = 0; y < Size; y += 2)
        for (var x = 0; x < Size; x += 2)
        {
            var top = pixels.AsSpan((y * Size + x) * 4, 8);
            var bottom = pixels.AsSpan(((y + 1) * Size + x) * 4, 8);
            if (top.SequenceEqual(bottom) && top[..4].SequenceEqual(top[4..])) count++;
        }
        return count;
    }

    private static byte[] Render(IGraphicsDevice device, int samples, bool coarse)
    {
        using var renderer = new ReferenceRenderer3D(device)
        {
            Samples = samples, AutoExposure = false, BloomIntensity = 0f, RtGiQuality = RtGiQuality.Off, VariableRateShading = coarse,
            // The visibility buffer shades glTF in compute, which has no shading rate.
            OpaquePipeline = OpaquePipelineMode.ForwardPlus
        };
        Assert.SkipUnless(renderer.SupportsVariableRateShading, "The device has no variable rate shading.");
        renderer.Atmosphere.Enabled = false;

        var pool = new MeshPool();
        var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(40f, 0.4f, 40f));
        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(0.6f, 0.6f, 0.6f));
        var opaque = new GpuScene(32);
        var materials = new MaterialTable();
        var gray = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.4f, 0.4f, 0.4f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
        });
        var floorTransform = Matrix4.CreateTranslation(0f, -0.2f, 0f);
        opaque.AddInstance(in floorTransform, in floor, gray);
        for (var x = -4; x <= 4; x += 2)
        for (var z = -4; z <= 0; z += 2)
        {
            var transform = Matrix4.CreateRotationY(x + z) * Matrix4.CreateTranslation(x, 0.3f, z);
            opaque.AddInstance(in transform, in box, gray);
        }
        var lights = new LightTable { SunIntensity = 0f, AmbientIntensity = 0.02f };
        lights.AddPointLight(new Vector3(0f, 3f, 1f), 14f, new Vector3(1f, 0.8f, 0.5f), 150f);
        using var scene = new Scene3DData
        {
            MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(1), Materials = materials, Lights = lights, Textures = []
        };

        var pixels = new byte[Size * Size * 4];
        const int frames = 24;
        for (var f = 0; f < frames; f++)
        {
            var camera = new PerspectiveCamera(new Vector3(f * 0.05f, 4f, 7f), new Vector2i(Size, Size))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f), NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(f * 0.03f, 0f, 0f));
            var commands = device.BeginFrame();
            renderer.RenderFrame(commands, scene, camera, Size, Size);
            if (f == frames - 1) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
            device.EndFrame();
        }
        return pixels;
    }
}
