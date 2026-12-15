using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.OpenGL;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkVertexPullingGpuTests
{
    private const int QuadCount = 4096;

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

    [StructLayout(LayoutKind.Sequential)]
    private struct QuadInstance : IVertexData
    {
        public Matrix4 Model;
        public Vector4 Color;

        public static void DescribeLayout(VertexBufferLayout layout) =>
            layout.Push(VertexFormat.Float, 4, columns: 4)
                  .Push(VertexFormat.Float, 4);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModelOnly : IVertexData
    {
        public Matrix4 Model;
        public static void DescribeLayout(VertexBufferLayout layout) =>
            layout.Push(VertexFormat.Float, 4, location: 1, columns: 4);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorOnly : IVertexData
    {
        public Vector4 Color;
        public static void DescribeLayout(VertexBufferLayout layout) =>
            layout.Push(VertexFormat.Float, 4, location: 5);
    }

    private static string HashPixels(byte[] pixels) =>
        Convert.ToHexString(SHA256.HashData(pixels));

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan validation/warning logs:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void LayoutEquivalence_4096Quads_Matches_Across_Vulkan_Pulling_And_OpenGL()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var vkProbe = new VulkanBackend();
        Assert.SkipUnless(vkProbe.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var instances = new QuadInstance[QuadCount];
        for (var i = 0; i < QuadCount; i++)
        {
            var gx = i % 64;
            var gy = i / 64;
            instances[i] = new QuadInstance
            {
                Model = Matrix4.CreateScale(3, 3, 1) * Matrix4.CreateTranslation(gx * 4, gy * 4, 0),
                Color = new Vector4((gx + 1) / 64f, (gy + 1) / 64f, ((i % 16) + 1) / 16f, 1f)
            };
        }

        byte[] RenderSingle(GraphicsBackend backend, VertexArrangement arrangement, int blockSize, VertexFetch fetch,
            int divisor, bool hybrid, bool withByteOffset, out CaptureSink sink)
        {
            sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "V6Equiv", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            device.Resize(256, 256);

            var assets = new AssetProvider(logger, [typeof(Sundex.Core.Renderable).Assembly, typeof(Game).Assembly]);
            var shader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/instanced");

            var posLayout = new VertexBufferLayout().Push(VertexFormat.Float, 3, location: 0);
            using var posBuf = new GpuBuffer<Vector3>(BufferUsage.Vertex);
            posBuf.SetData([new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(0, 1, 0)]);
            using var idxBuf = new GpuBuffer<int>(BufferUsage.Index);
            idxBuf.SetData([0, 1, 2, 2, 3, 0]);

            var cam = new TestCamera(new Vector2i(256, 256));
            cam.UpdateMatrix();

            var pixels = new byte[256 * 256 * 4];
            if (hybrid)
            {
                var mLayout = new VertexBufferLayout(VertexStepRate.Instance) { Arrangement = VertexArrangement.SoA }
                    .Push(VertexFormat.Float, 4, location: 1, columns: 4);
                var cLayout = new VertexBufferLayout(VertexStepRate.Instance) { Arrangement = VertexArrangement.AoS }
                    .Push(VertexFormat.Float, 4, location: 5);
                var pipe = new Pipeline(new PipelineDescription(shader, [posLayout, mLayout, cLayout], Fetch: fetch));
                using var mStream = new VertexStream<ModelOnly>(VertexStepRate.Instance, VertexArrangement.SoA);
                using var cStream = new VertexStream<ColorOnly>(VertexStepRate.Instance, VertexArrangement.AoS);
                mStream.Resize(QuadCount);
                cStream.Resize(QuadCount);
                for (var i = 0; i < QuadCount; i++)
                {
                    mStream[i] = new ModelOnly { Model = instances[i].Model };
                    cStream[i] = new ColorOnly { Color = instances[i].Color };
                }

                var cmds = device.BeginFrame();
                cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
                cmds.SetView(cam.GetVPMatrix());
                cmds.SetPipeline(pipe);
                cmds.SetVertexBuffer(0, posBuf);
                cmds.SetVertexBuffer(1, mStream);
                cmds.SetVertexBuffer(2, cStream);
                cmds.SetIndexBuffer(idxBuf);
                cmds.DrawIndexed(6, QuadCount);
                cmds.EndPass();
                device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }
            else if (withByteOffset)
            {
                var instLayout = new VertexBufferLayout(VertexStepRate.Instance) { Arrangement = VertexArrangement.AoS };
                QuadInstance.DescribeLayout(instLayout);
                var pipe = new Pipeline(new PipelineDescription(shader, [posLayout, instLayout], Fetch: fetch));
                var padded = new QuadInstance[QuadCount + 4];
                Array.Copy(instances, 0, padded, 4, QuadCount);
                using var buf = new GpuBuffer<QuadInstance>(BufferUsage.Vertex);
                buf.SetData(padded);
                var byteOff = 4 * Marshal.SizeOf<QuadInstance>();

                var cmds = device.BeginFrame();
                cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
                cmds.SetView(cam.GetVPMatrix());
                cmds.SetPipeline(pipe);
                cmds.SetVertexBuffer(0, posBuf);
                cmds.SetVertexBuffer(1, buf, byteOff);
                cmds.SetIndexBuffer(idxBuf);
                cmds.DrawIndexed(6, QuadCount);
                cmds.EndPass();
                device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }
            else
            {
                var instLayout = new VertexBufferLayout(VertexStepRate.Instance)
                {
                    Arrangement = arrangement,
                    BlockSize = blockSize,
                    Divisor = divisor
                };
                QuadInstance.DescribeLayout(instLayout);
                var pipe = new Pipeline(new PipelineDescription(shader, [posLayout, instLayout], Fetch: fetch));
                using var stream = new VertexStream<QuadInstance>(VertexStepRate.Instance, arrangement, blockSize);
                var count = QuadCount / divisor;
                stream.Resize(count);
                for (var i = 0; i < count; i++)
                    stream[i] = instances[i];

                var cmds = device.BeginFrame();
                cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
                cmds.SetView(cam.GetVPMatrix());
                cmds.SetPipeline(pipe);
                cmds.SetVertexBuffer(0, posBuf);
                cmds.SetVertexBuffer(1, stream);
                cmds.SetIndexBuffer(idxBuf);
                cmds.DrawIndexed(6, QuadCount);
                cmds.EndPass();
                device.ReadPixels(new Box2i(0, 0, 256, 256), pixels);
                device.EndFrame();
            }

            return pixels;
        }

        var glAos = RenderSingle(new OpenGLBackend(), VertexArrangement.AoS, 0, VertexFetch.PreferFixedFunction, 1, false, false, out _);
        var vkAos = RenderSingle(new VulkanBackend(), VertexArrangement.AoS, 0, VertexFetch.PreferFixedFunction, 1, false, false, out var s1);
        AssertNoValidationErrors(s1);
        var vkHash = HashPixels(vkAos);
        Assert.Equal(HashPixels(glAos), vkHash);

        var vkSoa = RenderSingle(new VulkanBackend(), VertexArrangement.SoA, 0, VertexFetch.PreferFixedFunction, 1, false, false, out var s2);
        AssertNoValidationErrors(s2);
        Assert.Equal(vkHash, HashPixels(vkSoa));

        foreach (var bs in new[] { 4, 16, 64 })
        {
            var vkAoSoA = RenderSingle(new VulkanBackend(), VertexArrangement.AoSoA, bs, VertexFetch.PreferFixedFunction, 1, false, false, out var sBs);
            AssertNoValidationErrors(sBs);
            Assert.Equal(vkHash, HashPixels(vkAoSoA));
        }

        var vkHybrid = RenderSingle(new VulkanBackend(), VertexArrangement.AoS, 0, VertexFetch.PreferFixedFunction, 1, true, false, out var sHyb);
        AssertNoValidationErrors(sHyb);
        Assert.Equal(vkHash, HashPixels(vkHybrid));

        var vkShaderGen = RenderSingle(new VulkanBackend(), VertexArrangement.AoS, 0, VertexFetch.ShaderGenerated, 1, false, false, out var sSg);
        AssertNoValidationErrors(sSg);
        Assert.Equal(vkHash, HashPixels(vkShaderGen));

        var vkOffset = RenderSingle(new VulkanBackend(), VertexArrangement.AoS, 0, VertexFetch.ShaderGenerated, 1, false, true, out var sOff);
        AssertNoValidationErrors(sOff);
        Assert.Equal(vkHash, HashPixels(vkOffset));

        // Divisor=2 on GL vs Vulkan (normal) vs Vulkan (SUNDEX_DISABLE_FEATURES=divisor -> pulled)
        var glDiv2 = RenderSingle(new OpenGLBackend(), VertexArrangement.AoS, 0, VertexFetch.PreferFixedFunction, 2, false, false, out _);
        var vkDiv2 = RenderSingle(new VulkanBackend(), VertexArrangement.AoS, 0, VertexFetch.PreferFixedFunction, 2, false, false, out var sDiv);
        AssertNoValidationErrors(sDiv);
        Assert.Equal(HashPixels(glDiv2), HashPixels(vkDiv2));

        var prevDisable = SundexEnvironment.DisabledFeatures;
        SundexEnvironment.DisabledFeatures = new HashSet<string> { "divisor" };
        try
        {
            var vkDiv2Pulled = RenderSingle(new VulkanBackend(), VertexArrangement.AoS, 0, VertexFetch.PreferFixedFunction, 2, false, false, out var sDivPull);
            AssertNoValidationErrors(sDivPull);
            Assert.Equal(HashPixels(glDiv2), HashPixels(vkDiv2Pulled));
        }
        finally
        {
            SundexEnvironment.DisabledFeatures = prevDisable;
        }
    }

    [Fact]
    public void PulledDraw_OutOfRangeInstanceCapacity_ThrowsInDev()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend();
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var logger = new LoggerConfiguration().CreateLogger();
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "V6RangeCheck", StartVisible = false };
        backend.ConfigureWindow(nws);

        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        var assets = new AssetProvider(logger, [typeof(Sundex.Core.Renderable).Assembly, typeof(Game).Assembly]);
        var shader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/instanced");

        var posLayout = new VertexBufferLayout().Push(VertexFormat.Float, 3, location: 0);
        var instLayout = new VertexBufferLayout(VertexStepRate.Instance) { Arrangement = VertexArrangement.AoSoA, BlockSize = 4 };
        QuadInstance.DescribeLayout(instLayout);
        var pipe = new Pipeline(new PipelineDescription(shader, [posLayout, instLayout]));

        using var posBuf = new GpuBuffer<Vector3>(BufferUsage.Vertex);
        posBuf.SetData([Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.One]);
        using var instStream = new VertexStream<QuadInstance>(VertexStepRate.Instance, VertexArrangement.AoSoA, 4);
        instStream.Resize(2);
        using var idxBuf = new GpuBuffer<int>(BufferUsage.Index);
        idxBuf.SetData([0, 1, 2, 2, 3, 0]);

        var cmds = device.BeginFrame();
        cmds.BeginPass(new PassDescription(ClearColor: Vector4.One));
        cmds.SetPipeline(pipe);
        cmds.SetVertexBuffer(0, posBuf);
        cmds.SetVertexBuffer(1, instStream);
        cmds.SetIndexBuffer(idxBuf);
        Assert.Throws<InvalidOperationException>(() => cmds.DrawIndexed(6, instanceCount: 5));
        cmds.EndPass();
        device.EndFrame();
    }
}
