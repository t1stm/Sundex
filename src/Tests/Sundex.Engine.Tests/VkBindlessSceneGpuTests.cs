using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;
using Sundex.Reactive;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class VkBindlessSceneGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TestCamera(Vector2i viewport) : Camera(Vector3.Zero, viewport);

    [StructLayout(LayoutKind.Sequential)]
    private struct ScenePush
    {
        public ulong PositionsAddr;
        public ulong MaterialsAddr;
        public uint Tex0;
        public uint Tex1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComputePush
    {
        public ulong FlagsAddr;
        public uint InstanceCount;
        public uint IndexCount;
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

    private static CookedMesh MakeQuadMesh() => new()
    {
        PositionMode = MeshPositionMode.Float3,
        FloatPositions =
        [
            new Vector3(-1f, -1f, 0f),
            new Vector3( 1f, -1f, 0f),
            new Vector3( 1f,  1f, 0f),
            new Vector3(-1f,  1f, 0f)
        ],
        Normals = Enumerable.Repeat(CookedMesh.EncodeOctahedral(Vector3.UnitZ), 4).ToArray(),
        Tangents = Enumerable.Repeat(CookedMesh.EncodeOctahedral(Vector3.UnitX), 4).ToArray(),
        TangentSigns = [1, 1, 1, 1],
        UVs = Enumerable.Repeat(new CookedHalf2 { U = (Half)0.5f, V = (Half)0.5f }, 4).ToArray(),
        Indices = [0, 1, 2, 0, 2, 3],
        BoundsMin = new Vector3(-1f, -1f, 0f),
        BoundsMax = new Vector3(1f, 1f, 0f),
        BoundsCenter = Vector3.Zero,
        BoundsRadius = 1.42f,
        Submeshes = [new SubmeshDescriptor { IndexOffset = 0, IndexCount = 6 }],
        Lods = [new LodDescriptor { SubmeshOffset = 0, SubmeshCount = 1 }],
        Materials = [new CookedMaterial()]
    };

    [Fact]
    public void GpuScene_100kInstances_Bindless_SingleIndirectCountDraw_Succeeds()
    {
        // Verify 24-bit instance ID & 8-bit ray mask packing
        var packed = GpuScene.PackFlags(0x123456, 0xA5);
        Assert.Equal(0x123456, GpuScene.UnpackInstanceId(packed));
        Assert.Equal((byte)0xA5, GpuScene.UnpackRayMask(packed));
        Assert.Throws<ArgumentOutOfRangeException>(() => GpuScene.PackFlags(GpuScene.MaxInstanceId + 1, 0xFF));

        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tempDir = Directory.CreateTempSubdirectory("sundex-d5-scene-");
        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var compSlang = Path.Combine(tempDir.FullName, "emit_indirect.slang");
            File.WriteAllText(compSlang, """
                struct PushData
                {
                    uint64_t FlagsAddr;
                    uint InstanceCount;
                    uint IndexCount;
                };
                [[vk::push_constant]] ConstantBuffer<PushData> Push;
                [[vk::binding(2, 0)]] RWStructuredBuffer<uint> OutArgs;
                [[vk::binding(3, 0)]] RWStructuredBuffer<uint> OutCount;

                [shader("compute")]
                [numthreads(1, 1, 1)]
                void computeMain(uint3 tid : SV_DispatchThreadID)
                {
                    uint* flags = (uint*)Push.FlagsAddr;
                    uint lastId = flags[Push.InstanceCount - 1u] & 0x00FFFFFFu;
                    OutArgs[0] = Push.IndexCount;
                    OutArgs[1] = lastId + 1u; // 100,000 instances
                    OutArgs[2] = 0u;
                    OutArgs[3] = 0u;
                    OutArgs[4] = 0u;
                    OutCount[0] = 1u;
                }
                """);

            var drawSlang = Path.Combine(tempDir.FullName, "bindless_scene.slang");
            File.WriteAllText(drawSlang, """
                import sundex;
                import sundex_bindless;

                struct PushData
                {
                    uint64_t PositionsAddr;
                    uint64_t MaterialsAddr;
                    uint Tex0;
                    uint Tex1;
                };
                [[vk::push_constant]] ConstantBuffer<PushData> Push;

                struct VSOut
                {
                    float4 pos : SV_Position;
                    nointerpolation uint texIndex : TEXCOORD0;
                };

                [shader("vertex")]
                VSOut vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID)
                {
                    float* posPtr = (float*)Push.PositionsAddr;
                    uint baseF = vid * 3u;
                    float3 p = float3(posPtr[baseF], posPtr[baseF + 1u], posPtr[baseF + 2u]);
                    uint* mats = (uint*)Push.MaterialsAddr;
                    uint matId = mats[iid];

                    VSOut o;
                    o.pos = float4(p, 1.0);
                    o.texIndex = (matId == 0u) ? Push.Tex0 : Push.Tex1;
                    return o;
                }

                [shader("fragment")]
                float4 fragmentMain(VSOut i) : SV_Target0
                {
                    return sxTextures[NonUniformResourceIndex(i.texIndex)].SampleLevel(sxSamplers[0], float2(0.5, 0.5), 0.0);
                }
                """);

            var engineBt = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "Engine", "Sundex.Engine", "buildTransitive"));
            var compBundle = ShaderBundleCompiler.Compile(compSlang, new ShaderCompileOptions
            {
                IncludeDirectories = [engineBt],
                VulkanOnly = true
            });
            var drawBundle = ShaderBundleCompiler.Compile(drawSlang, new ShaderCompileOptions
            {
                IncludeDirectories = [engineBt],
                VulkanOnly = true
            });

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), Title = "VkBindlessSceneGpuTests", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var compShader = new Shader(null, "emit_indirect", compBundle);
            using var drawShader = new Shader(null, "bindless_scene", drawBundle);
            var compPipe = new ComputePipeline(compShader);
            var drawPipe = new Pipeline(new PipelineDescription(drawShader, []) { Raster = new RasterState(CullMode.None) });
            var cam = new TestCamera(new Vector2i(64, 64));

            using var tex0 = new GPUTexture { Width = 4, Height = 4, MipmapMode = MipmapMode.Disabled };
            using var tex1 = new GPUTexture { Width = 4, Height = 4, MipmapMode = MipmapMode.Disabled };
            var px0 = new byte[4 * 4 * 4];
            var px1 = new byte[4 * 4 * 4];
            for (var i = 0; i < 16; i++)
            {
                px0[i * 4 + 0] = 0; px0[i * 4 + 1] = 200; px0[i * 4 + 2] = 50; px0[i * 4 + 3] = 255;
                px1[i * 4 + 0] = 220; px1[i * 4 + 1] = 40; px1[i * 4 + 2] = 60; px1[i * 4 + 3] = 255;
            }
            tex0.QueueUpload(0, 0, px0);
            tex1.QueueUpload(0, 0, px1);

            using var meshPool = new MeshPool();
            var mesh = MakeQuadMesh();
            var mh = meshPool.Add(mesh);

            using var scene = new GpuScene(100_000);
            for (var i = 0; i < 100_000; i++)
                scene.AddInstance(Matrix4.Identity, mh, (uint)(i & 1), rayMask: 0xFF);
            Assert.Equal(100_000, scene.InstanceCount);

            using var argsBuf = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, 32);
            using var countBuf = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, 16);

            var cmd = device.BeginFrame();
            var slot0 = device.RegisterBindless(tex0);
            var slot1 = device.RegisterBindless(tex1);
            Assert.True(slot0 >= 0 && slot1 >= 0 && slot0 != slot1);
            Assert.Equal(slot0, tex0.BindlessIndex);
            Assert.Equal(slot1, tex1.BindlessIndex);
            meshPool.SyncToGpu(cmd);
            scene.SyncToGpu(cmd);

            // Realize PositionBuffer + IndexBuffer via SetStorageBuffer so DeviceAddress is populated
            cmd.SetStorageBuffer(2, argsBuf, writable: true);
            cmd.SetStorageBuffer(3, countBuf, writable: true);
            cmd.SetStorageBuffer(4, meshPool.PositionBuffer, writable: false);
            cmd.SetComputePipeline(compPipe);
            cmd.PushConstants(new ComputePush
            {
                FlagsAddr = scene.FlagBuffer.DeviceAddress,
                InstanceCount = (uint)scene.InstanceCount,
                IndexCount = mh.IndexCount
            });
            cmd.Dispatch(1);

            cmd.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
            cmd.SetView(cam.GetVPMatrix());
            cmd.SetPipeline(drawPipe);
            cmd.PushConstants(new ScenePush
            {
                PositionsAddr = meshPool.PositionBuffer.DeviceAddress,
                MaterialsAddr = scene.MaterialIndexBuffer.DeviceAddress,
                Tex0 = (uint)slot0,
                Tex1 = (uint)slot1
            });
            cmd.SetIndexBuffer(meshPool.IndexBuffer);
            cmd.DrawIndexedIndirectCount(argsBuf, 0, countBuf, 0, maxDrawCount: 1);
            cmd.EndPass();

            var resultPixels = new byte[64 * 64 * 4];
            device.ReadPixels(new Box2i(0, 0, 64, 64), resultPixels);
            device.EndFrame();

            // Last instance (99,999, matId=1) draws tex1 (220, 40, 60, 255) over the viewport
            Assert.InRange(resultPixels[0], 216, 224);
            Assert.InRange(resultPixels[1], 36, 44);
            Assert.InRange(resultPixels[2], 56, 64);
            Assert.Equal(255, resultPixels[3]);

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void Preload_And_IsResident_StreamsOverTransferQueue_WithoutStalling()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tempDir = Directory.CreateTempSubdirectory("sundex-d5-stream-");
        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var streamSlang = Path.Combine(tempDir.FullName, "stream_sample.slang");
            File.WriteAllText(streamSlang, """
                import sundex;
                import sundex_bindless;

                struct PushData { uint TexIndex; };
                [[vk::push_constant]] ConstantBuffer<PushData> Push;

                struct VSOut { float4 pos : SV_Position; };
                [shader("vertex")]
                VSOut vertexMain(uint vid : SV_VertexID)
                {
                    float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
                    VSOut o;
                    o.pos = float4(pts[vid], 0, 1);
                    return o;
                }
                [shader("fragment")]
                float4 fragmentMain(VSOut i) : SV_Target0
                {
                    return sxTextures[NonUniformResourceIndex(Push.TexIndex)].SampleLevel(sxSamplers[0], float2(0.5, 0.5), 0.0);
                }
                """);

            var engineBt = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "Engine", "Sundex.Engine", "buildTransitive"));
            var bundle = ShaderBundleCompiler.Compile(streamSlang, new ShaderCompileOptions
            {
                IncludeDirectories = [engineBt],
                VulkanOnly = true
            });

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(32, 32), Title = "VkStreamTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            using var shader = new Shader(null, "stream_sample", bundle);
            var pipe = new Pipeline(new PipelineDescription(shader, []));
            var cam = new TestCamera(new Vector2i(32, 32));

            using var tex = new GPUTexture { Width = 64, Height = 64, MipmapMode = MipmapMode.Disabled };
            var data = new byte[64 * 64 * 4];
            for (var i = 0; i < 64 * 64; i++)
            {
                data[i * 4 + 0] = 40;
                data[i * 4 + 1] = 180;
                data[i * 4 + 2] = 220;
                data[i * 4 + 3] = 255;
            }
            tex.QueueUpload(0, 0, data);

            device.Preload(tex);
            for (var f = 0; f < 10 && !device.IsResident(tex); f++)
            {
                device.BeginFrame();
                device.EndFrame();
                Thread.Sleep(5);
            }
            Assert.True(device.IsResident(tex));

            var slot = device.RegisterBindless(tex);
            Assert.True(slot >= 0);

            var cmd = device.BeginFrame();
            cmd.BeginPass(new PassDescription(ClearColor: new Vector4(0, 0, 0, 1)));
            cmd.SetView(cam.GetVPMatrix());
            cmd.SetPipeline(pipe);
            cmd.PushConstants((uint)slot);
            cmd.Draw(3);
            cmd.EndPass();
            var px = new byte[32 * 32 * 4];
            device.ReadPixels(new Box2i(0, 0, 32, 32), px);
            device.EndFrame();

            Assert.InRange(px[0], 36, 44);
            Assert.InRange(px[1], 176, 184);
            Assert.InRange(px[2], 216, 224);
            Assert.Equal(255, px[3]);

            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }
}
