using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Cook;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using Sundex.Reactive;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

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
            Assert.True(stats.PrevVisibleDrawn + stats.NewlyVisibleDrawn > 0, "Expected drawn instances");

            // Turn around in one frame. The ball was never visible, so only the newly visible list can draw it.
            camera.LookAt(new Vector3(0f, 6f, 6f));
            var pixels = new byte[size * size * 4];
            {
                var start = Stopwatch.GetTimestamp();
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, size, size);
                var beforeWait = Stopwatch.GetTimestamp();
                device.ReadPixels(new Box2i(0, 0, size, size), pixels);
                var wait = Stopwatch.GetElapsedTime(beforeWait).TotalMilliseconds;
                device.EndFrame();
                // ReadPixels waits for the GPU to draw the frame, which is no work of the CPU's.
                Assert.InRange(device.LastFrameCpuMs, double.Epsilon, Stopwatch.GetElapsedTime(start).TotalMilliseconds - wait / 2);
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
    [InlineData(128, 128, 0)]
    [InlineData(513, 300, 7)]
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

    /// <summary>
    ///     Opaque depth-only shaders omit the fragment stage, and glTF shadow culling in Mode 2 culls casters whose
    ///     shadow cannot reach the camera frustum in cascades 0..2 while keeping casters between the sun and frustum
    ///     and keeping all casters in cascade 3.
    /// </summary>
    [Fact]
    public void ShadowReceiverCulling_CullsUnreachableGltfCasters_And_KeepsUpwindCasters()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;

        var prevValidation = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), Title = "Render3DShadowReceivers", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);

            using var shaders = new Render3DShaders(device.Capabilities.SupportsTaskShaders);
            Assert.Null(shaders.DepthOpaque.Bundle.FindEntryPoint(ShaderStage.Fragment));
            Assert.Null(shaders.DepthOpaqueMesh.Bundle.FindEntryPoint(ShaderStage.Fragment));
            Assert.NotNull(shaders.Depth.Bundle.FindEntryPoint(ShaderStage.Fragment));
            Assert.NotNull(shaders.DepthMesh.Bundle.FindEntryPoint(ShaderStage.Fragment));

            using var scene = new Scene3DData
            {
                MeshPool = new MeshPool(),
                OpaqueScene = new GpuScene(16),
                TransparentScene = new GpuScene(16),
                Materials = new MaterialTable(),
                Lights = new LightTable(),
                Textures = []
            };
            var plain = scene.Materials.Add(new MaterialRecord());
            // Four distinct meshes so each instance occupies its own batch (0..3).
            Vector3[] positions =
            [
                new(0f, 5f, -5f),     // 0: inside camera frustum
                new(12f, 5f, -6f),    // 1: right of frustum, downwind of sun -> shadow misses frustum
                new(-10f, 15f, -10f), // 2: left/above frustum, upwind of sun -> shadow enters frustum
                new(0f, 5f, 6f)       // 3: behind camera, downwind of sun -> shadow misses frustum
            ];
            for (var i = 0; i < positions.Length; i++)
            {
                var mesh = scene.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
                scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(positions[i]), mesh, plain);
            }

            var camera = new PerspectiveCamera(new Vector3(0f, 5f, 0f), new Vector2i(64, 64))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0f, 5f, -10f));
            var sunDir = Vector3.Normalize(new Vector3(0.6f, -0.8f, 0.2f));

            using var cascades = new ShadowCascades();
            cascades.Update(camera.Position, camera.Front, sunDir, 0b1111u);
            var receiversOn = ShadowReceivers3D.For(camera.GetVPMatrix(), camera.Position, camera.Front, camera.NearPlane,
                cascades.LightViewProjections, sunDir, culledCascades: 3, margin: 1f);
            var receiversOff = ShadowReceivers3D.For(camera.GetVPMatrix(), camera.Position, camera.Front, camera.NearPlane,
                cascades.LightViewProjections, sunDir, culledCascades: 0, margin: 1f);

            using var culling = new CullingPipeline3D(shaders, device.Capabilities.SupportsMeshShaders, device.Capabilities.SupportsTaskShaders);
            var onCounts = RunCascadeCull(device, scene, culling, cascades, receiversOn);
            var offCounts = RunCascadeCull(device, scene, culling, cascades, receiversOff);

            // With receiver culling off, all 4 instances lie inside cascades 1, 2, and 3.
            for (var c = 1; c < ShadowCascades.CascadeCount; c++)
                for (var i = 0; i < 4; i++)
                    Assert.Equal(1u, offCounts[c][i]);

            // With receiver culling on, cascades 1 and 2 cull downwind casters (1, 3) and keep in-frustum (0) and upwind (2).
            for (var c = 1; c <= 2; c++)
            {
                Assert.Equal(1u, onCounts[c][0]);
                Assert.Equal(0u, onCounts[c][1]);
                Assert.Equal(1u, onCounts[c][2]);
                Assert.Equal(0u, onCounts[c][3]);
            }
            // Cascade 3 is never receiver-culled.
            for (var i = 0; i < 4; i++)
                Assert.Equal(1u, onCounts[3][i]);

            // End-to-end render with ShadowReceiverCulling on and null-FS opaque depth path stays validation-clean.
            scene.Lights.SunDirection = sunDir;
            scene.Lights.SunIntensity = 3f;
            using var renderer = new ReferenceRenderer3D(device)
            {
                ShadowReceiverCulling = true,
                LastCascadeUpdateInterval = 1
            };
            for (var f = 0; f < 3; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 64, 64);
                device.EndFrame();
            }

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevValidation;
        }

        static uint[][] RunCascadeCull(IGraphicsDevice device, Scene3DData scene, CullingPipeline3D culling,
            ShadowCascades cascades, in ShadowReceivers3D receivers)
        {
            var batchCount = 4;
            var readbacks = new ReadbackBuffer[ShadowCascades.CascadeCount];
            for (var c = 0; c < ShadowCascades.CascadeCount; c++)
                readbacks[c] = new ReadbackBuffer(batchCount * sizeof(uint));
            try
            {
                for (var f = 0; f < 5; f++)
                {
                    var cmd = device.BeginFrame();
                    if (f == 0)
                    {
                        scene.MeshPool.SyncToGpu(cmd);
                        scene.OpaqueScene.SyncToGpu(cmd);
                        culling.Prepare(cmd, scene, 64, 64);
                        culling.ResetLists(cmd);
                        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
                        {
                            var data = new CullingPipeline3D.CullData { Receivers = receivers };
                            CullingPipeline3D.ExtractPlanes(cascades.LightViewProjections[c], ref data);
                            culling.Cull(cmd, CullingPipeline3D.CullFrustum, scene.OpaqueScene, culling.Opaque,
                                culling.Cascades[c], data, (uint)c);
                            cmd.CopyToReadback(culling.Cascades[c].Counters!, 0, readbacks[c], readbacks[c].ByteSize);
                        }
                    }
                    device.EndFrame();
                }

                var result = new uint[ShadowCascades.CascadeCount][];
                for (var c = 0; c < ShadowCascades.CascadeCount; c++)
                {
                    result[c] = new uint[batchCount];
                    Assert.True(readbacks[c].TryRead(MemoryMarshal.AsBytes(result[c].AsSpan()), out _));
                }
                return result;
            }
            finally
            {
                foreach (var rb in readbacks) rb.Dispose();
            }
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

    private static readonly Lazy<ShaderBundle> HiZMipReadShader = new(() =>
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("sundex-hiz-read-").FullName, "hiz_read.slang");
        File.WriteAllText(path, """
            [[vk::binding(2, 0)]] Texture2D<float> Source;
            [[vk::binding(3, 0)]] RWStructuredBuffer<float> Values;
            struct ReadPush { uint Width; uint Height; uint Mip; uint Offset; };
            [[vk::push_constant]] ConstantBuffer<ReadPush> Push;

            [shader("compute")]
            [numthreads(8, 8, 1)]
            void computeMain(uint2 id : SV_DispatchThreadID)
            {
                if (id.x < Push.Width && id.y < Push.Height)
                    Values[Push.Offset + id.y * Push.Width + id.x] = Source.Load(int3(int2(id), int(Push.Mip)));
            }
            """);
        return ShaderBundleCompiler.Compile(path, new ShaderCompileOptions { VulkanOnly = true });
    });

    [StructLayout(LayoutKind.Sequential)]
    private struct HiZMipReadPush
    {
        public uint Width, Height, Mip, Offset;
    }

    /// <summary>
    ///     Multi-mip LDS <see cref="CullingPipeline3D.BuildHiZ" /> matches the exact conservative farthest-depth
    ///     reference at every mip level down to 1×1 for square, non-square, strip, and 3-pass pyramid dimensions.
    /// </summary>
    [Theory]
    [InlineData(1920, 1055)]
    [InlineData(1280, 720)]
    [InlineData(16, 1)]
    [InlineData(1, 16)]
    [InlineData(1, 1)]
    [InlineData(2048, 1024)]
    public void BuildHiZ_MultiMipLds_MatchesExactReferenceAcrossAllMips(int depthWidth, int depthHeight)
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;

        var prevValidation = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(32, 32), Title = "HiZBuildTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var shaders = new Render3DShaders(device.Capabilities.SupportsTaskShaders);
            using var culling = new CullingPipeline3D(shaders, device.Capabilities.SupportsMeshShaders, device.Capabilities.SupportsTaskShaders);
            using var readShader = new Shader(null, "hiz_read", HiZMipReadShader.Value);
            var readPipe = new ComputePipeline(readShader);

            // Deterministic pseudo-random reversed-Z depths in [0.001, 0.999], plus sharp minima at edges/corners.
            var srcData = new float[depthWidth * depthHeight];
            for (var y = 0; y < depthHeight; y++)
            for (var x = 0; x < depthWidth; x++)
            {
                var h = unchecked((uint)(x * 73856093 ^ y * 19349663 ^ 0x9E3779B9));
                h = unchecked((h ^ (h >> 16)) * 0x45D9F3Bu);
                h ^= h >> 16;
                srcData[y * depthWidth + x] = 0.001f + (h & 0xFFFFu) * (0.998f / 65535f);
            }
            srcData[srcData.Length - 1] = 0.0005f;

            var hizWidth = 1 << Math.Max(0, (int)Math.Log2(Math.Max(1, depthWidth)));
            var hizHeight = 1 << Math.Max(0, (int)Math.Log2(Math.Max(1, depthHeight)));
            var mipLevels = (int)Math.Log2(Math.Max(hizWidth, hizHeight)) + 1;

            // Compute exact CPU reference for all mips.
            var expectedMips = new float[mipLevels][];
            var mipOffsets = new int[mipLevels];
            var totalTexels = 0;
            {
                var m0 = new float[hizWidth * hizHeight];
                var scaleX = (float)depthWidth / hizWidth;
                var scaleY = (float)depthHeight / hizHeight;
                for (var y = 0; y < hizHeight; y++)
                for (var x = 0; x < hizWidth; x++)
                {
                    var loX = (int)(x * scaleX);
                    var loY = (int)(y * scaleY);
                    var hiX = Math.Min((int)MathF.Ceiling((x + 1) * scaleX), depthWidth) - 1;
                    var hiY = Math.Min((int)MathF.Ceiling((y + 1) * scaleY), depthHeight) - 1;
                    var farthest = 1f;
                    for (var sy = loY; sy <= hiY; sy++)
                    for (var sx = loX; sx <= hiX; sx++)
                        farthest = MathF.Min(farthest, srcData[sy * depthWidth + sx]);
                    m0[y * hizWidth + x] = farthest;
                }
                expectedMips[0] = m0;
                mipOffsets[0] = 0;
                totalTexels += m0.Length;

                for (var mip = 1; mip < mipLevels; mip++)
                {
                    var sw = Math.Max(1, hizWidth >> (mip - 1));
                    var sh = Math.Max(1, hizHeight >> (mip - 1));
                    var dw = Math.Max(1, hizWidth >> mip);
                    var dh = Math.Max(1, hizHeight >> mip);
                    var prev = expectedMips[mip - 1];
                    var curr = new float[dw * dh];
                    for (var y = 0; y < dh; y++)
                    for (var x = 0; x < dw; x++)
                    {
                        var ax = Math.Min(x * 2, sw - 1);
                        var ay = Math.Min(y * 2, sh - 1);
                        var bx = Math.Min(x * 2 + 1, sw - 1);
                        var by = Math.Min(y * 2 + 1, sh - 1);
                        curr[y * dw + x] = MathF.Min(
                            MathF.Min(prev[ay * sw + ax], prev[ay * sw + bx]),
                            MathF.Min(prev[by * sw + ax], prev[by * sw + bx]));
                    }
                    expectedMips[mip] = curr;
                    mipOffsets[mip] = totalTexels;
                    totalTexels += curr.Length;
                }
            }

            using var depth = new GPUTexture
            {
                Width = depthWidth,
                Height = depthHeight,
                Format = TextureFormat.R32Float,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            depth.QueueUpload(0, 0, MemoryMarshal.AsBytes(srcData.AsSpan()));

            using var hiz = new GPUTexture
            {
                Width = hizWidth,
                Height = hizHeight,
                Format = TextureFormat.R32Float,
                Usage = TextureUsage.Storage | TextureUsage.Sampled,
                MipLevels = mipLevels,
                MipmapMode = MipmapMode.Disabled
            };
            using var gpuValues = new GpuOnlyBuffer(BufferUsage.Storage, totalTexels * sizeof(float));
            using var readback = new ReadbackBuffer(totalTexels * sizeof(float));

            for (var f = 0; f < 5; f++)
            {
                var cmd = device.BeginFrame();
                if (f == 0)
                {
                    culling.BuildHiZ(cmd, depth, hiz);
                    cmd.SetComputePipeline(readPipe);
                    cmd.SetTexture(2, hiz, Sampler.NearestClamp);
                    cmd.SetStorageBuffer(3, gpuValues, writable: true);
                    for (var mip = 0; mip < mipLevels; mip++)
                    {
                        var mw = Math.Max(1, hizWidth >> mip);
                        var mh = Math.Max(1, hizHeight >> mip);
                        cmd.PushConstants(new HiZMipReadPush
                        {
                            Width = (uint)mw,
                            Height = (uint)mh,
                            Mip = (uint)mip,
                            Offset = (uint)mipOffsets[mip]
                        });
                        cmd.Dispatch((mw + 7) / 8, (mh + 7) / 8);
                    }
                    cmd.CopyToReadback(gpuValues, 0, readback, readback.ByteSize);
                }
                device.EndFrame();
            }

            var actual = new float[totalTexels];
            Assert.True(readback.TryRead(MemoryMarshal.AsBytes(actual.AsSpan()), out _));
            for (var mip = 0; mip < mipLevels; mip++)
            {
                var expected = expectedMips[mip];
                var off = mipOffsets[mip];
                for (var i = 0; i < expected.Length; i++)
                {
                    Assert.True(actual[off + i] == expected[i],
                        $"HiZ mismatch at {depthWidth}x{depthHeight} mip {mip} index {i}: expected {expected[i]:G9}, got {actual[off + i]:G9}");
                }
            }

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevValidation;
        }
    }
}
