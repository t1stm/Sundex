using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Core;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Shaders;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkComputeIndirectGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

    [StructLayout(LayoutKind.Sequential)]
    private struct ParticleQuad : IVertexData
    {
        public Matrix4 Model;
        public Vector4 Color;

        public static void DescribeLayout(VertexBufferLayout layout) =>
            layout.Push(VertexFormat.Float, 4, columns: 4)
                  .Push(VertexFormat.Float, 4);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IndirectArgs
    {
        public uint IndexCount;
        public uint InstanceCount;
        public uint FirstIndex;
        public int VertexOffset;
        public uint FirstInstance;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParticleComputePush
    {
        public ulong StreamAddress;
        public uint Capacity;
        public uint Count;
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
    public void Compute_AoSoA64_And_IndirectCount_And_Readback_Match_Direct()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tempDir = Directory.CreateTempSubdirectory("sundex-d2-");
        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var computeSlang = Path.Combine(tempDir.FullName, "write_particles.slang");
            File.WriteAllText(computeSlang, """
                import sundex;

                struct PushData
                {
                    uint64_t StreamAddress;
                    uint Capacity;
                    uint Count;
                };
                [[vk::push_constant]] ConstantBuffer<PushData> Push;

                [[vk::binding(2)]] RWStructuredBuffer<uint> OutArgs;
                [[vk::binding(3)]] RWStructuredBuffer<uint> OutCount;

                void WriteVec4(uint attrPrefix, uint elemIdx, float4 v)
                {
                    uint b = sxComputeAddress(2u, 80u, 64u, 16u, attrPrefix, Push.Capacity, elemIdx);
                    uint* p = (uint*)Push.StreamAddress;
                    uint w = b >> 2u;
                    p[w + 0u] = asuint(v.x);
                    p[w + 1u] = asuint(v.y);
                    p[w + 2u] = asuint(v.z);
                    p[w + 3u] = asuint(v.w);
                }

                [shader("compute")]
                [numthreads(64, 1, 1)]
                void computeMain(uint3 tid : SV_DispatchThreadID)
                {
                    uint i = tid.x;
                    if (i >= Push.Count) return;

                    float x = float((i % 8u) * 16u);
                    float y = float((i / 8u) * 16u);
                    WriteVec4(0u,  i, float4(12.0, 0.0, 0.0, 0.0));
                    WriteVec4(16u, i, float4(0.0, 12.0, 0.0, 0.0));
                    WriteVec4(32u, i, float4(0.0, 0.0, 1.0, 0.0));
                    WriteVec4(48u, i, float4(x, y, 0.0, 1.0));
                    WriteVec4(64u, i, float4(float((i % 8u) + 1u) / 8.0, float((i / 8u) + 1u) / 8.0, 0.5, 1.0));

                    if (i == 0u)
                    {
                        OutArgs[0] = 6u;          // indexCount
                        OutArgs[1] = Push.Count;  // instanceCount
                        OutArgs[2] = 0u;          // firstIndex
                        OutArgs[3] = 0u;          // vertexOffset
                        OutArgs[4] = 0u;          // firstInstance
                        OutCount[0] = 1u;
                    }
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

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "VkComputeIndirectGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(Renderable).Assembly, typeof(Game).Assembly]);
            var instShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/instanced");
            using var compShader = new Shader(null, "write_particles", compBundle);

            const int count = 64;
            var posLayout = new VertexBufferLayout().Push(VertexFormat.Float, 3, location: 0);
            var instLayout = new VertexBufferLayout(VertexStepRate.Instance) { Arrangement = VertexArrangement.AoSoA, BlockSize = 64 };
            ParticleQuad.DescribeLayout(instLayout);

            var drawPipe = new Pipeline(new PipelineDescription(instShader, [posLayout, instLayout]));
            var compPipe = new ComputePipeline(compShader);

            using var posBuf = new GpuBuffer<Vector3>(BufferUsage.Vertex);
            posBuf.SetData([new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(0, 1, 0)]);
            using var idxBuf = new GpuBuffer<int>(BufferUsage.Index);
            idxBuf.SetData([0, 1, 2, 2, 3, 0]);

            // 1. CPU reference VertexStream<ParticleQuad> in AoSoA(64)
            using var cpuStream = new VertexStream<ParticleQuad>(VertexStepRate.Instance, VertexArrangement.AoSoA, 64);
            cpuStream.Resize(count);
            for (var i = 0; i < count; i++)
            {
                var x = (i % 8) * 16f;
                var y = (i / 8) * 16f;
                cpuStream[i] = new ParticleQuad
                {
                    Model = Matrix4.CreateScale(12, 12, 1) * Matrix4.CreateTranslation(x, y, 0),
                    Color = new Vector4(((i % 8) + 1) / 8f, ((i / 8) + 1) / 8f, 0.5f, 1f)
                };
            }

            // 2. GPU-only buffers written by compute shader
            using var gpuParticles = new GpuOnlyBuffer(BufferUsage.Vertex | BufferUsage.Storage, count * 80);
            using var argsBuf = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, 20);
            using var countBuf = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, 4);

            // 3. FillBuffer + CopyBuffer + CopyToReadback test buffers
            using var fillBuf = new GpuOnlyBuffer(BufferUsage.Storage, 64);
            using var copyBuf = new GpuOnlyBuffer(BufferUsage.Storage, 64);
            using var readback = new ReadbackBuffer(64);

            var cam = new TestCamera(new Vector2i(128, 128));
            cam.UpdateMatrix();

            var cpuPixels = new byte[128 * 128 * 4];
            var gpuPixels = new byte[128 * 128 * 4];

            // Frame 1: CPU reference direct draw + FillBuffer/CopyBuffer/CopyToReadback + Compute dispatch
            var cmds = device.BeginFrame();

            // Verify Dispatch inside a pass throws
            cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
            Assert.Throws<InvalidOperationException>(() => cmds.Dispatch(1));
            cmds.SetView(cam.GetVPMatrix());
            cmds.SetPipeline(drawPipe);
            cmds.SetVertexBuffer(0, posBuf);
            cmds.SetVertexBuffer(1, cpuStream);
            cmds.SetIndexBuffer(idxBuf);
            cmds.DrawIndexed(6, count);
            cmds.EndPass();
            device.ReadPixels(new Box2i(0, 0, 128, 128), cpuPixels);

            // Fill + Copy + Readback
            cmds.FillBuffer(fillBuf, 0, 64, 0xCAFEBABEu);
            cmds.CopyBuffer(fillBuf, 0, copyBuf, 0, 64);
            cmds.CopyToReadback(copyBuf, 0, readback, 64);

            // Compute writes AoSoA(64) particles + indirect count args (gpuParticles.DeviceAddress is populated by Prepare via Storage)
            cmds.SetStorageBuffer(2, argsBuf, writable: true);
            cmds.SetStorageBuffer(3, countBuf, writable: true);
            cmds.SetStorageBuffer(4, gpuParticles, writable: true); // ensures gpuParticles is realized & DeviceAddress set
            cmds.SetComputePipeline(compPipe);
            cmds.PushConstants(new ParticleComputePush
            {
                StreamAddress = gpuParticles.DeviceAddress,
                Capacity = (uint)count,
                Count = (uint)count
            });
            cmds.Dispatch(1);

            // Draw using DrawIndexedIndirectCount from compute-written buffers!
            cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
            cmds.SetView(cam.GetVPMatrix());
            cmds.SetPipeline(drawPipe);
            cmds.SetVertexBuffer(0, posBuf);
            cmds.SetVertexBuffer(1, gpuParticles);
            cmds.SetIndexBuffer(idxBuf);
            cmds.DrawIndexedIndirectCount(argsBuf, 0, countBuf, 0, maxDrawCount: 1);
            cmds.EndPass();
            device.ReadPixels(new Box2i(0, 0, 128, 128), gpuPixels);

            device.EndFrame();

            // Pump 2 frames so ReadbackBuffer is guaranteed ready without stalling
            for (var f = 0; f < 2; f++)
            {
                device.BeginFrame();
                device.EndFrame();
            }

            var rbData = new byte[64];
            Assert.True(readback.TryRead(rbData, out var readyFrame));
            Assert.True(readyFrame >= 1);
            var rbUints = MemoryMarshal.Cast<byte, uint>(rbData);
            Assert.All(rbUints.ToArray(), v => Assert.Equal(0xCAFEBABEu, v));

            AssertNoValidationErrors(sink);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(cpuPixels)),
                Convert.ToHexString(SHA256.HashData(gpuPixels)));
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }
}
