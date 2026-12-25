using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Render3D;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DCullingMeshletTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning)
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    /// <summary>
    ///     1M synthetic instances: culling tests every one, culls by frustum and by occlusion, and an object behind
    ///     the camera, never visible before, appears on the very frame a 180° turn brings it into view. Runs on task
    ///     and mesh shaders, and with them disabled.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoPhaseCulling_1MInstances_And_FastCameraTurn_NoPopping(bool disableMeshShaders)
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;

        var prevValidation = SundexEnvironment.VulkanValidation;
        var prevDisable = SundexEnvironment.DisabledFeatures;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        SundexEnvironment.DisabledFeatures = disableMeshShaders ? new HashSet<string> { "mesh-shader" } : new HashSet<string>();
        try
        {
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

            const int size = 128;
            const int instanceCount = 1_000_000;
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(size, size), Title = "Render3DCulling", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var scene = ProceduralSceneBuilder.BuildSyntheticScene(instanceCount);
            // A glowing green ball behind the starting view, above the field.
            var green = scene.Materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0f, 1f, 0f, 1f),
                EmissiveAndRoughness = new Vector4(0f, 20f, 0f, 0.5f)
            });
            scene.OpaqueScene.AddInstance(Matrix4.CreateScale(2f) * Matrix4.CreateTranslation(0f, 6f, 6f), scene.MeshPool.Meshes[1], green);
            using var renderer = new ReferenceRenderer3D(device) { BloomIntensity = 0f };
            Assert.Equal(!disableMeshShaders && device.Capabilities.SupportsMeshShaders, renderer.UsesMeshShaders);

            var camera = new PerspectiveCamera(new Vector3(0f, 6f, 0f), new Vector2i(size, size)) { NearPlane = 0.1f };
            camera.LookAt(new Vector3(0f, 3f, -10f));
            for (var f = 0; f < 6; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, size, size);
                device.EndFrame();
            }

            var stats = renderer.LastCullingStats;
            Assert.Equal((uint)scene.OpaqueScene.InstanceCount, stats.Tested);
            Assert.True(stats.FrustumCulled > 0, $"Expected frustum culling, got {stats.FrustumCulled}");
            Assert.True(stats.OcclusionCulled > 0, $"Expected occlusion culling, got {stats.OcclusionCulled}");
            Assert.True(stats.Phase1Drawn + stats.Phase2Drawn > 0, "Expected drawn instances");

            // Turn around in one frame. The ball was never visible, so only phase 2 can draw it.
            camera.LookAt(new Vector3(0f, 6f, 6f));
            var pixels = new byte[size * size * 4];
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, size, size);
                device.ReadPixels(new Box2i(0, 0, size, size), pixels);
                device.EndFrame();
            }

            var center = (size / 2 * size + size / 2) * 4;
            Assert.True(pixels[center + 1] > 200 && pixels[center] < 120 && pixels[center + 2] < 120,
                $"Expected the green ball at the center on the turn frame, got ({pixels[center]},{pixels[center + 1]},{pixels[center + 2]}).");
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.DisabledFeatures = prevDisable;
            SundexEnvironment.VulkanValidation = prevValidation;
        }
    }

    /// <summary>Task and mesh shaders and the vertex path draw the same frame.</summary>
    [Fact]
    public void MeshShaderAndVertexPaths_DrawTheSameFrame()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;

        var meshFrame = RenderCourtyard(disableMeshShaders: false, out var usedMesh);
        if (meshFrame is null || !usedMesh) return;
        var vertexFrame = RenderCourtyard(disableMeshShaders: true, out var usedMeshAgain)!;
        Assert.False(usedMeshAgain);

        long totalDifference = 0;
        for (var i = 0; i < meshFrame.Length; i++)
            totalDifference += Math.Abs(meshFrame[i] - vertexFrame[i]);
        var meanDifference = totalDifference / (double)meshFrame.Length;
        Assert.True(meanDifference < 1.0, $"Mean channel difference between the paths was {meanDifference:F3}.");
    }

    private static byte[]? RenderCourtyard(bool disableMeshShaders, out bool usedMeshShaders)
    {
        usedMeshShaders = false;
        var prevDisable = SundexEnvironment.DisabledFeatures;
        SundexEnvironment.DisabledFeatures = disableMeshShaders ? new HashSet<string> { "mesh-shader" } : new HashSet<string>();
        try
        {
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            if (!backend.Probe(out _)) return null;
            const int size = 160;
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(size, size), Title = "Render3DPaths", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, new LoggerConfiguration().CreateLogger());
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
            using var renderer = new ReferenceRenderer3D(device);
            usedMeshShaders = renderer.UsesMeshShaders;

            var camera = new PerspectiveCamera(new Vector3(0f, 3.2f, 11.5f), new Vector2i(size, size)) { NearPlane = 0.1f };
            camera.LookAt(new Vector3(0f, 2.2f, 0f));
            var pixels = new byte[size * size * 4];
            for (var f = 0; f < 4; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, size, size, dt: 0f);
                if (f == 3) device.ReadPixels(new Box2i(0, 0, size, size), pixels);
                device.EndFrame();
            }
            return pixels;
        }
        finally
        {
            SundexEnvironment.DisabledFeatures = prevDisable;
        }
    }

    /// <summary>
    ///     Only batches with something in view get a dispatch, in batch order within each bucket, and a bucket with
    ///     nothing in view keeps one. The opaque bucket ends in the middle of a compute group.
    /// </summary>
    [Theory]
    [InlineData(100, 200, 3)]
    [InlineData(100, 200, 0)]
    [InlineData(70, 0, 5)]
    [InlineData(0, 64, 1)]
    public void Culling_DispatchesOnlyBatchesInView(int opaque, int masked, int visibleEvery)
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(32, 32), Title = "Render3DBatches", StartVisible = false };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, new LoggerConfiguration().CreateLogger());
        Assert.SkipUnless(device.Capabilities.SupportsMeshShaders, "Mesh shaders unavailable.");

        using var scene = new Scene3DData
        {
            MeshPool = new MeshPool(), OpaqueScene = new GpuScene(16), TransparentScene = new GpuScene(16),
            Materials = new MaterialTable(), Lights = new LightTable(), Textures = []
        };
        var plain = scene.Materials.Add(new MaterialRecord());
        var cutout = scene.Materials.Add(new MaterialRecord { AlphaMode = MaterialAlphaMode.Mask });
        var batchCount = opaque + masked;
        var expected = new List<uint>[] { [], [] };
        for (var i = 0; i < batchCount; i++)
        {
            var visible = visibleEvery > 0 && i % visibleEvery == 0;
            if (visible) expected[i < opaque ? 0 : 1].Add((uint)i);
            scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(visible ? 0f : 100f, 0f, -10f),
                scene.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f)), i < opaque ? plain : cutout);
        }
        if (opaque > 0 && expected[0].Count == 0) expected[0].Add(0);
        if (masked > 0 && expected[1].Count == 0) expected[1].Add((uint)opaque);

        using var shaders = new Render3DShaders(device.Capabilities.SupportsTaskShaders);
        using var culling = new CullingPipeline3D(shaders, true, device.Capabilities.SupportsTaskShaders);
        var data = new CullingPipeline3D.CullData();
        CullingPipeline3D.ExtractPlanes(Matrix4.CreateOrthographicOffCenter(-5f, 5f, -5f, 5f, 20f, 0f), ref data);
        using var counters = new ReadbackBuffer((batchCount * 2 + 2) * sizeof(uint));
        using var commands = new ReadbackBuffer(batchCount * SceneBatches.MeshCommandWords * sizeof(uint));
        for (var f = 0; f < 5; f++)
        {
            var cmd = device.BeginFrame();
            if (f == 0)
            {
                scene.OpaqueScene.SyncToGpu(cmd);
                culling.Prepare(cmd, scene, 32, 32);
                culling.ResetLists(cmd);
                culling.Cull(cmd, CullingPipeline3D.CullFrustum, scene.OpaqueScene, culling.Opaque, culling.Cascades[0], data);
                cmd.CopyToReadback(culling.Cascades[0].Counters!, 0, counters, counters.ByteSize);
                cmd.CopyToReadback(culling.Cascades[0].Commands!, 0, commands, commands.ByteSize);
            }
            device.EndFrame();
        }

        var counterWords = new uint[batchCount * 2 + 2];
        var commandWords = new uint[batchCount * SceneBatches.MeshCommandWords];
        Assert.True(counters.TryRead(MemoryMarshal.AsBytes(counterWords.AsSpan()), out _));
        Assert.True(commands.TryRead(MemoryMarshal.AsBytes(commandWords.AsSpan()), out _));
        for (var bucket = 0; bucket < 2; bucket++)
        {
            var (first, _) = culling.Opaque.Buckets[bucket];
            var count = (int)counterWords[batchCount * 2 + bucket];
            Assert.Equal(expected[bucket], counterWords.AsSpan(batchCount + first, count).ToArray());
            for (var i = 0; i < count; i++)
                Assert.Equal([1u, 1u, 1u], commandWords.AsSpan((first + i) * SceneBatches.MeshCommandWords, SceneBatches.MeshCommandWords).ToArray());
        }
    }

    [Fact]
    public void ArrangementBenchmark_1MInstances_WritesReport()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var nws = new NativeWindowSettings { ClientSize = new Vector2i(32, 32), Title = "D7Bench", StartVisible = false };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, new LoggerConfiguration().CreateLogger());

        var outPath = Path.Combine(Directory.CreateTempSubdirectory("sundex-bench-").FullName, "arrangement-benchmark.md");
        var results = ArrangementBenchmark.Run(device, outPath, instanceCount: 1_000_000);
        Assert.Equal(3, results.Count);
        Assert.True(File.Exists(outPath));
    }
}
