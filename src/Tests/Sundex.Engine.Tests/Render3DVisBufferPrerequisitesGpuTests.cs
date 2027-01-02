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
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

/// <summary>What the visibility buffer builds on: integer attachments, the culled LOD records and the pipeline switch.</summary>
[Collection("VulkanGpu")]
public class Render3DVisBufferPrerequisitesGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);

        public void AssertClean()
        {
            var problems = Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => $"[{e.Level}] {e.RenderMessage()}").ToList();
            Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));
        }
    }

    /// <summary>Runs <paramref name="body" /> with sync validation on and fails when it logs anything.</summary>
    internal static void RunOnGpu(int size, Action<IGraphicsDevice> body)
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var previousValidation = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(size, size), Title = "Render3DVisBuffer", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using (var device = backend.CreateDevice(window, logger)) body(device);
            sink.AssertClean();
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }

    internal static uint[] Read(ReadbackBuffer buffer)
    {
        var words = new uint[buffer.ByteSize / sizeof(uint)];
        Assert.True(buffer.TryRead(MemoryMarshal.AsBytes(words.AsSpan()), out _), "The readback isn't ready.");
        return words;
    }

    /// <summary>Cleared and drawn values above 2^24 arrive as they are, and an integer target refuses to resolve.</summary>
    [Fact]
    public void IntegerTarget_ClearsAndDrawsExactValues()
    {
        var folder = Directory.CreateTempSubdirectory("sundex-integer-target-");
        try
        {
            var drawPath = Path.Combine(folder.FullName, "draw.slang");
            File.WriteAllText(drawPath, """
                [shader("vertex")]
                float4 vertexMain(uint id : SV_VertexID) : SV_Position
                {
                    return float4(float2((id << 1) & 2, id & 2) * 2.0 - 1.0, 0.0, 1.0);
                }

                [shader("fragment")]
                uint2 fragmentMain(float4 position : SV_Position) : SV_Target0
                {
                    if (position.x > 4.0) discard;
                    return uint2(0xF1000001u, 16777217u);
                }
                """);
            var readPath = Path.Combine(folder.FullName, "read.slang");
            File.WriteAllText(readPath, """
                [[vk::binding(2, 0)]] Sampler2D<uint2> Source;
                [[vk::binding(3, 0)]] RWStructuredBuffer<uint2> Values;

                [shader("compute")]
                [numthreads(8, 8, 1)]
                void computeMain(uint3 id : SV_DispatchThreadID)
                {
                    Values[id.y * 8u + id.x] = Source.Load(int3(int2(id.xy), 0));
                }
                """);
            using var draw = new Shader(null, "draw", ShaderBundleCompiler.Compile(drawPath));
            using var read = new Shader(null, "read", ShaderBundleCompiler.Compile(readPath, new ShaderCompileOptions { VulkanOnly = true }));

            RunOnGpu(8, device =>
            {
                using var target = Target(1);
                using var values = new GpuOnlyBuffer(BufferUsage.Storage, 8 * 8 * 2 * sizeof(uint));
                using var readback = new ReadbackBuffer(values.Capacity);
                var drawPipeline = new Pipeline(new PipelineDescription(draw, [], BlendMode.Opaque));
                var readPipeline = new ComputePipeline(read);
                // Both fit in a float, whose bits are something else than the number.
                var clear = new Vector4(3_000_000_000f, 16_777_218f, 0f, 0f);

                var commands = device.BeginFrame();
                commands.BeginPass(Pass(new ColorAttachment(target, clear)));
                commands.SetPipeline(drawPipeline);
                commands.Draw(3);
                commands.EndPass();
                commands.SetComputePipeline(readPipeline);
                commands.SetTexture(2, target, Sampler.NearestClamp);
                commands.SetStorageBuffer(3, values, writable: true);
                commands.Dispatch(1);
                commands.CopyToReadback(values, 0, readback, readback.ByteSize);
                device.EndFrame();
                for (var i = 0; i < 3; i++)
                {
                    device.BeginFrame();
                    device.EndFrame();
                }

                var words = Read(readback);
                for (var i = 0; i < 64; i++)
                {
                    var expected = i % 8 < 4 ? (0xF1000001u, 16_777_217u) : (3_000_000_000u, 16_777_218u);
                    Assert.Equal(expected, (words[i * 2], words[i * 2 + 1]));
                }

                using var multisampled = Target(4);
                commands = device.BeginFrame();
                Assert.Throws<ArgumentException>(() => commands.BeginPass(Pass(new ColorAttachment(multisampled, Vector4.Zero, Resolve: target))));
                device.EndFrame();
            });
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        static GPUTexture Target(int samples) => new()
        {
            Width = 8, Height = 8, Format = TextureFormat.Rg32Uint, Samples = samples,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
        };

        static PassDescription Pass(ColorAttachment color)
        {
            var colors = new ColorAttachments();
            colors[0] = color;
            return new PassDescription { Colors = colors, ColorCount = 1 };
        }
    }

    /// <summary>
    ///     After both cull phases, every instance the main view draws has the batch and morph it is drawn with, though shadow
    ///     cascades drew it with others and transparent instances share its index. Holds as the scene grows.
    /// </summary>
    [Fact]
    public void InstanceFrameMeta_HoldsWhatTheMainViewDraws() => RunOnGpu(32, device =>
    {
        using var scene = new Scene3DData
        {
            MeshPool = new MeshPool(), OpaqueScene = new GpuScene(16), TransparentScene = new GpuScene(16),
            Materials = new MaterialTable(), Lights = new LightTable(), Textures = []
        };
        var solid = scene.Materials.Add(new MaterialRecord());
        var cutout = scene.Materials.Add(new MaterialRecord { AlphaMode = MaterialAlphaMode.Mask });
        var glass = scene.Materials.Add(new MaterialRecord { AlphaMode = MaterialAlphaMode.Blend });
        var levels = new MeshHandle[3];
        for (var i = 0; i < levels.Length; i++) levels[i] = scene.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        scene.Lods.Link(levels[0], levels[1], 0.06f);
        scene.Lods.Link(levels[1], levels[2], 0.03f);
        void AddInstances(int count)
        {
            // Near to far in two rows, along -Z and along -X.
            for (var i = 0; i < count; i++)
            {
                var along = -3f - i * 0.25f;
                scene.OpaqueScene.AddInstance(i % 2 == 0 ? Matrix4.CreateTranslation(i % 7 - 3f, 0f, along) : Matrix4.CreateTranslation(along, 0f, i % 7 - 3f),
                    levels[0], i % 3 == 0 ? cutout : solid);
            }
        }
        AddInstances(400);
        for (var i = 0; i < 64; i++)
            scene.TransparentScene.AddInstance(Matrix4.CreateTranslation(0f, 0f, -5f - i), levels[2], glass);

        using var shaders = new Render3DShaders(false);
        using var culling = new CullingPipeline3D(shaders, false, false);
        using var depth = new GPUTexture
        {
            Width = 32, Height = 32, Format = TextureFormat.Depth32Float,
            Usage = TextureUsage.DepthTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
        };

        // Which way the camera looks. It turns until it sees both rows, so one is previously visible and the other newly visible.
        CheckFrame(new Vector3(0f, 0f, -1f), wantPrevVisible: false);
        CheckFrame(new Vector3(0f, 0f, -1f), wantPrevVisible: true, wantNewlyVisible: false);
        CheckFrame(new Vector3(-1f, 0f, -1f), wantPrevVisible: true);
        var capacity = culling.InstanceFrameMeta!.Capacity;
        AddInstances(1200);
        CheckFrame(new Vector3(-1f, 0f, 0f), wantPrevVisible: false);
        Assert.True(culling.InstanceFrameMeta!.Capacity > capacity);

        var commands = device.BeginFrame();
        culling.Prepare(commands, scene, 32, 32);
        device.EndFrame();
        Assert.Null(culling.InstanceFrameMeta);

        void CheckFrame(Vector3 front, bool wantPrevVisible, bool wantNewlyVisible = true)
        {
            var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(32, 32)) { NearPlane = 0.1f, FieldOfViewY = MathHelper.DegreesToRadians(100f) };
            camera.LookAt(front);
            var projection = camera.GetProjectionMatrix();
            var view = new CullingPipeline3D.CullData
            {
                View = camera.GetViewMatrix(), Proj = new Vector4(projection.M11, projection.M22, 0.1f, 0f),
                LodCamera = new Vector4(Vector3.Zero, projection.M22)
            };
            CullingPipeline3D.ExtractPlanes(camera.GetVPMatrix(), ref view);
            // A cascade that sees everything, at the coarsest level.
            var shadow = new CullingPipeline3D.CullData { HiZ = new Vector4(0f, 0f, 0f, 1000f), LodCamera = view.LodCamera };
            CullingPipeline3D.ExtractPlanes(Matrix4.CreateOrthographicOffCenter(-1000f, 1000f, -1000f, 1000f, 3000f, -1000f), ref shadow);

            var commands = device.BeginFrame();
            scene.MeshPool.SyncToGpu(commands);
            scene.OpaqueScene.SyncToGpu(commands);
            scene.TransparentScene.SyncToGpu(commands);
            culling.Prepare(commands, scene, 32, 32, instanceFrameMeta: true);
            culling.ResetLists(commands);
            culling.Cull(commands, CullingPipeline3D.CullPrevVisible, scene.OpaqueScene, culling.Opaque, culling.PrevVisible, view);
            culling.Cull(commands, CullingPipeline3D.CullFrustum, scene.OpaqueScene, culling.Opaque, culling.Cascades[0], shadow);
            // Nothing drawn, so nothing is hidden.
            commands.BeginPass(new PassDescription { Depth = new DepthAttachment(depth, Clear: 0f) });
            commands.EndPass();
            culling.BuildHiZ(commands, depth);
            view.HiZ = new Vector4(culling.HiZ!.Width, culling.HiZ.Height, culling.HiZ.MipLevels, 0f);
            culling.Cull(commands, CullingPipeline3D.CullNewlyVisible, scene.OpaqueScene, culling.Opaque, culling.NewlyVisible, view);
            culling.Cull(commands, CullingPipeline3D.CullFrustumAndHiZ, scene.TransparentScene, culling.TransparentBatches, culling.Transparent, view);

            using var meta = Copy(commands, culling.InstanceFrameMeta!);
            using var batches = Copy(commands, culling.Opaque.Batches, culling.Opaque.BatchCount * 4 * sizeof(uint));
            using var transparentCount = Copy(commands, culling.Transparent.Counters!);
            DrawList[] lists = [culling.PrevVisible, culling.NewlyVisible, culling.Cascades[0]];
            var ids = lists.Select(list => Copy(commands, list.InstanceIds!)).ToArray();
            var counters = lists.Select(list => Copy(commands, list.Counters!)).ToArray();
            device.EndFrame();
            for (var i = 0; i < 3; i++)
            {
                device.BeginFrame();
                device.EndFrame();
            }

            var records = Read(meta);
            var batchWords = Read(batches);
            var drawn = new Dictionary<uint, uint>[lists.Length];
            for (var list = 0; list < lists.Length; list++)
            {
                drawn[list] = [];
                var idWords = Read(ids[list]);
                var counts = Read(counters[list]);
                for (var batch = 0; batch < culling.Opaque.BatchCount; batch++)
                    for (var slot = 0u; slot < counts[batch]; slot++)
                    {
                        var id = idWords[batchWords[batch * 4] + slot];
                        drawn[list].Add(id & 0xFFFFFFu, (uint)batch << 8 | id >> 24);
                    }
                ids[list].Dispose();
                counters[list].Dispose();
            }

            Assert.Equal(wantPrevVisible, drawn[0].Count > 0);
            Assert.Equal(wantNewlyVisible, drawn[1].Count > 0);
            Assert.Empty(drawn[0].Keys.Intersect(drawn[1].Keys));
            Assert.True(Read(transparentCount)[0] > 0 || front.Z >= 0f, "Expected transparent instances in view.");
            var main = drawn[0].Concat(drawn[1]).ToDictionary();
            foreach (var (instance, record) in main) Assert.Equal(record, records[instance]);
            // Without these the check above would prove little.
            Assert.Contains(main, pair => drawn[2][pair.Key] != pair.Value);
            Assert.Contains(main.Values, record => (record & 0xFFu) is > 0u and < 255u);
            Assert.True(main.Values.Select(record => record >> 8).Distinct().Count() >= 4, "Expected several levels of detail.");
        }

        static ReadbackBuffer Copy(ICommandList commands, GpuBuffer source, int bytes = 0)
        {
            var readback = new ReadbackBuffer(bytes == 0 ? source.Capacity : bytes);
            commands.CopyToReadback(source, 0, readback, readback.ByteSize);
            return readback;
        }
    });

    /// <summary>
    ///     <c>SUNDEX_OPAQUE_PIPELINE=visbuf</c> leaves frames that it can't do yet to Forward+, which draws the same as ever, reads
    ///     its statistics back for the others, and can be switched off again while running.
    /// </summary>
    [Fact]
    public void VisibilityBufferMode_FallsBackToTheSameFrame_AndReadsStatsBack()
    {
        const int size = 160;
        var frames = new byte[3][];
        var previous = SundexEnvironment.OpaquePipeline;
        try
        {
            string?[] modes = [null, "forward", "visbuf"];
            for (var i = 0; i < modes.Length; i++)
            {
                SundexEnvironment.OpaquePipeline = modes[i];
                var pixels = frames[i] = new byte[size * size * 4];
                var visible = modes[i] != "forward";
                RunOnGpu(size, device =>
                {
                    using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
                    using var renderer = new ReferenceRenderer3D(device) { Samples = 2, RtGiQuality = RtGiQuality.Off, AmbientOcclusion = true };
                    Assert.Equal(visible ? OpaquePipelineMode.VisibilityBuffer : OpaquePipelineMode.ForwardPlus, renderer.OpaquePipeline);
                    var camera = new PerspectiveCamera(new Vector3(0f, 3.2f, 11.5f), new Vector2i(size, size)) { NearPlane = 0.1f };
                    camera.LookAt(new Vector3(0f, 2.2f, 0f));
                    void Render(int count, byte[]? into = null)
                    {
                        for (var f = 0; f < count; f++)
                        {
                            var commands = device.BeginFrame();
                            renderer.RenderFrame(commands, scene, camera, size, size, dt: 0f);
                            if (into is not null && f == count - 1) device.ReadPixels(new Box2i(0, 0, size, size), into);
                            device.EndFrame();
                        }
                    }
                    void CheckActive(bool active)
                    {
                        Render(4);
                        var stats = renderer.LastVisBufferStats;
                        Assert.Equal(active, renderer.VisBufferActive);
                        Assert.Equal(active, renderer.VisBufferStatsBuffer is not null);
                        Assert.Equal(active ? size * size : 0u, stats.InteriorPixels + stats.EdgePixels + stats.ForwardFallbackPixels + stats.SkyPixels);
                        Assert.Equal(active, stats.InteriorPixels > 0u);
                    }

                    Render(5, pixels);
                    CheckActive(false);
                    renderer.Samples = 8;
                    CheckActive(false);
                    renderer.Samples = 4;
                    CheckActive(visible);
                    renderer.Samples = 1;
                    CheckActive(visible);
                    renderer.ScreenSpaceGi = true;
                    CheckActive(visible);
                    renderer.ScreenSpaceGi = false;
                    CheckActive(visible);
                    if (renderer.SupportsRayTracing)
                    {
                        renderer.RtGiQuality = RtGiQuality.CacheOnly;
                        CheckActive(visible);
                        renderer.RtGiQuality = RtGiQuality.FinalGatherHalfRes;
                        CheckActive(visible);
                        renderer.RtGiQuality = RtGiQuality.Off;
                    }
                    renderer.OpaquePipeline = OpaquePipelineMode.ForwardPlus;
                    CheckActive(false);
                });
            }
        }
        finally
        {
            SundexEnvironment.OpaquePipeline = previous;
        }

        Assert.True(frames[0].Distinct().Count() > 50, "Expected a rendered picture.");
        Assert.Equal(frames[0], frames[1]);
        Assert.Equal(frames[0], frames[2]);
    }
}
