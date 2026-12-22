using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Editor;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class RtTreeDetailGpuTests(ITestOutputHelper output)
{
    /// <summary>The ray-traced trees get simpler with the tree detail setting, and come back as they were.</summary>
    [Fact]
    public void RayTracedTrees_FollowTheTreeDetail()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(480, 270), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var runtime = new GameRuntime(logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device, new EditorCpuPerfReproTests.OffscreenHost(window));
        runtime.Initialize();
        var dir = Directory.CreateTempSubdirectory("sundex-rt-trees-").FullName;
        LevelFile.Save(new Level { Generator = LevelGenerator.Flat }, dir);
        var editor = new EditorScene(runtime, dir);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        runtime.Update(1.0 / 60.0, default, default);
        var trees = editor.ActiveWorld.GpuTrees;
        Assert.SkipUnless(editor.Renderer.SupportsRayTracing && trees is not null, "Needs ray tracing and mesh shaders.");

        var high = CountAt(TreeDetail.High);
        var medium = CountAt(TreeDetail.Medium);
        var low = CountAt(TreeDetail.Low);
        var highAgain = CountAt(TreeDetail.High);
        output.WriteLine($"Leaf cards and bark triangles: High {high}, Medium {medium}, Low {low}");
        Assert.True(medium.Leaves < high.Leaves * 0.9 && low.Leaves < medium.Leaves * 0.9, $"High {high}, Medium {medium}, Low {low}");
        Assert.True(medium.Bark < high.Bark * 0.9 && low.Bark < medium.Bark * 0.9, $"High {high}, Medium {medium}, Low {low}");
        Assert.Equal(high, highAgain);
        editor.Shutdown();
        Directory.Delete(dir, true);

        // What's in every live tree shape, leaving out the unused slots: leaves at NaN and triangles of vertex 0.
        (int Leaves, int Bark) CountAt(TreeDetail detail)
        {
            editor.ActiveWorld.TreeDetail = detail;
            Frame();
            for (var i = 0; i < 100 && trees!.RtArchetypeBlasesBuilt < trees.RtTotalArchetypeBlases; i++) Frame();
            Assert.True(trees!.RtTotalArchetypeBlases > 0);
            Assert.Equal(trees.RtTotalArchetypeBlases, trees.RtArchetypeBlasesBuilt);

            var (leaves, bark) = (0, 0);
            var shapes = (Array)typeof(GpuTrees).GetField("_rtArchetypes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(trees)!;
            foreach (var shape in shapes)
            {
                GpuOnlyBuffer? Buffer(string name) => (GpuOnlyBuffer?)shape.GetType().GetField(name)!.GetValue(shape);
                if (Buffer("FullLeafVerts") is not { } leafVerts) continue;
                var verts = MemoryMarshal.Cast<byte, float>(Read(leafVerts));
                for (var v = 0; v < verts.Length; v += 4 * 6)
                    if (!float.IsNaN(verts[v])) leaves++;

                // Lamp shadows see every drawn twig, eight vertices each, so none may fall off the end of the buffer.
                var lampVerts = MemoryMarshal.Cast<byte, float>(Read(Buffer("LampLeafVerts")!));
                Assert.False(float.IsNaN(lampVerts[0]));
                Assert.True(float.IsNaN(lampVerts[^(8 * 6)]), "The lamp leaves don't fit their buffer.");
                var indices = MemoryMarshal.Cast<byte, uint>(Read(Buffer("FullStemIndices")!));
                for (var t = 0; t < indices.Length; t += 3)
                    if (indices[t] != 0) bark++;
            }
            return (leaves, bark);
        }

        byte[] Read(GpuOnlyBuffer buffer)
        {
            using var readback = new ReadbackBuffer(buffer.Capacity);
            var commands = device.BeginFrame();
            commands.CopyToReadback(buffer, 0, readback, buffer.Capacity);
            device.EndFrame();
            var bytes = new byte[buffer.Capacity];
            for (var i = 0; i < 100 && !readback.TryRead(bytes, out _); i++) Frame();
            return bytes;
        }

        // Only what the renderer does for the traced trees: a whole frame takes seconds on a CPU driver.
        void Frame()
        {
            var commands = device.BeginFrame();
            commands.CompactPendingBlases();
            var budget = new RtBuildBudget(4, 8UL * 1024UL * 1024UL);
            trees.PrepareRtGeometry(commands, default, ref budget);
            device.EndFrame();
        }
    }
}
