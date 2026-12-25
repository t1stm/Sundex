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
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkCore3DGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Push3D
    {
        public Matrix4 ModelViewProj;
        public Vector4 Color;
    }

    [Fact]
    public void DepthTested_BackFaceCulled_MSAA_HdrResolve_And_Tonemap()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tempDir = Directory.CreateTempSubdirectory("sundex-d1-shaders-");
        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var meshSlang = Path.Combine(tempDir.FullName, "mesh3d.slang");
            File.WriteAllText(meshSlang, """
                [vk::constant_id(0)] const float uHdrScale = 1.0;

                struct PushData { float4x4 ModelViewProj; float4 Color; };
                [[vk::push_constant]] ConstantBuffer<PushData> Push;

                struct VertexIn { [[vk::location(0)]] float3 Position : POSITION; };
                struct VertexOut { float4 Position : SV_Position; };

                [shader("vertex")]
                VertexOut vertexMain(VertexIn input)
                {
                    VertexOut o;
                    o.Position = mul(float4(input.Position, 1.0), Push.ModelViewProj);
                    return o;
                }

                [shader("fragment")]
                float4 fragmentMain() : SV_Target0
                {
                    return float4(Push.Color.rgb * uHdrScale, Push.Color.a);
                }
                """);

            var tonemapSlang = Path.Combine(tempDir.FullName, "tonemap.slang");
            File.WriteAllText(tonemapSlang, """
                [[vk::binding(2)]] Sampler2D uHdrTex;

                struct VertexOut
                {
                    float4 Position : SV_Position;
                    [[vk::location(0)]] float2 Uv : TEXCOORD0;
                };

                [shader("vertex")]
                VertexOut vertexMain(uint vid : SV_VertexID)
                {
                    float2 uv = float2((vid << 1) & 2, vid & 2);
                    VertexOut o;
                    o.Uv = uv;
                    o.Position = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
                    return o;
                }

                [shader("fragment")]
                float4 fragmentMain(VertexOut input) : SV_Target0
                {
                    float3 hdr = uHdrTex.Sample(input.Uv).rgb;
                    float3 ldr = hdr / (1.0 + hdr);
                    return float4(ldr, 1.0);
                }
                """);

            var meshBundle = ShaderBundleCompiler.Compile(meshSlang);
            var tonemapBundle = ShaderBundleCompiler.Compile(tonemapSlang);

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "VkCore3DGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            Assert.True(device.Capabilities.Supports3D);

            using var meshShader = new Shader(null, "mesh3d", meshBundle);
            using var tonemapShader = new Shader(null, "tonemap", tonemapBundle);

            var posLayout = new VertexBufferLayout().Push(VertexFormat.Float, 3);
            var constants = default(ShaderConstants).With("uHdrScale", 2.0f);
            var meshPipe = new Pipeline(new PipelineDescription(meshShader, [posLayout], BlendMode.Opaque)
            {
                Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
                Raster = new RasterState(Cull: CullMode.Back),
                Constants = constants
            });
            var tonemapPipe = new Pipeline(new PipelineDescription(tonemapShader, [], BlendMode.Opaque));

            // Quad in CCW order facing +Z (toward camera at origin looking -Z)
            using var quadVerts = new GpuBuffer<Vector3>(BufferUsage.Vertex);
            quadVerts.SetData([
                new Vector3(-1f, -1f, 0f),
                new Vector3( 1f, -1f, 0f),
                new Vector3( 1f,  1f, 0f),
                new Vector3(-1f,  1f, 0f)
            ]);
            using var quadIdx16 = new GpuBuffer<ushort>(BufferUsage.Index);
            quadIdx16.SetData([0, 1, 2, 2, 3, 0]);

            // Back-facing triangle (CW order) placed at top-left quadrant
            using var backVerts = new GpuBuffer<Vector3>(BufferUsage.Vertex);
            backVerts.SetData([
                new Vector3(-0.9f, 0.9f, 0f),
                new Vector3(-0.2f, 0.9f, 0f),
                new Vector3(-0.9f, 0.2f, 0f)
            ]);

            using var msaaColor = new GPUTexture
            {
                Width = 128,
                Height = 128,
                Format = TextureFormat.Rgba16Float,
                Samples = 4,
                Usage = TextureUsage.RenderTarget,
                MipmapMode = MipmapMode.Disabled
            };
            using var resolvedColor = new GPUTexture
            {
                Width = 128,
                Height = 128,
                Format = TextureFormat.Rgba16Float,
                Samples = 1,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipmapMode = MipmapMode.Disabled
            };
            using var msaaDepth = new GPUTexture
            {
                Width = 128,
                Height = 128,
                Format = TextureFormat.Depth32Float,
                Samples = 4,
                Usage = TextureUsage.DepthTarget,
                MipmapMode = MipmapMode.Disabled
            };

            var cam = new PerspectiveCamera(Vector3.Zero, new Vector2i(128, 128), MathHelper.DegreesToRadians(60f), nearPlane: 0.1f);
            var vp = cam.GetVPMatrix();

            var colors = new ColorAttachments();
            colors[0] = new ColorAttachment(msaaColor, Clear: new Vector4(0, 0, 0, 1), Resolve: resolvedColor);
            var hdrPass = new PassDescription
            {
                Colors = colors,
                ColorCount = 1,
                Depth = new DepthAttachment(msaaDepth, Clear: 0f, Store: false)
            };

            var pixels = new byte[128 * 128 * 4];
            var cmds = device.BeginFrame();

            cmds.BeginPass(hdrPass);
            cmds.SetPipeline(meshPipe);
            cmds.SetIndexBuffer(quadIdx16);

            // 1. Draw CLOSER red quad at z = -2.0 FIRST
            cmds.SetVertexBuffer(0, quadVerts);
            cmds.PushConstants(new Push3D
            {
                ModelViewProj = Matrix4.CreateTranslation(0f, 0f, -2.0f) * vp,
                Color = new Vector4(1f, 0f, 0f, 1f)
            });
            cmds.DrawIndexed(6);

            // 2. Draw FARTHER blue quad at z = -5.0 SECOND (depth test must keep red!)
            cmds.PushConstants(new Push3D
            {
                ModelViewProj = Matrix4.CreateScale(2f) * Matrix4.CreateTranslation(0f, 0f, -5.0f) * vp,
                Color = new Vector4(0f, 0f, 1f, 1f)
            });
            cmds.DrawIndexed(6);

            // 3. Draw back-facing CW triangle at z = -1.5 (culling must drop it!)
            cmds.SetVertexBuffer(0, backVerts);
            cmds.PushConstants(new Push3D
            {
                ModelViewProj = Matrix4.CreateTranslation(0f, 0f, -1.5f) * vp,
                Color = new Vector4(0f, 1f, 0f, 1f)
            });
            cmds.Draw(3);

            cmds.EndPass();

            // Tonemap resolved Rgba16Float -> swapchain via Draw(3) fullscreen triangle
            cmds.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
            cmds.SetPipeline(tonemapPipe);
            cmds.SetTexture(2, resolvedColor, Sampler.LinearClamp);
            cmds.Draw(3);
            cmds.EndPass();

            device.ReadPixels(new Box2i(0, 0, 128, 128), pixels);
            device.EndFrame();

            var problems = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning ||
                            (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                             e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
                .Select(e => $"[{e.Level}] {e.RenderMessage()}")
                .ToList();
            Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));

            // Center pixel (64, 64) should be tonemapped HDR red: 2.0 / (1 + 2.0) = 0.6667 -> ~170
            var centerOff = (64 * 128 + 64) * 4;
            Assert.InRange(pixels[centerOff + 0], 160, 180);
            Assert.True(pixels[centerOff + 1] < 5);
            Assert.True(pixels[centerOff + 2] < 5);

            // Top-left corner (10, 10) where back-facing green triangle was placed: should NOT be green (background is black)
            var cornerOff = (10 * 128 + 10) * 4;
            Assert.True(pixels[cornerOff + 1] < 10, $"Back-facing triangle was not culled (G={pixels[cornerOff + 1]}).");
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void MeshStage_TakesThePipelinesConstants()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var directory = Directory.CreateTempSubdirectory("sundex-mesh-constants-");
        try
        {
            var path = Path.Combine(directory.FullName, "constants.slang");
            File.WriteAllText(path, """
                [vk::constant_id(0)] const float Shade = 0.0;

                struct VertexOut { float4 Position : SV_Position; [[vk::location(0)]] float Shade : TEXCOORD0; };

                [shader("mesh")]
                [outputtopology("triangle")]
                [numthreads(3, 1, 1)]
                void meshMain(uint lane : SV_GroupIndex, OutputVertices<VertexOut, 3> verts, OutputIndices<uint3, 1> tris)
                {
                    SetMeshOutputCounts(3u, 1u);
                    float2 uv = float2((lane << 1) & 2, lane & 2);
                    VertexOut o;
                    o.Position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
                    o.Shade = Shade;
                    verts[lane] = o;
                    if (lane == 0u) tris[0] = uint3(0u, 1u, 2u);
                }

                [shader("fragment")]
                float4 fragmentMain(VertexOut input) : SV_Target0
                {
                    return float4(input.Shade.xxx, 1.0);
                }
                """);
            var bundle = ShaderBundleCompiler.Compile(path);
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(32, 32), Title = "Mesh constants", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, new LoggerConfiguration().CreateLogger());
            Assert.SkipUnless(device.Capabilities.SupportsMeshShaders, "No mesh shaders.");
            using var shader = new Shader(null, "constants", bundle);
            var pipeline = new Pipeline(new PipelineDescription(shader, [], BlendMode.Opaque)
            {
                Raster = new RasterState(CullMode.None),
                Constants = default(ShaderConstants).With("Shade", 1.0f)
            });

            var pixels = new byte[32 * 32 * 4];
            var commands = device.BeginFrame();
            commands.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
            commands.SetPipeline(pipeline);
            commands.DrawMeshTasks(1);
            commands.EndPass();
            device.ReadPixels(new Box2i(0, 0, 32, 32), pixels);
            device.EndFrame();
            Assert.Equal(255, pixels[(16 * 32 + 16) * 4]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
