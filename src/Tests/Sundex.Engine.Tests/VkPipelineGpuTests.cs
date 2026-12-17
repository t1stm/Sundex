using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Core;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkPipelineGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColoredUniform
    {
        public Matrix4 Model;
        public Vector4 Color;
        public Vector2 Size;
        public float BorderRadius;
        public float Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TexturedUniform
    {
        public Matrix4 Model;
        public Vector4 Color;
        public Vector2 Size;
        public float BorderRadius;
        public float Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColoredVertex : IVertexData
    {
        public Vector3 Position;
        public Vector2 Uv;

        public static void DescribeLayout(VertexBufferLayout layout) =>
            layout.Push(VertexFormat.Float, 3).Push(VertexFormat.Float, 2);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InstancedData
    {
        public Matrix4 Model;
        public Vector4 Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SlugGlyphVertex
    {
        public Vector3 Translate;
        public Vector2 Scale;
        public Vector4 Color;
        public Vector4 ClipRect;
        public uint GlyphIndex;
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

    private static bool TryOpenVulkan(out NativeWindow? window, out VkGraphicsDevice? device, out CaptureSink sink, out ILogger logger)
    {
        window = null;
        device = null;
        sink = new CaptureSink();
        logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();

        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend();
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(256, 256),
            Title = "VkPipelineGpuTests",
            StartVisible = false
        };
        backend.ConfigureWindow(nws);
        window = new NativeWindow(nws);
        device = (VkGraphicsDevice)backend.CreateDevice(window, logger);
        return true;
    }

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
    public async Task Draw_Planes_And_SlugText_AoS_And_SoA_And_PipelineCache()
    {
        if (!TryOpenVulkan(out var window, out var device, out var sink, out var logger))
            return;

        string cachePath;
        try
        {
            var assets = new AssetProvider(logger, [typeof(Renderable).Assembly, typeof(Game).Assembly]);
            var coloredShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/colored");
            var texturedShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Textured/textured");
            var instancedShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/instanced");
            var batchedTextShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Text/Batched");

            var quadAosLayout = new VertexBufferLayout()
                .Push(VertexFormat.Float, 3)
                .Push(VertexFormat.Float, 2);
            var quadSoaLayout = new VertexBufferLayout { Arrangement = VertexArrangement.SoA }
                .Push(VertexFormat.Float, 3)
                .Push(VertexFormat.Float, 2);

            var instLayout = new VertexBufferLayout(VertexStepRate.Instance)
                .Push(VertexFormat.Float, 4, columns: 4)
                .Push(VertexFormat.Float, 4);

            var posOnlyLayout = new VertexBufferLayout()
                .Push(VertexFormat.Float, 3);
            var slugInstLayout = new VertexBufferLayout(VertexStepRate.Instance)
                .Push(VertexFormat.Float, 3)
                .Push(VertexFormat.Float, 2)
                .Push(VertexFormat.Float, 4)
                .Push(VertexFormat.Float, 4)
                .Push(VertexFormat.UInt, 1);

            var coloredAosPipe = new Pipeline(new PipelineDescription(coloredShader, [quadAosLayout]));
            var coloredSoaPipe = new Pipeline(new PipelineDescription(coloredShader, [quadSoaLayout], BlendMode.Opaque));
            var texturedPipe = new Pipeline(new PipelineDescription(texturedShader, [quadAosLayout]));
            var instancedPipe = new Pipeline(new PipelineDescription(instancedShader, [posOnlyLayout, instLayout]));
            var slugPipe = new Pipeline(new PipelineDescription(batchedTextShader, [posOnlyLayout, slugInstLayout]));

            // Warm one pipeline on a worker thread ahead of time.
            await Task.Run(() => coloredAosPipe.Warm(device!, new AttachmentSignature(TextureFormat.Rgba8Unorm)),
                TestContext.Current.CancellationToken);

            using var quadAosBuf = new GpuBuffer<ColoredVertex>(BufferUsage.Vertex);
            quadAosBuf.SetData([
                new ColoredVertex { Position = new Vector3(0, 0, 0), Uv = new Vector2(0, 0) },
                new ColoredVertex { Position = new Vector3(1, 0, 0), Uv = new Vector2(1, 0) },
                new ColoredVertex { Position = new Vector3(1, 1, 0), Uv = new Vector2(1, 1) },
                new ColoredVertex { Position = new Vector3(0, 1, 0), Uv = new Vector2(0, 1) }
            ]);

            using var quadSoaBuf = new VertexStream<ColoredVertex>(VertexStepRate.Vertex, VertexArrangement.SoA);
            quadSoaBuf.Resize(4);
            quadSoaBuf[0] = new ColoredVertex { Position = new Vector3(0, 0, 0), Uv = new Vector2(0, 0) };
            quadSoaBuf[1] = new ColoredVertex { Position = new Vector3(1, 0, 0), Uv = new Vector2(1, 0) };
            quadSoaBuf[2] = new ColoredVertex { Position = new Vector3(1, 1, 0), Uv = new Vector2(1, 1) };
            quadSoaBuf[3] = new ColoredVertex { Position = new Vector3(0, 1, 0), Uv = new Vector2(0, 1) };

            using var posOnlyBuf = new GpuBuffer<Vector3>(BufferUsage.Vertex);
            posOnlyBuf.SetData([new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(0, 1, 0)]);

            using var instBuf = new GpuBuffer<InstancedData>(BufferUsage.Vertex);
            instBuf.SetData([new InstancedData
            {
                Model = Matrix4.CreateScale(32, 32, 1) * Matrix4.CreateTranslation(10, 10, 0),
                Color = new Vector4(0, 1, 0, 1)
            }]);

            using var slugInstBuf = new GpuBuffer<SlugGlyphVertex>(BufferUsage.Vertex);
            slugInstBuf.SetData([new SlugGlyphVertex
            {
                Translate = new Vector3(20, 20, 0),
                Scale = new Vector2(16, 16),
                Color = Vector4.One,
                ClipRect = new Vector4(0, 0, 256, 256),
                GlyphIndex = 0
            }]);

            using var idxBuf = new GpuBuffer<int>(BufferUsage.Index);
            idxBuf.SetData([0, 1, 2, 2, 3, 0]);

            using var tex = new GPUTexture { Width = 4, Height = 4 };
            using var img = new Image<Rgba32>(4, 4, new Rgba32(255, 255, 255, 255));
            tex.QueueUploadToGPU(img.Frames.RootFrame);

            using var slugCurves = new GPUTexture { Width = 4, Height = 4, Format = TextureFormat.Rgba32Float, MipmapMode = MipmapMode.Disabled };
            using var slugCurvesImg = new Image<RgbaVector>(4, 4, new RgbaVector(0, 0, 0, 0));
            slugCurves.QueueUploadToGPU(slugCurvesImg.Frames.RootFrame);

            using var slugBands = new GPUTexture { Width = 4, Height = 4, Format = TextureFormat.Rgba32Float, MipmapMode = MipmapMode.Disabled };
            using var slugBandsImg = new Image<RgbaVector>(4, 4, new RgbaVector(0, 0, 0, 0));
            slugBands.QueueUploadToGPU(slugBandsImg.Frames.RootFrame);

            using var slugGlyphs = new GPUTexture { Width = 4, Height = 4, Format = TextureFormat.Rgba32Float, MipmapMode = MipmapMode.Disabled };
            using var slugGlyphsImg = new Image<RgbaVector>(4, 4, new RgbaVector(0, 0, 1, 1));
            slugGlyphs.QueueUploadToGPU(slugGlyphsImg.Frames.RootFrame);

            var camera = new TestCamera(new Vector2i(256, 256));
            camera.UpdateMatrix();

            var cmds = device!.BeginFrame();
            cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0.05f, 0.05f, 0.08f, 1f)));
            cmds.SetView(camera.GetVPMatrix());

            // 1. Colored AoS
            cmds.SetPipeline(coloredAosPipe);
            cmds.SetVertexBuffer(0, quadAosBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(40, 40, 1) * Matrix4.CreateTranslation(8, 8, 0),
                Color = new Vector4(1, 0, 0, 1),
                Size = new Vector2(40, 40)
            });
            cmds.DrawIndexed(6);

            // 2. Colored SoA
            cmds.SetPipeline(coloredSoaPipe);
            cmds.SetVertexBuffer(0, quadSoaBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(40, 40, 1) * Matrix4.CreateTranslation(60, 8, 0),
                Color = new Vector4(0, 0, 1, 1),
                Size = new Vector2(40, 40)
            });
            cmds.DrawIndexed(6);

            // 3. Textured
            cmds.SetPipeline(texturedPipe);
            cmds.SetVertexBuffer(0, quadAosBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.SetTexture(2, tex, Sampler.LinearClamp);
            cmds.PushUniforms(1, new TexturedUniform
            {
                Model = Matrix4.CreateScale(40, 40, 1) * Matrix4.CreateTranslation(112, 8, 0),
                Color = Vector4.One,
                Size = new Vector2(40, 40)
            });
            cmds.DrawIndexed(6);

            // 4. Instanced
            cmds.SetPipeline(instancedPipe);
            cmds.SetVertexBuffer(0, posOnlyBuf);
            cmds.SetVertexBuffer(1, instBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.DrawIndexed(6, instanceCount: 1);

            // 5. Slug Batched text
            cmds.SetPipeline(slugPipe);
            cmds.SetVertexBuffer(0, posOnlyBuf);
            cmds.SetVertexBuffer(1, slugInstBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.SetTexture(2, slugCurves, Sampler.NearestClamp);
            cmds.SetTexture(3, slugBands, Sampler.NearestClamp);
            cmds.SetTexture(4, slugGlyphs, Sampler.NearestClamp);
            cmds.DrawIndexed(6, instanceCount: 1);

            cmds.EndPass();
            device.EndFrame();

            cachePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sundex", "Cache", "vulkan",
                $"{device.VendorId:X4}-{device.DeviceId:X4}-{device.DriverVersion:X8}.bin");

            AssertNoValidationErrors(sink);
        }
        finally
        {
            device?.Dispose();
            window?.Dispose();
        }

        // Pipeline cache should be persisted on dispose.
        Assert.True(File.Exists(cachePath), $"Expected Vulkan pipeline cache file at {cachePath}");
        Assert.True(new FileInfo(cachePath).Length > 0);
    }
}
