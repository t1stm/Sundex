using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Components.Tests;

[Collection("VulkanGpu")]
public class RayQuerySmokeTests(ITestOutputHelper output)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RayQueryHitResult
    {
        public uint Hit;
        public float T;
        public float BaryX;
        public float BaryY;
        public uint InstanceId;
        public uint Pad0;
        public uint Pad1;
        public uint Pad2;
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static bool IsOpenGlForced() =>
        string.Equals(Environment.GetEnvironmentVariable(GraphicsBackend.ForceVariable), "OpenGL",
            StringComparison.OrdinalIgnoreCase);

    private static void AssertNoValidationWarningsOrErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e =>
            {
                if (e.Level >= LogEventLevel.Warning) return true;
                var msg = e.RenderMessage();
                return msg.Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("Validation Warning", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("DebugUtilsMessageSeverityWarningBitExt", StringComparison.Ordinal)
                       || msg.Contains("DebugUtilsMessageSeverityErrorBitExt", StringComparison.Ordinal);
            })
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan validation warnings/errors:\n" + string.Join('\n', problems));
    }

    private static (NativeWindow Window, IGraphicsDevice Device, CaptureSink Sink) CreateVulkanDevice(string title)
    {
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(64, 64),
            Title = title,
            StartVisible = false
        };
        backend.ConfigureWindow(nws);
        var window = new NativeWindow(nws);
        var device = backend.CreateDevice(window, logger);
        return (window, device, sink);
    }

    private static ShaderBundle CompileRayQueryTestShader(DirectoryInfo tempDir)
    {
        var slangPath = Path.Combine(tempDir.FullName, "ray_query_smoke.slang");
        File.WriteAllText(slangPath, """
            struct HitResult
            {
                uint hit;
                float t;
                float baryX;
                float baryY;
                uint instanceId;
                uint pad0;
                uint pad1;
                uint pad2;
            };

            [[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
            [[vk::binding(1, 0)]] RWStructuredBuffer<HitResult> OutHit;

            [shader("compute")]
            [numthreads(1, 1, 1)]
            void computeMain(uint3 tid : SV_DispatchThreadID)
            {
                RayDesc ray;
                ray.Origin = float3(0.0, 0.0, -2.0);
                ray.Direction = float3(0.0, 0.0, 1.0);
                ray.TMin = 0.001;
                ray.TMax = 100.0;

                RayQuery<RAY_FLAG_NONE> q;
                q.TraceRayInline(SceneTlas, RAY_FLAG_NONE, 0xFF, ray);
                while (q.Proceed()) {}

                HitResult res;
                res.pad0 = 0;
                res.pad1 = 0;
                res.pad2 = 0;
                if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                {
                    float2 bary = q.CommittedTriangleBarycentrics();
                    res.hit = 1;
                    res.t = q.CommittedRayT();
                    res.baryX = bary.x;
                    res.baryY = bary.y;
                    res.instanceId = q.CommittedInstanceID();
                }
                else
                {
                    res.hit = 0;
                    res.t = 0.0;
                    res.baryX = 0.0;
                    res.baryY = 0.0;
                    res.instanceId = 0;
                }
                OutHit[0] = res;
            }
            """);

        return ShaderBundleCompiler.Compile(slangPath);
    }

    private static RayQueryHitResult ReadbackHitResult(IGraphicsDevice dev, ReadbackBuffer readback)
    {
        var bytes = new byte[Marshal.SizeOf<RayQueryHitResult>()];
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (readback.TryRead(bytes, out _))
                return MemoryMarshal.Read<RayQueryHitResult>(bytes);

            var cmd = dev.BeginFrame();
            cmd.CompactPendingBlases();
            dev.EndFrame();
        }

        Assert.Fail("Timed out waiting for RayQuery readback buffer to become ready.");
        return default;
    }

    [Fact]
    public void TlasInstanceData_MatchesVkAccelerationStructureInstanceLayout()
    {
        Assert.Equal(64, Marshal.SizeOf<TlasInstanceData>());
    }

    [Fact]
    public void RayQuery_SingleTriangleBlas_CompactsAndHitsWithExactBarycentrics()
    {
        if (!HasDisplay() || IsOpenGlForced()) return;
        GLFWProvider.CheckForMainThread = false;
        if (!new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out _)) return;

        var tempDir = Directory.CreateTempSubdirectory("sundex-rq-phase1-hit-");
        try
        {
            var (win, dev, sink) = CreateVulkanDevice("RayQuerySmokeHit");
            using (win)
            using (dev)
            {
                if (!dev.Capabilities.SupportsRayQuery || !dev.Capabilities.SupportsAccelerationStructure)
                    return;

                var bundle = CompileRayQueryTestShader(tempDir);
                using var shader = new Shader(null, "ray_query_smoke", bundle);
                var pipe = new ComputePipeline(shader);

                // Triangle with exact binary barycentrics at (0, 0, 0):
                // v0 = (-1, -1, 0), v1 = (3, -1, 0), v2 = (-1, 1, 0)
                // (0,0,0) = 0.25*v0 + 0.25*v1 + 0.50*v2  =>  bary = (0.25, 0.50)
                using var vertexBuffer = new GpuBuffer<Vector3>(
                    BufferUsage.Vertex | BufferUsage.AccelerationStructureBuildInput);
                vertexBuffer.SetData([
                    new Vector3(-1f, -1f, 0f),
                    new Vector3(3f, -1f, 0f),
                    new Vector3(-1f, 1f, 0f)
                ]);

                using var indexBuffer = new GpuBuffer<uint>(
                    BufferUsage.Index | BufferUsage.AccelerationStructureBuildInput);
                indexBuffer.SetData([0u, 1u, 2u]);

                using var instanceBuffer = new GpuBuffer<TlasInstanceData>(
                    BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput)
                {
                    Placement = MemoryPlacement.DeviceMapped
                };

                var resultSize = Marshal.SizeOf<RayQueryHitResult>();
                using var outputBuffer = new GpuOnlyBuffer(BufferUsage.Storage, resultSize);
                using var readback = new ReadbackBuffer(resultSize);

                using var blas = new GpuAccelerationStructure(topLevel: false);
                using var tlas = new GpuAccelerationStructure(topLevel: true);

                // Frame 1: Build BLAS with AllowCompaction and request async compaction.
                {
                    var cmd = dev.BeginFrame();
                    var geom = new BlasTriangleGeometry(
                        VertexBuffer: vertexBuffer,
                        VertexByteOffset: 0,
                        VertexStride: Marshal.SizeOf<Vector3>(),
                        MaxVertexIndex: 2,
                        IndexBuffer: indexBuffer,
                        IndexByteOffset: 0,
                        PrimitiveCount: 1,
                        Index16: false,
                        Opaque: true);
                    cmd.BuildBlas(blas, [geom],
                        AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowCompaction);
                    Assert.NotEqual(0UL, blas.DeviceAddress);
                    Assert.NotEqual(0UL, vertexBuffer.DeviceAddress);
                    Assert.NotEqual(0UL, indexBuffer.DeviceAddress);
                    cmd.RequestBlasCompaction(blas);
                    cmd.CompactPendingBlases();
                    dev.EndFrame();
                }

                // Advance 3 frames pumping CompactPendingBlases() so the 2-frame async query completes cleanly.
                for (var f = 0; f < 3; f++)
                {
                    var cmd = dev.BeginFrame();
                    cmd.CompactPendingBlases();
                    dev.EndFrame();
                }

                Assert.True(blas.IsCompacted, "Expected BLAS to finish async compaction within 3 frames.");
                Assert.True(blas.CompactedSizeBytes > 0, "Expected CompactedSizeBytes > 0 after compaction.");
                Assert.NotEqual(0UL, blas.DeviceAddress);

                // Build TLAS referencing the compacted BLAS with customIndex = 42, mask = 0xFF, and trace ray.
                instanceBuffer.SetData([TlasInstanceData.Identity(blas.DeviceAddress, customIndex: 42u, mask: 0xFF)]);
                {
                    var cmd = dev.BeginFrame();
                    cmd.BuildTlas(tlas, instanceBuffer, instanceCount: 1, AccelerationStructureFlags.PreferFastTrace);
                    cmd.SetComputePipeline(pipe);
                    cmd.SetAccelerationStructure(0, tlas);
                    cmd.SetStorageBuffer(1, outputBuffer, writable: true);
                    cmd.Dispatch(1, 1, 1);
                    cmd.CopyToReadback(outputBuffer, 0, readback, resultSize);
                    dev.EndFrame();
                }

                var hit = ReadbackHitResult(dev, readback);
                output.WriteLine(
                    $"RayQuery hit={hit.Hit}, t={hit.T:F4}, bary=({hit.BaryX:F4}, {hit.BaryY:F4}), instanceId={hit.InstanceId}, compactedBytes={blas.CompactedSizeBytes}");
                Assert.Equal(1u, hit.Hit);
                Assert.InRange(hit.T, 1.9999f, 2.0001f);
                Assert.InRange(hit.BaryX, 0.2499f, 0.2501f);
                Assert.InRange(hit.BaryY, 0.4999f, 0.5001f);
                Assert.Equal(42u, hit.InstanceId);
            }

            AssertNoValidationWarningsOrErrors(sink);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public void RayQuery_EmptyTlas_ZeroInstancesProducesCleanMiss()
    {
        if (!HasDisplay() || IsOpenGlForced()) return;
        GLFWProvider.CheckForMainThread = false;
        if (!new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out _)) return;

        var tempDir = Directory.CreateTempSubdirectory("sundex-rq-phase1-empty-");
        try
        {
            var (win, dev, sink) = CreateVulkanDevice("RayQuerySmokeEmpty");
            using (win)
            using (dev)
            {
                if (!dev.Capabilities.SupportsRayQuery || !dev.Capabilities.SupportsAccelerationStructure)
                    return;

                var bundle = CompileRayQueryTestShader(tempDir);
                using var shader = new Shader(null, "ray_query_empty", bundle);
                var pipe = new ComputePipeline(shader);

                using var instanceBuffer = new GpuBuffer<TlasInstanceData>(
                    BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput)
                {
                    Placement = MemoryPlacement.DeviceMapped
                };

                var resultSize = Marshal.SizeOf<RayQueryHitResult>();
                using var outputBuffer = new GpuOnlyBuffer(BufferUsage.Storage, resultSize);
                using var readback = new ReadbackBuffer(resultSize);
                using var tlas = new GpuAccelerationStructure(topLevel: true);

                {
                    var cmd = dev.BeginFrame();
                    cmd.BuildTlas(tlas, instanceBuffer, instanceCount: 0, AccelerationStructureFlags.PreferFastTrace);
                    cmd.SetComputePipeline(pipe);
                    cmd.SetAccelerationStructure(0, tlas);
                    cmd.SetStorageBuffer(1, outputBuffer, writable: true);
                    cmd.Dispatch(1, 1, 1);
                    cmd.CopyToReadback(outputBuffer, 0, readback, resultSize);
                    dev.EndFrame();
                }

                var hit = ReadbackHitResult(dev, readback);
                output.WriteLine($"Empty TLAS RayQuery hit={hit.Hit}, t={hit.T:F4}, instanceId={hit.InstanceId}");
                Assert.Equal(0u, hit.Hit);
                Assert.Equal(0f, hit.T);
                Assert.Equal(0u, hit.InstanceId);
            }

            AssertNoValidationWarningsOrErrors(sink);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public void RayQuery_RenderGraphPassesAndDisposedPendingCompaction_HaveZeroValidationErrors()
    {
        if (!HasDisplay() || IsOpenGlForced()) return;
        GLFWProvider.CheckForMainThread = false;
        if (!new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out _)) return;

        var tempDir = Directory.CreateTempSubdirectory("sundex-rq-phase1-graph-");
        try
        {
            var (win, dev, sink) = CreateVulkanDevice("RayQuerySmokeGraph");
            using (win)
            using (dev)
            {
                if (!dev.Capabilities.SupportsRayQuery || !dev.Capabilities.SupportsAccelerationStructure)
                    return;

                var bundle = CompileRayQueryTestShader(tempDir);
                using var shader = new Shader(null, "ray_query_graph", bundle);
                var pipe = new ComputePipeline(shader);

                using var vertexBuffer = new GpuBuffer<Vector3>(
                    BufferUsage.Vertex | BufferUsage.AccelerationStructureBuildInput);
                vertexBuffer.SetData([
                    new Vector3(-1f, -1f, 0f),
                    new Vector3(3f, -1f, 0f),
                    new Vector3(-1f, 1f, 0f)
                ]);

                using var instanceBuffer = new GpuBuffer<TlasInstanceData>(
                    BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput)
                {
                    Placement = MemoryPlacement.DeviceMapped
                };

                var resultSize = Marshal.SizeOf<RayQueryHitResult>();
                using var outputBuffer = new GpuOnlyBuffer(BufferUsage.Storage, resultSize);
                using var readback = new ReadbackBuffer(resultSize);
                using var blas = new GpuAccelerationStructure(topLevel: false);
                using var tlas = new GpuAccelerationStructure(topLevel: true);
                using var graph = new RenderGraph();

                // Also build a temporary BLAS, request compaction, and dispose it BEFORE compaction completes.
                var ephemeralBlas = new GpuAccelerationStructure(topLevel: false);
                {
                    var cmd = dev.BeginFrame();
                    var geom = new BlasTriangleGeometry(
                        VertexBuffer: vertexBuffer,
                        VertexByteOffset: 0,
                        VertexStride: Marshal.SizeOf<Vector3>(),
                        MaxVertexIndex: 2,
                        IndexBuffer: null,
                        IndexByteOffset: 0,
                        PrimitiveCount: 1,
                        Opaque: true);
                    cmd.BuildBlas(ephemeralBlas, [geom],
                        AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowCompaction);
                    cmd.RequestBlasCompaction(ephemeralBlas);
                    cmd.BuildBlas(blas, [geom], AccelerationStructureFlags.PreferFastTrace);
                    dev.EndFrame();
                }
                ephemeralBlas.Dispose();

                instanceBuffer.SetData([TlasInstanceData.Identity(blas.DeviceAddress, customIndex: 7u, mask: 0xFF)]);

                // Execute TLAS build + RayQuery trace via RenderGraph using BufferAccess.AccelerationStructureInput.
                {
                    var cmd = dev.BeginFrame();
                    cmd.CompactPendingBlases();

                    var hInst = graph.Import(instanceBuffer);
                    var hTlas = graph.Import(tlas);
                    var hOut = graph.Import(outputBuffer);

                    graph.AddPass("RT_BuildTlas", (hInst, hTlas),
                        static (ref PassBuilder b, in (BufferHandle Inst, AccelerationStructureHandle Tlas) s) =>
                        {
                            b.Read(s.Inst, BufferAccess.AccelerationStructureInput);
                            b.Write(s.Tlas);
                        },
                        static (ICommandList c, in PassResources r, in (BufferHandle Inst, AccelerationStructureHandle Tlas) s) =>
                        {
                            c.BuildTlas(r.GetAccelerationStructure(s.Tlas), r.GetBuffer(s.Inst), 1,
                                AccelerationStructureFlags.PreferFastTrace);
                        });

                    graph.AddPass("RT_Trace", (hTlas, hOut, pipe, readback, resultSize),
                        static (ref PassBuilder b,
                            in (AccelerationStructureHandle Tlas, BufferHandle Out, ComputePipeline Pipe,
                                ReadbackBuffer Rb, int Size) s) =>
                        {
                            b.Read(s.Tlas);
                            b.Write(s.Out, BufferAccess.StorageWrite);
                            b.SideEffects();
                        },
                        static (ICommandList c, in PassResources r,
                            in (AccelerationStructureHandle Tlas, BufferHandle Out, ComputePipeline Pipe,
                                ReadbackBuffer Rb, int Size) s) =>
                        {
                            c.SetComputePipeline(s.Pipe);
                            c.SetAccelerationStructure(0, r.GetAccelerationStructure(s.Tlas));
                            c.SetStorageBuffer(1, r.GetBuffer(s.Out), writable: true);
                            c.Dispatch(1, 1, 1);
                            c.CopyToReadback(r.GetBuffer(s.Out), 0, s.Rb, s.Size);
                        });

                    graph.Execute(cmd);
                    dev.EndFrame();
                }

                // Pump frames so ephemeralBlas's compaction query retires cleanly without crashing or leaking.
                var hit = ReadbackHitResult(dev, readback);
                for (var f = 0; f < 2; f++)
                {
                    var cmd = dev.BeginFrame();
                    cmd.CompactPendingBlases();
                    dev.EndFrame();
                }

                output.WriteLine($"RenderGraph RayQuery hit={hit.Hit}, t={hit.T:F4}, instanceId={hit.InstanceId}");
                Assert.Equal(1u, hit.Hit);
                Assert.InRange(hit.T, 1.9999f, 2.0001f);
                Assert.Equal(7u, hit.InstanceId);
            }

            AssertNoValidationWarningsOrErrors(sink);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort */ }
        }
    }
}
