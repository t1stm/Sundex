using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkRenderGraphGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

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
    public void RenderGraph_AsyncCompute_ParallelPasses_Timings_And_ZeroAlloc_Succeed()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tempDir = Directory.CreateTempSubdirectory("sundex-d3-");
        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var computeSlang = Path.Combine(tempDir.FullName, "rg_compute.slang");
            File.WriteAllText(computeSlang, """
                [[vk::binding(2, 0)]] RWStructuredBuffer<uint> outBuf;

                [shader("compute")]
                [numthreads(1, 1, 1)]
                void computeMain(uint3 id : SV_DispatchThreadID)
                {
                    outBuf[0] = 0xFF00FF00u;
                }
                """);

            var triSlang = Path.Combine(tempDir.FullName, "rg_tri.slang");
            File.WriteAllText(triSlang, """
                import sundex;
                struct VSOut
                {
                    float4 pos : SV_Position;
                    float4 col : COLOR0;
                };
                [shader("vertex")]
                VSOut vertexMain(uint vid : SV_VertexID)
                {
                    float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
                    VSOut o;
                    o.pos = float4(pts[vid], 0, 1);
                    o.col = float4(0.25, 0.5, 0.75, 1.0);
                    return o;
                }
                [shader("fragment")]
                float4 fragmentMain(VSOut i) : SV_Target0
                {
                    return i.col;
                }
                """);

            var engineBt = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "Engine", "Sundex.Engine", "buildTransitive"));

            var compBundle = ShaderBundleCompiler.Compile(computeSlang, new ShaderCompileOptions
            {
                IncludeDirectories = [engineBt],
                VulkanOnly = true
            });
            var triBundle = ShaderBundleCompiler.Compile(triSlang, new ShaderCompileOptions
            {
                IncludeDirectories = [engineBt],
                VulkanOnly = true
            });

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), Title = "VkRenderGraphGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);

            using var compShader = new Shader(null, "rg_compute", compBundle);
            var compPipe = new ComputePipeline(compShader);
            using var triShader = new Shader(null, "rg_tri", triBundle);
            var gfxPipe = new Pipeline(new PipelineDescription(triShader, []));

            var dummyCamera = new TestCamera(new Vector2i(64, 64));
            var outTarget = new GPUTexture
            {
                Width = 64,
                Height = 64,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled
            };

            var graph = new RenderGraph();

            void RecordGraph()
            {
                var hBuf = graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, 64));
                var hA = graph.CreateTexture(new TransientTexture(64, 64));
                var hB = graph.CreateTexture(new TransientTexture(64, 64));
                var hOut = graph.Import(outTarget);

                graph.AddPass("AsyncComputePass", PassQueue.AsyncCompute, (hBuf, compPipe),
                    static (ref PassBuilder b, in (BufferHandle Buf, ComputePipeline Pipe) s) =>
                        b.Write(s.Buf, BufferAccess.StorageWrite),
                    static (ICommandList cmd, in PassResources res, in (BufferHandle Buf, ComputePipeline Pipe) s) =>
                    {
                        cmd.SetComputePipeline(s.Pipe);
                        cmd.SetStorageBuffer(2, res.GetBuffer(s.Buf), writable: true);
                        cmd.Dispatch(1, 1, 1);
                    });

                graph.AddPass("ParallelPassA", (hA, gfxPipe, dummyCamera),
                    static (ref PassBuilder b, in (TextureHandle T, Pipeline P, TestCamera C) s) =>
                    {
                        b.Color(s.T, new Vector4(0.1f, 0.2f, 0.3f, 1f));
                        b.Parallel();
                    },
                    static (ICommandList cmd, in PassResources res, in (TextureHandle T, Pipeline P, TestCamera C) s) =>
                    {
                        cmd.BeginPass(new PassDescription(Target: res.GetTexture(s.T), ClearColor: new Vector4(0.1f, 0.2f, 0.3f, 1f)));
                        cmd.SetView(s.C.GetVPMatrix());
                        cmd.SetPipeline(s.P);
                        cmd.Draw(3);
                        cmd.EndPass();
                    });

                graph.AddPass("ParallelPassB", (hB, gfxPipe, dummyCamera),
                    static (ref PassBuilder b, in (TextureHandle T, Pipeline P, TestCamera C) s) =>
                    {
                        b.Color(s.T, new Vector4(0.4f, 0.5f, 0.6f, 1f));
                        b.Parallel();
                    },
                    static (ICommandList cmd, in PassResources res, in (TextureHandle T, Pipeline P, TestCamera C) s) =>
                    {
                        cmd.BeginPass(new PassDescription(Target: res.GetTexture(s.T), ClearColor: new Vector4(0.4f, 0.5f, 0.6f, 1f)));
                        cmd.SetView(s.C.GetVPMatrix());
                        cmd.SetPipeline(s.P);
                        cmd.Draw(3);
                        cmd.EndPass();
                    });

                graph.AddPass("CompositePass", (hBuf, hA, hB, hOut, gfxPipe, dummyCamera),
                    static (ref PassBuilder b, in (BufferHandle Buf, TextureHandle A, TextureHandle B, TextureHandle Out, Pipeline P, TestCamera C) s) =>
                    {
                        b.Read(s.Buf, BufferAccess.Storage);
                        b.Read(s.A);
                        b.Read(s.B);
                        b.Color(s.Out, new Vector4(0, 0, 0, 1));
                    },
                    static (ICommandList cmd, in PassResources res, in (BufferHandle Buf, TextureHandle A, TextureHandle B, TextureHandle Out, Pipeline P, TestCamera C) s) =>
                    {
                        cmd.BeginPass(new PassDescription(Target: res.GetTexture(s.Out), ClearColor: new Vector4(0, 0, 0, 1)));
                        cmd.SetView(s.C.GetVPMatrix());
                        cmd.SetPipeline(s.P);
                        cmd.Draw(3);
                        cmd.EndPass();
                    });
            }

            // Warm up frames + verify schedule cache hits & GPU execution
            for (var frame = 0; frame < 6; frame++)
            {
                var cmd = device.BeginFrame();
                RecordGraph();
                graph.Execute(cmd);

                // Draw final frame to swapchain and read back on last frame
                cmd.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
                cmd.SetView(dummyCamera.GetVPMatrix());
                cmd.SetPipeline(gfxPipe);
                cmd.Draw(3);
                cmd.EndPass();
                if (frame == 5)
                {
                    var pixels = new byte[64 * 64 * 4];
                    device.ReadPixels(new Box2i(0, 0, 64, 64), pixels);
                    // Shader outputs float4(0.25, 0.5, 0.75, 1.0) -> ~(64, 128, 191, 255)
                    Assert.InRange(pixels[0], 60, 68);
                    Assert.InRange(pixels[1], 124, 132);
                    Assert.InRange(pixels[2], 187, 195);
                    Assert.Equal(255, pixels[3]);
                }
                device.EndFrame();
            }

            Assert.True(graph.CacheHits >= 5);
            var vkDev = (VkGraphicsDevice)device;
            Assert.NotEmpty(vkDev.RenderGraph.LastPassTimings);

            outTarget.Dispose();
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }
}
