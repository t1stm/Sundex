using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class BakedMapsGpuTests(ITestOutputHelper output)
{
    /// <summary>Bark repeats around and along a trunk, so its edges have to meet, and it has to have furrows and plates.</summary>
    [Fact]
    public void BakedBark_HasReliefAndNoSeams()
    {
        TreeBark? bark = null;
        try
        {
            Measure(["oak", "spruce"], (commands, shaders) => (bark = new TreeBark(shaders)).Bake(commands),
                commands => bark!.Bind(commands, shaded: false));
        }
        finally
        {
            bark?.Dispose();
        }
    }

    /// <summary>The baked soil and rock repeat every few metres in both directions.</summary>
    [Fact]
    public void BakedGround_HasReliefAndNoSeams()
    {
        GroundMaps? ground = null;
        try
        {
            Measure(["soil", "rock"], (commands, shaders) => (ground = new GroundMaps(shaders)).Bake(commands), commands =>
            {
                commands.SetTexture(17, ground!.Soil, Sampler.LinearMipmapRepeat);
                commands.SetTexture(19, ground.Rock, Sampler.LinearMipmapRepeat);
            });
        }
        finally
        {
            ground?.Dispose();
        }
    }

    private void Measure(string[] names, Action<ICommandList, ShaderPool> bake, Action<ICommandList> bind)
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        var size = 4 * Marshal.SizeOf<Vector4>();
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
        var probe = new ComputePipeline(assets.ShaderPool.GetOrLoad("Assets/Shaders/baked_map_probe"));
        using var buffer = new GpuOnlyBuffer(BufferUsage.Storage, size);
        using var readback = new ReadbackBuffer(size);

        var commands = device.BeginFrame();
        bake(commands, assets.ShaderPool);
        commands.SetComputePipeline(probe);
        commands.SetStorageBuffer(0, buffer, writable: true);
        bind(commands);
        commands.Dispatch(1);
        commands.CopyToReadback(buffer, 0, readback, size);
        device.EndFrame();

        var results = new Vector4[4];
        var read = false;
        for (var i = 0; i < 100 && !read; i++)
        {
            device.BeginFrame();
            device.EndFrame();
            read = readback.TryRead(MemoryMarshal.AsBytes(results.AsSpan()), out _);
        }
        Assert.True(read);

        for (var map = 0; map < 2; map++)
        {
            var steps = results[map * 2];
            var range = results[map * 2 + 1].Xy;
            output.WriteLine($"{names[map]}: steps {steps}, height {range}");
            Assert.True(steps.X < steps.Y * 1.25f, $"The {names[map]} has a seam between left and right.");
            Assert.True(steps.Z < steps.W * 1.25f, $"The {names[map]} has a seam between top and bottom.");
            Assert.True(range.Y - range.X > 0.5f, $"The {names[map]} has no relief.");
        }
    }
}
