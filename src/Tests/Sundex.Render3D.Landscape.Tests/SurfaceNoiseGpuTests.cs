using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class SurfaceNoiseGpuTests(ITestOutputHelper output)
{
    /// <summary>
    ///     The ground and bark shaders compute their slow layers at one point and extend them to the points around it, which
    ///     has to give what computing them at those points would. The water shader takes the slope of its ripples directly.
    /// </summary>
    [Fact]
    public void SlopesOfNoise_MatchTheNoiseAround()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        const int count = 4096;
        var size = count * Marshal.SizeOf<Vector4>();
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
        var probe = new ComputePipeline(assets.ShaderPool.GetOrLoad("Assets/Shaders/surface_noise_probe"));
        using var errors = new GpuOnlyBuffer(BufferUsage.Storage, size);
        using var waterErrors = new GpuOnlyBuffer(BufferUsage.Storage, count * sizeof(float));
        using var readback = new ReadbackBuffer(size);
        using var waterReadback = new ReadbackBuffer(count * sizeof(float));

        var commands = device.BeginFrame();
        commands.SetComputePipeline(probe);
        commands.SetStorageBuffer(0, errors, writable: true);
        commands.SetStorageBuffer(1, waterErrors, writable: true);
        commands.Dispatch(count / 64);
        commands.CopyToReadback(errors, 0, readback, size);
        commands.CopyToReadback(waterErrors, 0, waterReadback, count * sizeof(float));
        device.EndFrame();

        var results = new Vector4[count];
        var waterResults = new float[count];
        var read = false;
        for (var i = 0; i < 100 && !read; i++)
        {
            device.BeginFrame();
            device.EndFrame();
            read = readback.TryRead(MemoryMarshal.AsBytes(results.AsSpan()), out _)
                   && waterReadback.TryRead(MemoryMarshal.AsBytes(waterResults.AsSpan()), out _);
        }
        Assert.True(read);

        var worst = Vector4.Zero;
        foreach (var error in results) worst = Vector4.ComponentMax(worst, error);
        var water = 0f;
        foreach (var error in waterResults) water = MathF.Max(water, error);
        output.WriteLine($"Perlin {worst.X}, warp {worst.Y}, nearest point {worst.Z}, in square cells {worst.W}, water {water}");
        Assert.True(worst.X < 0.005f && worst.Y < 0.02f && worst.Z < 1e-4f && worst.W < 1e-4f);
        Assert.True(water < 0.05f);
    }
}
