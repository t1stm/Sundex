using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class LitPipelineGpuTests(ITestOutputHelper output)
{
    /// <summary>The ground takes a light probe's light once the scene has one, and without any the pipelines leave probes out.</summary>
    [Fact]
    public void Ground_TakesProbeLight_OnlyWithAProbeInTheScene()
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        using var logger = new LoggerConfiguration().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "LitPipelineTest", StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
        using var renderer = LandscapeRenderer.Create(device);
        renderer.AutoExposure = false;
        renderer.RtGiQuality = RtGiQuality.Off;
        using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer,
            new Level { Name = "LitPipelineTest", Generator = LevelGenerator.Flat, Seed = 7 },
            new LevelRuntimeOptions { EnableGrass = true, EnablePhysics = false });
        var camera = new PerspectiveCamera(new Vector3(0f, 6f, 0f), new Vector2i(128, 128))
        {
            Front = Vector3.Normalize(new Vector3(0f, -1f, -0.6f)), Up = Vector3.UnitY
        };
        camera.UpdateMatrix();

        var without = Redness();
        runtime.Scene.Probes.AddProbe(Vector3.Zero, new Vector3(40f), Quaternion.Identity, blendDistance: 1f, priority: 1, specularCubeBindlessIndex: -1, maxMip: 0,
            sh: SphericalHarmonicsL2.FromConstant(new Vector3(4f, 0f, 0f)));
        var with = Redness();
        runtime.Scene.Probes.Clear();
        var again = Redness();

        output.WriteLine($"red over green: {without:F3} without a probe, {with:F3} with a red one, {again:F3} after removing it");
        Assert.True(with > without * 1.5, "The probe does not light the ground.");
        Assert.Equal(without, again, 0.05);

        double Redness()
        {
            var pixels = new byte[128 * 128 * 4];
            for (var f = 0; f < 4; f++)
            {
                runtime.Update(1f / 60f);
                runtime.PrepareFrame(camera.Position);
                var commands = device.BeginFrame();
                renderer.RenderFrame(commands, runtime.Scene, camera, 128, 128, 1f / 60f);
                if (f == 3) device.ReadPixels(new Box2i(0, 0, 128, 128), pixels);
                device.EndFrame();
            }
            long red = 0, green = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                red += pixels[i];
                green += pixels[i + 1];
            }
            return (double)red / Math.Max(green, 1);
        }
    }
}
