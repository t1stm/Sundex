using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class LevelRuntimeGpuTests(ITestOutputHelper output)
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [Fact]
    public void SwitchingLevelsTenTimes_FreesMeshesMaterialsAndTextures()
    {
        if (!HasDisplay()) return;
        var root = Path.Combine(Path.GetTempPath(), "sundex-level-switch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dirA = WriteLevel(root, "A", [new Rgba32(220, 60, 40, 255), new Rgba32(40, 200, 60, 255)]);
            var dirB = WriteLevel(root, "B", [new Rgba32(40, 60, 220, 255), new Rgba32(220, 200, 40, 255)]);

            WithRuntime(LevelFile.Load(dirA), (runtime, render) =>
            {
                render(3);
                Assert.Equal(2, runtime.TextureCount);
                var meshes = runtime.Scene.MeshPool.Meshes.Count;
                var materials = runtime.Scene.Materials.Count;
                var positionBytes = 0;
                var earlyMaxSlot = 0;

                for (var i = 0; i < 10; i++)
                {
                    runtime.SwitchLevel(LevelFile.Load(i % 2 == 0 ? dirB : dirA));
                    render(3);
                    Assert.Equal(3, runtime.Objects.Count);
                    Assert.All(runtime.Objects, o => Assert.NotNull(o.Asset));
                    Assert.Equal(2, runtime.TextureCount);
                    Assert.Equal(2, runtime.Scene.Textures.Count);
                    Assert.Equal(meshes, runtime.Scene.MeshPool.Meshes.Count);
                    Assert.Equal(materials, runtime.Scene.Materials.Count);
                    Assert.Equal(3, runtime.Scene.OpaqueScene.InstanceCount);

                    var maxSlot = runtime.Scene.Textures.Max(t => t.BindlessIndex);
                    output.WriteLine($"Switch {i}: bindless slots up to {maxSlot}, positions {runtime.Scene.MeshPool.PositionBuffer.Capacity} B");
                    // Freed bindless slots return after the frames in flight, so the first two switches set the ceiling.
                    if (i <= 1)
                    {
                        earlyMaxSlot = Math.Max(earlyMaxSlot, maxSlot);
                        positionBytes = runtime.Scene.MeshPool.PositionBuffer.Capacity;
                    }
                    else
                    {
                        Assert.True(maxSlot <= earlyMaxSlot, $"Bindless slots grew from {earlyMaxSlot} to {maxSlot}.");
                        Assert.Equal(positionBytes, runtime.Scene.MeshPool.PositionBuffer.Capacity);
                    }
                }
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void InterleavedPlaceMoveDeleteUndoRedo_KeepsEveryObjectOnItsOwnInstances()
    {
        if (!HasDisplay()) return;
        var root = Path.Combine(Path.GetTempPath(), "sundex-level-undo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = WriteLevel(root, "Undo", [new Rgba32(220, 60, 40, 255), new Rgba32(40, 60, 220, 255)], objects: false);
            var level = LevelFile.Load(dir);
            var meshes = level.FolderPath is { } folder
                ? SceneCooker.ReadManifest(Path.Combine(folder, LevelFile.AssetsDirName)).Select(m => "Assets/" + m.Mesh).ToArray()
                : [];

            WithRuntime(level, (runtime, render) =>
            {
                var undo = new UndoStack();
                var a = new LevelObject { Name = "A", Mesh = meshes[0], Position = new Vector3(0f, 0f, 0f) };
                var b = new LevelObject { Name = "B", Mesh = meshes[1], Position = new Vector3(5f, 0f, 0f) };
                var c = new LevelObject { Name = "C", Mesh = meshes[0], Position = new Vector3(10f, 0f, 0f) };
                foreach (var obj in new[] { a, b, c })
                {
                    runtime.AddObject(obj);
                    Push(undo, runtime, "Place", obj.Id, null, obj);
                }
                Move(undo, runtime, a, new Vector3(1f, 2f, 3f));
                var removed = runtime.RemoveObject(b.Id, out var bIndex)!;
                undo.Push(new ObjectsEditCommand(runtime, "Delete", [new ObjectChange(b.Id, removed, null, bIndex)]));
                Move(undo, runtime, c, new Vector3(-4f, 0f, 9f));
                AssertScene(runtime, ["A", "C"]);
                render(1);

                for (var i = 0; i < 3; i++) undo.Undo();
                AssertScene(runtime, ["A", "B", "C"]);
                Assert.Equal(new Vector3(0f, 0f, 0f), runtime.FindObject(a.Id)!.Data.Position);
                Assert.Equal(new Vector3(10f, 0f, 0f), runtime.FindObject(c.Id)!.Data.Position);
                render(1);

                for (var i = 0; i < 3; i++) undo.Redo();
                AssertScene(runtime, ["A", "C"]);
                Assert.Equal(new Vector3(-4f, 0f, 9f), runtime.FindObject(c.Id)!.Data.Position);

                while (undo.Undo()) { }
                AssertScene(runtime, []);
                Assert.Equal(0, runtime.Scene.OpaqueScene.InstanceCount);
                while (undo.Redo()) { }
                AssertScene(runtime, ["A", "C"]);
                Assert.Equal(new Vector3(1f, 2f, 3f), runtime.FindObject(a.Id)!.Data.Position);
                render(2);
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Push(UndoStack undo, LevelRuntime runtime, string what, Guid id, LevelObject? before, LevelObject? after) =>
        undo.Push(new ObjectsEditCommand(runtime, what, [new ObjectChange(id, before, after, runtime.IndexOf(id))]));

    private static void Move(UndoStack undo, LevelRuntime runtime, LevelObject obj, Vector3 to)
    {
        var before = runtime.FindObject(obj.Id)!.Data;
        var after = before with { Position = to };
        runtime.UpdateObject(after);
        Push(undo, runtime, "Move", obj.Id, before, after);
    }

    // The level, the runtime's objects and the scene's instances all agree: same objects in the same order, and every
    // instance an object owns holds that object's transform.
    private static void AssertScene(LevelRuntime runtime, string[] names)
    {
        Assert.Equal(names, runtime.Level.Objects.Select(o => o.Name));
        Assert.Equal(runtime.Level.Objects.Select(o => o.Id), runtime.Objects.Select(o => o.Id));
        var transforms = runtime.Scene.OpaqueScene.Transforms;
        var owned = new HashSet<int>();
        foreach (var live in runtime.Objects)
        {
            Assert.Equal(live.Data.BuildWorldMatrix(), live.WorldMatrix);
            Assert.NotEmpty(live.Handles);
            foreach (var (transparent, instance) in live.Handles)
            {
                Assert.False(transparent);
                Assert.True(owned.Add(instance), $"Instance {instance} is owned twice.");
                Assert.Equal(live.WorldMatrix, transforms[instance]);
            }
        }
        Assert.Equal(owned.Count, runtime.Scene.OpaqueScene.InstanceCount);
    }

    // A flat level folder whose Assets hold one cooked model per colour, with three objects using them when asked.
    private static string WriteLevel(string root, string name, Rgba32[] colors, bool objects = true)
    {
        var dir = Path.Combine(root, name);
        var assets = Path.Combine(dir, LevelFile.AssetsDirName);
        var level = new Level { Name = name, Generator = LevelGenerator.Flat };
        var meshes = new List<string>();
        for (var i = 0; i < colors.Length; i++)
        {
            var source = Path.Combine(root, "src", $"{name}{i}", "prop.glb");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            TestModels.WriteMinimalGlb(source, colors[i]);
            meshes.Add(Path.GetRelativePath(dir, SceneCooker.CookModel(source, assets)).Replace('\\', '/'));
        }
        if (objects)
            for (var i = 0; i < 3; i++)
                level.Objects.Add(new LevelObject { Name = $"Prop {i}", Mesh = meshes[i % meshes.Count], Position = new Vector3(i * 4f, 1f, -8f) });
        LevelFile.Save(level, dir);
        return dir;
    }

    private void WithRuntime(Level level, Action<LevelRuntime, Action<int>> body)
    {
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(320, 180), Title = "LevelRuntimeTest", StartVisible = false };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);
        var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly]);

        using var renderer = LandscapeRenderer.Create(device);
        renderer.Logger = logger;
        using (var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level))
        {
            var camera = new PerspectiveCamera(new Vector3(4f, 3f, 0f), new Vector2i(320, 180)) { Front = new Vector3(0f, -0.2f, -1f) };
            camera.UpdateMatrix();
            using var target = new GPUTexture
            {
                Width = 320, Height = 180, Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };

            body(runtime, frames =>
            {
                for (var f = 0; f < frames; f++)
                {
                    runtime.PrepareFrame(camera.Position);
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, runtime.Scene, camera, 320, 180, 0.016f, target);
                    device.EndFrame();
                }
            });
        }

        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning
                        || e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected warnings or Vulkan validation errors:\n" + string.Join('\n', problems));
    }
}
