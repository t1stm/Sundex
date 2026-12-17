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
using Sundex.Engine.Backends.OpenGL;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkParityGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

    [StructLayout(LayoutKind.Sequential)]
    private struct QuadVertex
    {
        public Vector3 Position;
        public Vector2 Uv;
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
    private struct KawaseUniform
    {
        public Vector2 TexelSize;
        public float Offset;
        public float Pad;
    }

    private static byte[] RenderParityScene(GraphicsBackend backend, out CaptureSink sink, out double gpuSampleMs)
    {
        sink = new CaptureSink();
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();

        GLFWProvider.CheckForMainThread = false;
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(128, 128),
            Title = $"VkParityGpuTests-{backend.Name}",
            StartVisible = false
        };
        backend.ConfigureWindow(nws);

        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        device.Resize(128, 128);
        using var timer = device.CreateGpuTimer();

        var assets = new AssetProvider(logger, [typeof(Renderable).Assembly, typeof(Game).Assembly]);
        var coloredShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Colored/colored");
        var texturedShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Planes/Textured/textured");
        var kawaseShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/Blur/kawase");

        var quadLayout = new VertexBufferLayout()
            .Push(VertexFormat.Float, 3)
            .Push(VertexFormat.Float, 2);
        var posLayout = new VertexBufferLayout()
            .Push(VertexFormat.Float, 3);

        var coloredPipe = new Pipeline(new PipelineDescription(coloredShader, [quadLayout]));
        var texturedPipe = new Pipeline(new PipelineDescription(texturedShader, [quadLayout]));
        var kawasePipe = new Pipeline(new PipelineDescription(kawaseShader, [posLayout], BlendMode.Opaque));

        using var quadBuf = new GpuBuffer<QuadVertex>(BufferUsage.Vertex);
        quadBuf.SetData([
            new QuadVertex { Position = new Vector3(0, 0, 0), Uv = new Vector2(0, 0) },
            new QuadVertex { Position = new Vector3(1, 0, 0), Uv = new Vector2(1, 0) },
            new QuadVertex { Position = new Vector3(1, 1, 0), Uv = new Vector2(1, 1) },
            new QuadVertex { Position = new Vector3(0, 1, 0), Uv = new Vector2(0, 1) }
        ]);
        using var fsBuf = new GpuBuffer<Vector3>(BufferUsage.Vertex);
        fsBuf.SetData([new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(0, 1, 0)]);
        using var idxBuf = new GpuBuffer<int>(BufferUsage.Index);
        idxBuf.SetData([0, 1, 2, 2, 3, 0]);

        using var tex = new GPUTexture { Width = 16, Height = 16, MipmapMode = MipmapMode.Enabled };
        using var texImg = new Image<Rgba32>(16, 16, new Rgba32(40, 200, 120, 255));
        tex.QueueUploadToGPU(texImg.Frames.RootFrame);

        using var rtA = new GPUTexture { Width = 64, Height = 64, Usage = TextureUsage.Sampled | TextureUsage.RenderTarget, MipmapMode = MipmapMode.Enabled };
        using var rtB = new GPUTexture { Width = 64, Height = 64, Usage = TextureUsage.Sampled | TextureUsage.RenderTarget, MipmapMode = MipmapMode.Disabled };
        using var snap = new GPUTexture { Width = 64, Height = 64, Usage = TextureUsage.Sampled | TextureUsage.RenderTarget, MipmapMode = MipmapMode.Disabled };

        var cam128 = new TestCamera(new Vector2i(128, 128));
        cam128.UpdateMatrix();
        var cam64 = new TestCamera(new Vector2i(64, 64));
        cam64.UpdateMatrix();

        var pixels = new byte[128 * 128 * 4];

        // Run 4 frames so GpuTimer collects at least 1 completed GPU sample.
        for (var frame = 0; frame < 4; frame++)
        {
            var cmds = device.BeginFrame();
            timer.Begin(cmds);

            // Outer window pass
            cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0.1f, 0.1f, 0.2f, 1.0f)));
            cmds.SetView(cam128.GetVPMatrix());

            // Top-left red quad clipped by scissor to [8..40, 8..40]
            cmds.SetScissor(new Box2i(8, 8, 40, 40));
            cmds.SetPipeline(coloredPipe);
            cmds.SetVertexBuffer(0, quadBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(60, 60, 1) * Matrix4.CreateTranslation(0, 0, 0),
                Color = new Vector4(1, 0, 0, 1),
                Size = new Vector2(60, 60)
            });
            cmds.DrawIndexed(6);

            // Nested offscreen pass on rtA (verifies scissor save/restore on outer pass)
            cmds.BeginPass(new PassDescription(Target: rtA, ClearColor: new Vector4(0, 0, 0, 1)));
            cmds.SetView(cam64.GetVPMatrix());
            cmds.SetPipeline(texturedPipe);
            cmds.SetVertexBuffer(0, quadBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.SetTexture(2, tex, Sampler.LinearMipmapClamp);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(32, 32, 1) * Matrix4.CreateTranslation(16, 16, 0),
                Color = Vector4.One,
                Size = new Vector2(32, 32)
            });
            cmds.DrawIndexed(6);
            cmds.EndPass();

            // Outer scissor should still be [8..40, 8..40]! Draw green quad at (30,30)-(70,70): only [30..40,30..40] should appear.
            cmds.SetView(cam128.GetVPMatrix());
            cmds.SetPipeline(coloredPipe);
            cmds.SetVertexBuffer(0, quadBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(40, 40, 1) * Matrix4.CreateTranslation(30, 30, 0),
                Color = new Vector4(0, 1, 0, 1),
                Size = new Vector2(40, 40)
            });
            cmds.DrawIndexed(6);

            // Reset scissor to full target, generate mipmaps on rtA, blur rtA -> rtB using kawase, CopyFromTarget -> snap
            cmds.SetScissor(null);
            cmds.GenerateMipmaps(rtA);
            cmds.CopyFromTarget(new Box2i(0, 0, 64, 64), snap);

            // Draw blurred rtB at top-right (64, 0, 64, 64) via nested pass into rtB then textured quad
            cmds.BeginPass(new PassDescription(Target: rtB, ClearColor: new Vector4(0, 0, 0, 1)));
            cmds.SetPipeline(kawasePipe);
            cmds.SetVertexBuffer(0, fsBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.SetTexture(2, rtA, Sampler.LinearClamp);
            cmds.PushUniforms(1, new KawaseUniform { TexelSize = new Vector2(1f / 64f, 1f / 64f), Offset = 0.5f });
            cmds.DrawIndexed(6);
            cmds.EndPass();

            cmds.SetView(cam128.GetVPMatrix());
            cmds.SetPipeline(texturedPipe);
            cmds.SetVertexBuffer(0, quadBuf);
            cmds.SetIndexBuffer(idxBuf);
            cmds.SetTexture(2, rtB, Sampler.LinearClamp);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(64, 64, 1) * Matrix4.CreateTranslation(64, 0, 0),
                Color = Vector4.One,
                Size = new Vector2(64, 64)
            });
            cmds.DrawIndexed(6);

            // Draw snap at bottom-left (0, 64, 64, 64)
            cmds.SetTexture(2, snap, Sampler.NearestClamp);
            cmds.PushUniforms(1, new ColoredUniform
            {
                Model = Matrix4.CreateScale(64, 64, 1) * Matrix4.CreateTranslation(0, 64, 0),
                Color = Vector4.One,
                Size = new Vector2(64, 64)
            });
            cmds.DrawIndexed(6);

            cmds.EndPass();

            if (frame == 3)
                device.ReadPixels(new Box2i(0, 0, 128, 128), pixels);

            // Also test CopyToTarget into bottom-right using an offscreen pass on rtB -> window
            cmds.BeginPass(new PassDescription());
            cmds.CopyToTarget(rtB);
            cmds.EndPass();

            timer.End(cmds);
            device.EndFrame();
            timer.Collect();
        }

        Assert.True(timer.Samples.Count > 0, $"Expected GpuTimer samples on {backend.Name}");
        gpuSampleMs = timer.Samples[^1];
        Assert.True(gpuSampleMs >= 0.0);
        return pixels;
    }

    [Fact]
    public void Vulkan_Matches_OpenGL_Pixels_And_SyncValidation()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var vkBackend = new VulkanBackend();
        Assert.SkipUnless(vkBackend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var glPixels = RenderParityScene(new OpenGLBackend(), out _, out _);

        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var vkPixels = RenderParityScene(vkBackend, out var vkSink, out _);

            var problems = vkSink.Events
                .Where(e => e.Level >= LogEventLevel.Warning ||
                            (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                             e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
                .Select(e => $"[{e.Level}] {e.RenderMessage()}")
                .ToList();
            Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));

            Assert.Equal(glPixels.Length, vkPixels.Length);
            var maxDiff = 0;
            var diffPixels = 0;
            for (var i = 0; i < glPixels.Length; i += 4)
            {
                var dr = Math.Abs(glPixels[i] - vkPixels[i]);
                var dg = Math.Abs(glPixels[i + 1] - vkPixels[i + 1]);
                var db = Math.Abs(glPixels[i + 2] - vkPixels[i + 2]);
                var da = Math.Abs(glPixels[i + 3] - vkPixels[i + 3]);
                var d = Math.Max(Math.Max(dr, dg), Math.Max(db, da));
                if (d > maxDiff) maxDiff = d;
                if (d > 3) diffPixels++;
            }

            Assert.True(diffPixels == 0,
                $"GL vs Vulkan pixel mismatch: {diffPixels} pixels differed by > 3/255 (maxDiff={maxDiff}).");
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
        }
    }
}
