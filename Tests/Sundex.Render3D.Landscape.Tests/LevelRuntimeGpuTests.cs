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
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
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
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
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

    [Fact]
    public void ChunkProxies_StopBakingOnceTheCameraIsStill()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        WithRuntime(LevelRuntime.CreateProceduralLevel(1337, "Forest spawn"), (runtime, render) =>
        {
            var proxies = runtime.World.ChunkProxies;
            Assert.SkipWhen(proxies is null, "Chunk proxies need mesh shaders.");

            var deadline = DateTime.UtcNow.AddSeconds(30);
            do
            {
                render(1);
                Thread.Sleep(10);
            } while (proxies!.LastStats.PendingJobs > 0 && DateTime.UtcNow < deadline);

            var settled = proxies.LastStats;
            output.WriteLine($"Settled: {settled}");
            Assert.Equal(0, settled.PendingJobs);
            Assert.True(settled.TotalBaked > 0, "No chunk proxies were baked.");

            render(30);
            Assert.Equal(settled.TotalBaked, proxies.LastStats.TotalBaked);
        });
    }

    /// <summary>Moving objects are drawn where they fall, the level keeps where they were placed, and they go back there.</summary>
    [Fact]
    public void MoveObjects_DrawsWhereTheyFall_AndPutsThemBack()
    {
        var dir = Directory.CreateTempSubdirectory("sundex-move-objects-").FullName;
        try
        {
            var glb = Path.Combine(dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Flat };
            LevelObject Box(float x, bool isStatic, ColliderMode collider) => new()
            {
                Mesh = mesh, Position = new Vector3(x, 5f, -8f), Rotation = new Vector3(20f, 30f, 0f),
                Scale = new Vector3(1f, 1.5f, 1f), Static = isStatic, Collider = collider
            };
            WithRuntime(level, (runtime, render) =>
            {
                runtime.StagingFolder = dir;
                var moving = runtime.AddObject(Box(0f, false, ColliderMode.Convex));
                var still = runtime.AddObject(Box(4f, true, ColliderMode.Convex));
                var ghost = runtime.AddObject(Box(8f, false, ColliderMode.None));
                var placed = new[] { moving.WorldMatrix, still.WorldMatrix, ghost.WorldMatrix };

                runtime.MoveObjects = true;
                for (var i = 0; i < 180; i++) runtime.Physics!.Update(LevelPhysics.TimeStep, [Vector3.Zero]);
                render(2);
                Assert.True(moving.WorldMatrix.M42 < 2f, $"Still at {moving.WorldMatrix.M42} m.");
                Assert.Equal(moving.WorldMatrix, runtime.Scene.OpaqueScene.Transforms[moving.InstanceHandles[0].InstanceIndex]);
                Assert.Equal(placed[1], still.WorldMatrix);
                Assert.Equal(placed[2], ghost.WorldMatrix);
                Assert.Equal(5f, level.Objects[0].Position.Y);

                runtime.MoveObjects = false;
                render(2);
                Assert.Equal(placed[0], moving.WorldMatrix);
                Assert.Equal(placed[0], runtime.Scene.OpaqueScene.Transforms[moving.InstanceHandles[0].InstanceIndex]);
                Assert.Empty(runtime.Physics!.Moving);
                Assert.Equal(5.0, runtime.Physics.Physics.GetPosition(runtime.Physics.GetObjectBody(moving.Id)).Y, 0.001);
            }, new LevelRuntimeOptions { EnablePhysics = true });
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>The objects under a moving one are drawn and collide as part of it, however it lands, and go back with it.</summary>
    [Fact]
    public void MoveObjects_TakesChildrenAlong_ExceptThoseThatMoveByThemselves()
    {
        var dir = Directory.CreateTempSubdirectory("sundex-move-children-").FullName;
        try
        {
            var glb = Path.Combine(dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            LevelObject Box(string name, Vector3 position, Vector3 scale, Guid? parent, bool isStatic = true,
                ColliderMode collider = ColliderMode.Convex) => new()
            {
                Name = name, Mesh = mesh, Position = position, Rotation = new Vector3(0f, 35f, 0f), Scale = scale,
                ParentId = parent, Static = isStatic, Collider = collider
            };
            var level = new Level { Generator = LevelGenerator.Flat };
            WithRuntime(level, (runtime, render) =>
            {
                runtime.StagingFolder = dir;
                void Fall()
                {
                    for (var i = 0; i < 240; i++) runtime.Physics!.Update(LevelPhysics.TimeStep, [Vector3.Zero]);
                    render(1);
                }

                // Tilted, so it tumbles. The group between it and the post has no mesh.
                var crate = runtime.AddObject(Box("crate", new Vector3(0f, 6f, -8f), new Vector3(2f), null, false)
                    with { Rotation = new Vector3(25f, 10f, 30f) });
                var group = runtime.AddObject(new LevelObject { Name = "group", Position = new Vector3(0f, 8f, -8f), ParentId = crate.Id });
                var post = runtime.AddObject(Box("post", new Vector3(0.4f, 8.4f, -8.3f), new Vector3(0.5f, 3f, 0.7f), group.Id));
                var boxed = runtime.AddObject(Box("boxed", new Vector3(1.6f, 7f, -8f), new Vector3(1f), crate.Id, true, ColliderMode.Box));
                var paint = runtime.AddObject(Box("paint", new Vector3(-1.6f, 7f, -8f), new Vector3(0.3f), crate.Id, true, ColliderMode.None));
                var loose = runtime.AddObject(Box("loose", new Vector3(12f, 4f, -8f), new Vector3(1f), crate.Id, false));
                LevelObjectRuntime[] followers = [group, post, boxed, paint];
                Matrix4 Against(LevelObjectRuntime live) =>
                    live.WorldMatrix * (Matrix4.CreateScale(crate.Data.Scale).Inverted() * crate.WorldMatrix).Inverted();
                var held = followers.Select(Against).ToArray();
                var placed = runtime.Objects.Select(o => o.WorldMatrix).ToArray();

                static Vector4 Row(Matrix4 m, int r) => r switch { 0 => m.Row0, 1 => m.Row1, 2 => m.Row2, _ => m.Row3 };

                void AssertFollowing()
                {
                    Assert.True(crate.WorldMatrix.M42 < 5f, $"The crate is still at {crate.WorldMatrix.M42} m.");
                    for (var i = 0; i < followers.Length; i++)
                    {
                        var now = Against(followers[i]);
                        for (var r = 0; r < 4; r++) Assert.True((Row(now, r) - Row(held[i], r)).Length < 0.01f, $"{followers[i].Data.Name} slipped.");
                    }
                    // What physics has is where it's drawn: a ray down at each one's middle hits the crate's body there.
                    foreach (var live in new[] { post, boxed })
                    {
                        var middle = Vector3.TransformPosition(new Vector3(0f, 0.5f, 0f), live.WorldMatrix);
                        foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
                        {
                            var along = Vector3.TransformVector(axis, live.WorldMatrix);
                            var surface = middle + along * 0.5f;
                            var outward = along.Normalized();
                            if (!runtime.Physics!.Physics.CastRay((Vector3d)(surface + outward * 0.2f), -outward * 0.4f, out var hit)) continue;
                            Assert.Equal(crate.Id, runtime.Physics.FindObject(hit.Shape));
                        }
                        Assert.Contains(new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ }, axis =>
                        {
                            var along = Vector3.TransformVector(axis, live.WorldMatrix);
                            var surface = middle + along * 0.5f;
                            return runtime.Physics!.Physics.CastRay((Vector3d)(surface + along.Normalized() * 0.2f), -along.Normalized() * 0.4f, out var hit)
                                   && (hit.Point - (Vector3d)surface).Length < 0.02;
                        });
                    }
                    Assert.Equal(200f, runtime.Physics!.Physics.GetMass(runtime.Physics.GetObjectBody(crate.Id)), 0.1f);
                }

                runtime.MoveObjects = true;
                Assert.Equal(2, runtime.Physics!.Moving.Count);
                Fall();
                AssertFollowing();
                Assert.True(loose.WorldMatrix.M42 < 0.2f && MathF.Abs(loose.WorldMatrix.M41 - 12f) < 0.5f, "The loose box didn't fall by itself.");

                // One that appears while things move joins in, and one whose parent goes away goes back.
                var late = runtime.AddObject(Box("late", new Vector3(0f, 6.5f, -9.5f), new Vector3(0.4f), crate.Id));
                render(1);
                Assert.True(late.WorldMatrix.M42 < 5f, $"The late box stayed at {late.WorldMatrix.M42} m.");
                runtime.RemoveObject(late.Id, out _);
                render(1);
                AssertFollowing();

                runtime.MoveObjects = false;
                render(1);
                Assert.Equal(placed, runtime.Objects.Select(o => o.WorldMatrix));
                foreach (var live in new[] { crate, post, boxed, loose })
                    Assert.Equal(live.Data.Position.Y, runtime.Physics.Physics.GetPosition(runtime.Physics.GetObjectBody(live.Id)).Y, 0.001);

                runtime.MoveObjects = true;
                Fall();
                runtime.RemoveObject(crate.Id, out _);
                render(1);
                Assert.Equal(placed[2], post.WorldMatrix);
                Assert.False(runtime.Physics.GetObjectBody(post.Id).IsNull);
            }, new LevelRuntimeOptions { EnablePhysics = true });
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private void WithRuntime(Level level, Action<LevelRuntime, Action<int>> body, LevelRuntimeOptions? options = null)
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
        using (var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level, options))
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
