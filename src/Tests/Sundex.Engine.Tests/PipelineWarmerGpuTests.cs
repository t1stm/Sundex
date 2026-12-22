using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class PipelineWarmerGpuTests
{
    private const int Size = 64;

    private sealed class WarmsItsPipeline(Pipeline pipeline) : ICustomGeometry3D
    {
        public bool Warmed { get; private set; }
        public bool Drawn { get; private set; }

        public void WarmPipelines(in PipelineWarmer3D warmer)
        {
            warmer.Forward(pipeline);
            Warmed = true;
        }

        public void DrawForward(ICommandList commands, in Render3DContext context)
        {
            commands.SetPipeline(pipeline);
            Drawn = true;
        }
    }

    /// <summary>A pipeline warmed for other attachments than the forward pass has would compile a second time when drawn.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public void ForwardPass_DrawsWithTheWarmedPipeline(int samples, bool variableRateShading)
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var reason), reason ?? "Vulkan device unavailable.");
        using var logger = new LoggerConfiguration().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "PipelineWarmerTest", StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var renderer = new ReferenceRenderer3D(device)
        {
            Samples = samples, VariableRateShading = variableRateShading, RtGiQuality = RtGiQuality.Off
        };
        using var scene = new Scene3DData
        {
            MeshPool = new MeshPool(), OpaqueScene = new GpuScene(1), TransparentScene = new GpuScene(1), Materials = new MaterialTable(),
            Lights = new LightTable(), Textures = []
        };
        var pipeline = new Pipeline(new PipelineDescription(new Render3DShaders(device.Capabilities.SupportsTaskShaders).Sky, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual)
        });
        var custom = new WarmsItsPipeline(pipeline);
        scene.CustomGeometry.Add(custom);
        var camera = new PerspectiveCamera(new Vector3(0f, 2f, 9f), new Vector2i(Size, Size));

        renderer.RenderFrame(device.BeginFrame(), scene, camera, Size, Size, 1f / 60f);
        device.EndFrame();

        Assert.True(custom.Warmed && custom.Drawn);
        Assert.Equal(1, ((VkGraphicsDevice)device).Pipelines.VariantCount(pipeline));
    }
}
