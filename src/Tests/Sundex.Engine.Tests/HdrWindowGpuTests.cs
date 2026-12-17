using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class HdrWindowGpuTests
{
    [Fact]
    public void EncodesForHdr10()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend();
        Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");

        var logger = new LoggerConfiguration().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(64, 64), Title = "HdrWindowGpuTests", StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var assets = new AssetProvider(logger, [typeof(Game).Assembly]);
        var encode = new Pipeline(new PipelineDescription(
            assets.ShaderPool.GetOrLoad("Assets/Shaders/HdrWindow"), [], BlendMode.Opaque));
        using var picture = Texture(TextureFormat.Rgba16Float);
        using var encoded = Texture(TextureFormat.Rgba8Unorm);

        // The PQ signal of 203 nits is 58.1%, of 1000 nits 75.2% and of 100 nits 50.8%. Red, at 203 nits, is
        // 127.4, 14.0 and 3.3 nits of BT.2020's primaries.
        Check(new Vector3(0f), [0, 0, 0]);
        Check(new Vector3(1f), [148, 148, 148]);
        Check(new Vector3(MathF.Pow(1000f / 203f, 1f / 2.2f)), [192, 192, 192]);
        Check(new Vector3(MathF.Pow(100f / 203f, 1f / 2.2f)), [130, 130, 130]);
        Check(new Vector3(1f, 0f, 0f), [136, 83, 56]);

        void Check(Vector3 color, byte[] expected)
        {
            var pixel = new byte[4];
            var commands = device.BeginFrame();
            commands.BeginPass(new PassDescription(picture, new Vector4(color, 1f)));
            commands.EndPass();
            commands.BeginPass(new PassDescription(encoded, Vector4.Zero));
            commands.SetPipeline(encode);
            commands.SetTexture(2, picture, Sampler.LinearClamp);
            commands.Draw(3);
            commands.EndPass();
            device.ReadPixels(new Box2i(4, 4, 5, 5), pixel);
            device.EndFrame();
            for (var i = 0; i < 3; i++)
                Assert.True(Math.Abs(pixel[i] - expected[i]) <= 1,
                    $"{color} encoded to {pixel[0]}, {pixel[1]}, {pixel[2]}, not {string.Join(", ", expected)}");
        }
    }

    private static GPUTexture Texture(TextureFormat format) => new()
    {
        Width = 8,
        Height = 8,
        Format = format,
        Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };
}
