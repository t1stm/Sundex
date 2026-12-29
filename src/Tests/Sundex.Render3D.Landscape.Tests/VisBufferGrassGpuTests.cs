using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class VisBufferGrassGpuTests(ITestOutputHelper output)
{
    private const int Size = 256;

    /// <summary>
    ///     Grass, ground and a mesh between them look the same in both modes with ray-traced light, which reads the normals that
    ///     each of them hands over. A lake refracts and reflects them.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public void TracedLightOnGrass_MatchesForward(int samples, bool lake)
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                          !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")),
            "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        using var logger = new LoggerConfiguration().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(Size, Size), Title = "VisBufferGrassTest", StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        Assert.SkipUnless(device.Capabilities.SupportsRayQuery, "No ray queries.");
        var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);

        var forward = Render(OpaquePipelineMode.ForwardPlus);
        var again = Render(OpaquePipelineMode.ForwardPlus);
        var vis = Render(OpaquePipelineMode.VisibilityBuffer);
        var (noise, _) = Difference(forward, again);
        var (difference, bias) = Difference(forward, vis);
        output.WriteLine($"{samples} samples{(lake ? ", lake" : "")}: mean difference {difference:F3} of 255 (bias {bias:F3}), Forward+ twice {noise:F3}");
        Assert.True(difference < noise * 1.5 + 0.5 && Math.Abs(bias) < 0.25, $"The modes differ by {difference:F3}, bias {bias:F3}; Forward+ by {noise:F3} from itself.");

        byte[] Render(OpaquePipelineMode mode)
        {
            using var renderer = LandscapeRenderer.Create(device);
            (renderer.AutoExposure, renderer.Samples, renderer.OpaquePipeline) = (false, samples, mode);
            (renderer.RtGiQuality, renderer.RtLightShadowSoftness) = (RtGiQuality.FinalGatherHalfRes, 1f);
            var level = new Level { Name = "VisBufferGrassTest", Generator = LevelGenerator.Flat, Seed = 7 };
            if (lake)
                level.WaterBodies.Add(new LevelWaterBody
                {
                    Name = "Lake", Kind = WaterBodyKind.Lake, Elevation = 0.4f, Center = new Vector2(0f, -9f), HalfExtents = new Vector2(12f, 6.5f)
                });
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level,
                new LevelRuntimeOptions { EnableGrass = true, EnablePhysics = false });
            var box = ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f);
            box.Materials = [new CookedMaterial()];
            box.Submeshes = [new SubmeshDescriptor { IndexCount = (uint)box.Indices.Length, BoundsMin = box.BoundsMin, BoundsMax = box.BoundsMax }];
            box.Lods = [new LodDescriptor { SubmeshCount = 1 }];
            box.BuildMeshlets();
            var material = runtime.Scene.Materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.8f, 0.3f, 0.2f, 1f), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.8f)
            });
            runtime.Scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(0f, 0.6f, -3f), runtime.Scene.MeshPool.Add(box), material);
            var camera = new PerspectiveCamera(new Vector3(0f, 1.6f, 0f), new Vector2i(Size, Size))
            {
                Front = Vector3.Normalize(new Vector3(0f, -0.35f, -1f)), Up = Vector3.UnitY
            };
            camera.UpdateMatrix();
            var pixels = new byte[Size * Size * 4];
            const int frames = 60;
            for (var f = 0; f < frames; f++)
            {
                runtime.Update(1f / 60f);
                runtime.PrepareFrame(camera.Position);
                var commands = device.BeginFrame();
                renderer.RenderFrame(commands, runtime.Scene, camera, Size, Size, 1f / 60f);
                if (f == frames - 1) device.ReadPixels(new Box2i(0, 0, Size, Size), pixels);
                device.EndFrame();
            }
            Assert.Equal(mode == OpaquePipelineMode.VisibilityBuffer, renderer.VisBufferActive);
            Assert.True(runtime.World.GpuGrass!.LastStats.Lod0Patches > 0, "There is no grass.");
            return pixels;
        }

        static (double Mean, double Bias) Difference(byte[] a, byte[] b)
        {
            var (sum, signed) = (0L, 0L);
            for (var i = 0; i < a.Length; i++)
            {
                if (i % 4 == 3) continue;
                sum += Math.Abs(b[i] - a[i]);
                signed += b[i] - a[i];
            }
            return (sum / (a.Length * 0.75), signed / (a.Length * 0.75));
        }
    }

    [Theory]
    [InlineData(1, 2.0f, CustomOcclusion.Forward, true, true, false)]
    [InlineData(4, 2.0f, CustomOcclusion.Forward, true, true, false)]
    [InlineData(1, 0.0f, CustomOcclusion.Forward, true, true, false)]
    [InlineData(4, 0.0f, CustomOcclusion.Forward, true, true, false)]
    [InlineData(1, 2.0f, CustomOcclusion.TwoPhase, true, true, false)]
    [InlineData(4, 2.0f, CustomOcclusion.TwoPhase, true, true, false)]
    [InlineData(1, 2.0f, CustomOcclusion.Forward, false, true, false)]
    [InlineData(4, 2.0f, CustomOcclusion.Forward, false, true, false)]
    [InlineData(1, 2.0f, CustomOcclusion.Forward, true, false, false)]
    [InlineData(4, 2.0f, CustomOcclusion.Forward, true, false, false)]
    [InlineData(1, 2.0f, CustomOcclusion.Forward, true, true, true)]
    public void Grass_MatchesForward(int samples, float season, CustomOcclusion occlusion, bool meshShaders, bool visBuffer, bool movingCamera) =>
        VisBufferLandscape.RunOnGpu((device, assets) =>
        {
            var fwd = VisBufferLandscape.Render(device, samples, OpaquePipelineMode.ForwardPlus, occlusion, Build);
            var vis = VisBufferLandscape.Render(device, samples, OpaquePipelineMode.VisibilityBuffer, occlusion, Build);
            Assert.True(vis.Active, "Visibility buffer did not activate.");

            var grassSamples = 0;
            var fallbackSamples = 0;
            for (var i = 0; i < vis.Ids.Length; i++)
            {
                var kind = (uint)vis.Ids[i] >> 28;
                if (kind == (uint)VisKind.Grass) grassSamples++;
                else if (kind == 15u) fallbackSamples++;
            }
            if (visBuffer) Assert.True(grassSamples > 300 * samples, $"Too few grass vis samples: {grassSamples}");
            else Assert.True(fallbackSamples > 300 * samples, $"Too few grass fallback samples: {fallbackSamples}");

            var (colorSum, velSum, colorCount, normalDiffs) = (0.0, 0.0, 0, 0);
            var pixels = VisBufferLandscape.Width * VisBufferLandscape.Height;
            for (var p = 0; p < pixels; p++)
            {
                var isGrass = false;
                for (var s = 0; s < samples; s++)
                {
                    var kind = (uint)vis.Ids[p * samples + s] >> 28;
                    if (visBuffer ? kind == (uint)VisKind.Grass : kind == 15u) isGrass = true;
                }
                if (!isGrass) continue;
                for (var c = 0; c < 3; c++)
                    colorSum += Math.Abs(vis.Color[p * 4 + c] - fwd.Color[p * 4 + c]);
                velSum += Math.Abs(vis.Velocity[p * 4] - fwd.Velocity[p * 4]) + Math.Abs(vis.Velocity[p * 4 + 1] - fwd.Velocity[p * 4 + 1]);
                colorCount += 3;
                if (samples == 1 && Math.Abs(vis.Normals[p * 4 + 3] - fwd.Normals[p * 4 + 3]) > 0.05f) normalDiffs++;
            }
            var meanColor = colorSum / Math.Max(colorCount, 1);
            var meanVel = velSum / Math.Max(colorCount / 3 * 2, 1);
            output.WriteLine($"{samples}x s={season} {occlusion} mesh={meshShaders} vis={visBuffer} move={movingCamera}: grass={grassSamples} fb={fallbackSamples} color={meanColor:F4} vel={meanVel:F5} nrDiffs={normalDiffs}");
            Assert.True(meanColor < (samples == 1 ? 0.015 : 0.05), $"Color mismatch: {meanColor:F4}");
            Assert.True(meanVel < (samples == 1 ? 0.002 : 0.01), $"Velocity mismatch: {meanVel:F5}");

            VisBufferLandscape.View Build(ReferenceRenderer3D renderer)
            {
                var level = new Level { Name = "VisGrassTest", Generator = LevelGenerator.Flat, Seed = 7 };
                // Forward+ without mesh shaders caps each bucket at 65535 blades (grass_blades.slang); bound the test field so both modes draw all blades.
                if (!meshShaders) (level.Bounds, level.Outside) = (new LevelBounds(new Vector2i(-2, -2), new Vector2i(2, 2)), LevelOutside.Void);
                level.Environment = level.Environment with { Season = season };
                var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level,
                    new LevelRuntimeOptions { EnableGrass = true, EnablePhysics = false });
                runtime.Scene.CustomGeometry.RemoveAll(c => c is GpuTrees or GpuDistantTrees or GpuFallingLeaves or GpuPrecipitation);
                runtime.World.GpuGrass!.VisBuffer = visBuffer;
                runtime.World.GpuGrass!.VisBufferMsaa = visBuffer;
                var camera = new PerspectiveCamera(new Vector3(0f, 1.5f, 0f), new Vector2i(VisBufferLandscape.Width, VisBufferLandscape.Height))
                {
                    Front = Vector3.Normalize(new Vector3(0.2f, -0.35f, -1f)), Up = Vector3.UnitY
                };
                camera.UpdateMatrix();
                Action<int>? step = movingCamera ? f =>
                {
                    camera.Position = new Vector3(f * 0.05f, 1.5f, -f * 0.08f);
                    camera.UpdateMatrix();
                } : null;
                return new VisBufferLandscape.View(runtime, camera, step);
            }
        }, withoutFeature: meshShaders ? null : "mesh-shader");
}
