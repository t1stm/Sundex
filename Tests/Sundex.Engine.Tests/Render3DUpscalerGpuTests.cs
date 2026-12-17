using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DUpscalerGpuTests(ITestOutputHelper output)
{
    private const int Width = 640, Height = 360, Frames = 24;

    /// <summary>
    ///     Half-size frames from a moving camera resolve close to a full-size frame. Wrong motion vectors, jitter or
    ///     depth would smear the history over it, and the image would be no closer than a bilinear stretch.
    /// </summary>
    [Theory]
    [InlineData(Upscaler.Fsr3)]
    [InlineData(Upscaler.Fsr4)]
    public void Upscaler_ResolvesAMovingCameraCloserThanABilinearStretch(Upscaler upscaler)
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(Width, Height), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(device);
        using var renderer = new ReferenceRenderer3D(device);
        var unavailable = renderer.UpscalerUnavailableReason(upscaler);
        Assert.SkipUnless(unavailable is null, unavailable ?? "");

        var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Width, Height)) { NearPlane = 0.1f };
        // Eight samples a pixel is the closest there is to what the upscalers accumulate.
        var reference = Render(Upscaler.Off, 1f, 8);
        var stretched = Difference(reference, Render(Upscaler.Off, 0.5f, 1));
        var upscaled = Difference(reference, Render(upscaler, 0.5f, 1));

        Assert.Equal(upscaler, renderer.ActiveUpscaler);
        Assert.Null(renderer.UpscalerUnavailableReason(upscaler));
        output.WriteLine($"Mean difference from full size: {upscaler} {upscaled:F2}, bilinear {stretched:F2}");
        Assert.True(upscaled < stretched, $"{upscaler} differs by {upscaled:F2}, a bilinear stretch by {stretched:F2}.");

        byte[] Render(Upscaler mode, float scale, int samples)
        {
            (renderer.Upscaler, renderer.RenderScale, renderer.Samples) = (mode, scale, samples);
            renderer.ResetTemporalHistory();
            var pixels = new byte[Width * Height * 4];
            for (var frame = 1; frame <= Frames; frame++)
            {
                camera.Position = new Vector3(-2f + 4f * frame / Frames, 4f, 14f);
                camera.LookAt(new Vector3(0f, 2f, 0f));
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, Width, Height);
                if (frame == Frames) device.ReadPixels(new Box2i(0, 0, Width, Height), pixels);
                device.EndFrame();
            }
            return pixels;
        }
    }

    private static double Difference(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++)
            if (i % 4 != 3) sum += Math.Abs(a[i] - b[i]);
        return sum / (a.Length * 0.75);
    }
}
