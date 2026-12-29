using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Editor;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Frames of a landscape, read back, for the tests that compare the visibility buffer with Forward+.</summary>
internal static class VisBufferLandscape
{
    public const int Width = 317, Height = 243;

    private static readonly Lazy<ShaderBundle[]> Copies = new(() => [CopyShader("float4"), CopyShader("uint2"), CopyShader("uint2", 4), CopyShader("float4", toTexture: true)]);

    /// <summary>A frame read back: linear color, normals with roughness, motion, depth, and the visibility buffer's two words of each sample.</summary>
    public sealed record Frame(float[] Color, float[] Normals, float[] Velocity, float[] Depth, float[] DominantDepth, ulong[] Ids, bool Active);

    /// <summary>What a scene shows. <paramref name="Step" /> runs before each frame, with its number.</summary>
    public sealed record View(LevelRuntime Runtime, PerspectiveCamera Camera, Action<int>? Step = null);

    /// <summary>The last of a few frames that show what <paramref name="build" /> makes.</summary>
    public static Frame Render(IGraphicsDevice device, int samples, OpaquePipelineMode mode, CustomOcclusion occlusion, Func<ReferenceRenderer3D, View> build)
    {
        using var renderer = LandscapeRenderer.Create(device);
        (renderer.Samples, renderer.OpaquePipeline, renderer.LinearHdrOutput, renderer.AutoExposure) = (samples, mode, true, false);
        // Without rays, two runs of one mode agree. The light in screen space takes the normals from before the shading.
        (renderer.RtGiQuality, renderer.ScreenSpaceGi, renderer.ContactShadows) = (RtGiQuality.Off, true, false);
        (renderer.AmbientOcclusion, renderer.BentNormals, renderer.CustomOcclusionCulling) = (true, true, occlusion);
        var view = build(renderer);
        using var runtime = view.Runtime;
        var depth = new DepthKeeper();
        runtime.Scene.CustomGeometry.Add(depth);
        using var target = Texture(TextureFormat.Rgba16Float);
        var copies = Copies.Value.Select((bundle, i) => new Shader(null, $"terrainCopy{i}", bundle)).ToArray();
        var buffers = new ReadbackBuffer?[6];
        const int frames = 12;
        for (var f = 0; f < frames + 3; f++)
        {
            if (f < frames) view.Step?.Invoke(f);
            runtime.Update(1f / 60f);
            runtime.PrepareFrame(view.Camera.Position);
            var commands = device.BeginFrame();
            // The later ones only wait for the readbacks.
            renderer.RenderFrame(commands, runtime.Scene, view.Camera, Width, Height, 1f / 60f, target);
            if (f == frames - 1)
            {
                buffers[0] = Copy(commands, target, copies[0]);
                buffers[1] = Copy(commands, renderer.RtFinalGather!.NormalRoughnessResolved, copies[0]);
                buffers[2] = Copy(commands, renderer.LastVelocityTexture!, copies[0]);
                buffers[3] = Copy(commands, depth.Depth!, copies[0]);
                if (renderer.DominantDepthTexture is { } dominant) buffers[4] = Copy(commands, dominant, copies[0]);
                if (renderer.VisBufferActive) buffers[5] = Copy(commands, renderer.VisBufferTexture!, copies[samples > 1 ? 2 : 1], 2);
            }
            device.EndFrame();
        }
        foreach (var copy in copies) copy.Dispose();
        depth.Dispose();
        var words = buffers.Select(Read).ToArray();
        return new Frame(Floats(words[0]), Floats(words[1]), Floats(words[2]), Floats(words[3]), Floats(words[4]),
            MemoryMarshal.Cast<uint, ulong>(words[5]).ToArray(), renderer.VisBufferActive);

        static float[] Floats(uint[] words) => Array.ConvertAll(words, BitConverter.UInt32BitsToSingle);

        static uint[] Read(ReadbackBuffer? buffer)
        {
            using (buffer)
            {
                if (buffer is null) return [];
                var values = new uint[buffer.ByteSize / sizeof(uint)];
                Assert.True(buffer.TryRead(MemoryMarshal.AsBytes(values.AsSpan()), out _), "Not ready.");
                return values;
            }
        }
    }

    /// <summary>Keeps the frame's depth, which has other uses for its memory once the frame is drawn.</summary>
    private sealed class DepthKeeper : ICustomGeometry3D, IDisposable
    {
        private readonly Shader _copy = new(null, "terrainDepthCopy", Copies.Value[3]);
        public GPUTexture? Depth { get; private set; }

        public bool DrawsPostProcess => true;

        public void DrawPostProcess(ICommandList commands, in Render3DContext context, GPUTexture hdrInput, GPUTexture hdrOutput)
        {
            Depth ??= Texture(TextureFormat.Rgba32Float);
            foreach (var (from, to) in ((GPUTexture, GPUTexture)[])[(context.SceneDepth!, Depth), (hdrInput, hdrOutput)])
            {
                commands.SetComputePipeline(new ComputePipeline(_copy));
                commands.SetTexture(2, from, Sampler.NearestClamp);
                commands.SetStorageTexture(3, to);
                commands.Dispatch((Width + 7) / 8, (Height + 7) / 8);
            }
        }

        public void Dispose()
        {
            Depth?.Dispose();
            _copy.Dispose();
        }
    }

    private static GPUTexture Texture(TextureFormat format) => new()
    {
        Width = Width, Height = Height, Format = format,
        Usage = TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.Storage, MipLevels = 1, MipmapMode = MipmapMode.Disabled
    };

    private static ShaderBundle CopyShader(string type, int samples = 1, bool toTexture = false)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("sundex-terrain-copy-").FullName, "copy.slang");
        File.WriteAllText(path, $$"""
            [[vk::binding(2, 0)]] {{(samples == 1 ? "Texture2D" : "Sampler2DMS")}}<{{type}}> Source;
            [[vk::binding(3, 0)]] {{(toTexture ? "[[vk::image_format(\"unknown\")]] RWTexture2D" : "RWStructuredBuffer")}}<{{type}}> Values;

            [shader("compute")]
            [numthreads(8, 8, 1)]
            void computeMain(uint2 id : SV_DispatchThreadID)
            {
                uint2 size;
                {{(samples > 1
                    ? "uint n; Source.GetDimensions(size.x, size.y, n); if (all(id < size)) for (uint s = 0; s < n; s++) Values[(id.y * size.x + id.x) * n + s] = Source.Load(int2(id), int(s));"
                    : $"Source.GetDimensions(size.x, size.y); if (all(id < size)) Values[{(toTexture ? "id" : "id.y * size.x + id.x")}] = Source.Load(int3(int2(id), 0));")}}
            }
            """);
        return ShaderBundleCompiler.Compile(path, new ShaderCompileOptions { VulkanOnly = true });
    }

    private static ReadbackBuffer Copy(ICommandList commands, GPUTexture texture, Shader shader, int words = 4)
    {
        using var values = new GpuOnlyBuffer(BufferUsage.Storage, texture.Width * texture.Height * texture.Samples * words * sizeof(uint));
        var readback = new ReadbackBuffer(values.Capacity);
        commands.SetComputePipeline(new ComputePipeline(shader));
        commands.SetTexture(2, texture, Sampler.NearestClamp);
        commands.SetStorageBuffer(3, values, writable: true);
        commands.Dispatch((texture.Width + 7) / 8, (texture.Height + 7) / 8);
        commands.CopyToReadback(values, 0, readback, readback.ByteSize);
        return readback;
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    /// <summary>Runs <paramref name="body" /> with sync validation on, and without a device feature if one is given, and fails when it logs anything.</summary>
    public static void RunOnGpu(Action<IGraphicsDevice, AssetProvider> body, string? withoutFeature = null)
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var (previous, features) = (SundexEnvironment.VulkanValidation, SundexEnvironment.DisabledFeatures);
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        if (withoutFeature is not null) SundexEnvironment.DisabledFeatures = new HashSet<string>(features) { withoutFeature };
        try
        {
            var sink = new CaptureSink();
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), Title = "VisBufferLandscapeTest", StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            body(device, new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly]));
            var problems = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.RenderMessage()).Distinct().ToList();
            Assert.True(problems.Count == 0, "Unexpected logs:\n" + string.Join('\n', problems));
        }
        finally
        {
            (SundexEnvironment.VulkanValidation, SundexEnvironment.DisabledFeatures) = (previous, features);
        }
    }
}
