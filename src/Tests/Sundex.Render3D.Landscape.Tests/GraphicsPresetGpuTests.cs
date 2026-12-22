using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Editor;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class GraphicsPresetGpuTests(ITestOutputHelper output)
{
    /// <summary>
    ///     Potato leaves far less forest to draw than Low and no sun shadow casters, Low brings it all back, and an
    ///     upscaler's jitter doesn't regenerate the trees under a still camera.
    /// </summary>
    [Fact]
    public void Potato_DrawsFarLessThanLow()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(320, 180), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var runtime = new GameRuntime(logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device, new EditorCpuPerfReproTests.OffscreenHost(window));
        runtime.Initialize();
        var dir = Directory.CreateTempSubdirectory("sundex-presets-").FullName;
        LevelFile.Save(new Level(), dir);
        var editor = new EditorScene(runtime, dir);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        runtime.Update(1.0 / 60.0, default, default);
        var world = editor.ActiveWorld;
        Assert.SkipUnless(world.GpuTrees is not null, "Needs mesh shaders.");
        var state = (EditorState)typeof(EditorScene).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!;

        var low = StatsAt("Low");
        var potato = StatsAt("Potato");
        Assert.Equal(low, StatsAt("Low"));
        Assert.True(potato.Trees.StreamedTrees < low.Trees.StreamedTrees * 0.3);
        Assert.True(potato.Trees.Leaves < low.Trees.Leaves * 0.5);
        Assert.True(potato.Trees.StemSegments < low.Trees.StemSegments * 0.5);
        Assert.True(low.Trees.FarCascadeCasters > 0);
        Assert.Equal(0u, potato.Trees.FarCascadeCasters);
        Assert.True(potato.Grass < low.Grass * 0.6);
        Assert.Equal(0u, StatsAt("Ultra").Trees.OverflowFlags);

        editor.Renderer.UseJitter = true;
        var builds = typeof(GpuTrees).GetField("_statsWriteSlot", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Frames(1);
        var before = (int)builds.GetValue(world.GpuTrees)!;
        Frames(3);
        Assert.Equal(before, (int)builds.GetValue(world.GpuTrees)!);
        editor.Shutdown();
        Directory.Delete(dir, true);

        (GpuTreeStats Trees, int Grass) StatsAt(string preset)
        {
            state.OnPickGraphicsPreset!(preset);
            Thread.Sleep(60); // The panel applies it a moment later, to show its message first.
            Frames(2);
            Assert.Equal(preset, state.GraphicsPreset.Peek);
            // The trees and grass stream in the background, and a new placement replaces the old one when all of it is in.
            for (var i = 0; i < 60 && (i < 5 || world.PendingPlacement is not null); i++)
            {
                Thread.Sleep(200);
                Frames(1);
            }
            Assert.Null(world.PendingPlacement);
            Frames(12);
            var grass = world.GpuGrass!.LastStats;
            var stats = (world.GpuTrees!.LastStats, grass.Lod0Patches + grass.Lod1Patches + grass.Lod2Patches);
            output.WriteLine($"{preset}: {stats}, grass {grass}");
            return stats;
        }

        void Frames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                runtime.Update(0.1, default, default);
                runtime.Render(0.1);
            }
        }
    }
}
