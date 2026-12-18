using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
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
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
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

    [Fact]
    public void HotReload_LevelWatcher_UpdatesTerrainAndObjectInPlace_Within500ms_ZeroValidationWarnings()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var root = Path.Combine(Path.GetTempPath(), "sundex-hotreload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();

        try
        {
            var levelDir = Path.Combine(root, "LiveLevel");
            var assetsDir = Path.Combine(levelDir, LevelFile.AssetsDirName);
            Directory.CreateDirectory(assetsDir);
            var glb = Path.Combine(root, "prop.glb");
            TestModels.WriteMinimalGlb(glb);
            var cookedFull = SceneCooker.CookModel(glb, assetsDir);
            var relMesh = Path.GetRelativePath(levelDir, cookedFull).Replace('\\', '/');

            var objId = Guid.NewGuid();
            var level = new Level
            {
                Name = "HotReloadMap",
                Generator = LevelGenerator.Flat
            };
            level.Objects.Add(new LevelObject
            {
                Id = objId,
                Name = "MovingProp",
                Mesh = relMesh,
                Position = new Vector3(0f, 0f, -6f),
                Collider = ColliderMode.Box
            });
            LevelFile.Save(level, levelDir);

            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "LevelHotReload", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;

            using var watchingRuntime = LevelRuntime.Open(device, assets.ShaderPool, renderer, levelDir,
                new LevelRuntimeOptions { EnableGrass = false, EnablePhysics = true, EnableHotReload = true });

            var cam = new PerspectiveCamera(new Vector3(0f, 5f, 4f), new Vector2i(128, 128))
            {
                Front = Vector3.Normalize(new Vector3(0f, -0.35f, -1f)),
                Up = Vector3.UnitY
            };
            cam.UpdateMatrix();

            // Render initial state.
            watchingRuntime.PrepareFrame(cam.Position);
            var cmd0 = device.BeginFrame();
            renderer.RenderFrame(cmd0, watchingRuntime.Scene, cam, 128, 128, 1f / 60f);
            device.EndFrame();

            Assert.Equal(0f, watchingRuntime.World.HeightAt(4f, -4f), 2);
            Assert.Equal(new Vector3(0f, 0f, -6f), watchingRuntime.FindObject(objId)!.Data.Position);

            // Simulate Sundex.Editor modifying terrain + moving the object + pressing Ctrl+S.
            var editorCopy = LevelFile.Load(levelDir);
            var h = new float[LevelChunk.SampleCount];
            Array.Fill(h, 3.5f);
            editorCopy.TrySetChunk(new Vector2i(0, -1), new LevelChunk(new Vector2i(0, -1), h, new uint[LevelChunk.SampleCount], 1));
            editorCopy.Objects[0] = editorCopy.Objects[0] with { Position = new Vector3(4f, 3.5f, -8f) };

            var sw = Stopwatch.StartNew();
            LevelFile.Save(editorCopy, levelDir);

            // Poll watchingRuntime.Update until hot reload completes (must be < 500 ms).
            while (watchingRuntime.HotReloadCount == 0 && sw.ElapsedMilliseconds < 500)
            {
                Thread.Sleep(15);
                watchingRuntime.Update(1f / 60f);
            }
            sw.Stop();
            output.WriteLine($"Hot-reload applied in {sw.ElapsedMilliseconds} ms (count={watchingRuntime.HotReloadCount})");

            Assert.True(watchingRuntime.HotReloadCount >= 1, $"Expected live hot-reload within 500 ms (elapsed {sw.ElapsedMilliseconds} ms).");
            Assert.True(sw.ElapsedMilliseconds < 500, $"Hot-reload took {sw.ElapsedMilliseconds} ms (>= 500 ms).");
            Assert.Equal(3.5f, watchingRuntime.World.HeightAt(4f, -4f), 2);
            Assert.Equal(new Vector3(4f, 3.5f, -8f), watchingRuntime.FindObject(objId)!.Data.Position);

            // Render 2 post-reload frames to verify GPU sync validation stays completely clean.
            for (var f = 0; f < 2; f++)
            {
                watchingRuntime.Update(1f / 60f);
                watchingRuntime.PrepareFrame(cam.Position);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, watchingRuntime.Scene, cam, 128, 128, 1f / 60f);
                device.EndFrame();
            }

            var validationErrors = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RenderMessage())
                .ToList();
            foreach (var err in validationErrors) output.WriteLine("VALIDATION: " + err);
            Assert.Empty(validationErrors);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PolishHooks_Lods_CastShadows_And_ChunkStreaming_SyncValidationClean()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var root = Path.Combine(Path.GetTempPath(), "sundex-polish-gpu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sink = new CaptureSink();
        try
        {
            var levelDir = Path.Combine(root, "StreamLevel");
            Directory.CreateDirectory(Path.Combine(levelDir, LevelFile.AssetsDirName));

            // 1. Build a multi-LOD cooked mesh (>120 triangles so MeshOptimizer generates LOD0..LOD3).
            var sphereMesh = BuildSubdividedGridMesh(12, 12);
            MeshOptimizer.Optimize(sphereMesh);
            MeshOptimizer.CookCollider(sphereMesh);
            Assert.True(sphereMesh.Lods.Length >= 2, $"Expected >=2 LODs, got {sphereMesh.Lods.Length}.");
            sphereMesh.Save(Path.Combine(levelDir, LevelFile.AssetsDirName, "rock_lod.snx.mesh"));

            // 2. Author a level with chunks spread across 5x5 grid + two objects (one CastShadows=true, one false).
            var level = new Level
            {
                Name = "PolishHooksLevel",
                Generator = LevelGenerator.Flat
            };
            for (var cz = -2; cz <= 2; cz++)
            for (var cx = -2; cx <= 2; cx++)
            {
                var h = new float[LevelChunk.SampleCount];
                Array.Fill(h, 4f + (cx + 2) + (cz + 2) * 0.5f);
                level.TrySetChunk(new Vector2i(cx, cz), new LevelChunk(new Vector2i(cx, cz), h, new uint[LevelChunk.SampleCount], 1));
            }

            var casterId = Guid.NewGuid();
            var noShadowId = Guid.NewGuid();
            level.Objects.Add(new LevelObject
            {
                Id = casterId,
                Name = "Caster",
                Mesh = "Assets/rock_lod.snx.mesh",
                Position = new Vector3(0f, 6f, -6f),
                CastShadows = true
            });
            level.Objects.Add(new LevelObject
            {
                Id = noShadowId,
                Name = "NoShadow",
                Mesh = "Assets/rock_lod.snx.mesh",
                Position = new Vector3(4f, 6f, -6f),
                CastShadows = false
            });
            LevelFile.Save(level, levelDir);

            // 3. Open with StreamChunksRadius enabled + Vulkan Sync Validation.
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "PolishHooksGpu", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;

            using var rt = LevelRuntime.Open(device, assets.ShaderPool, renderer, levelDir, new LevelRuntimeOptions
            {
                EnableGrass = false,
                StreamChunksRadius = 30f,
                StreamChunksUnloadRadius = 70f
            });

            // Before first PrepareFrame, manifest-only open has 0 loaded chunks, while StreamedChunkTotal sees all 25.
            Assert.Equal(0, rt.Level.ChunkCount);
            Assert.Equal(25, rt.StreamedChunkTotal);
            Assert.Null(rt.FindObject(casterId)!.LoadError);
            Assert.NotNull(rt.FindObject(casterId)!.Asset);

            // LOD chain must be registered into Scene.Lods!
            Assert.True(rt.Scene.Lods.Count >= sphereMesh.Lods.Length - 1,
                $"Expected LOD links in Scene.Lods, got {rt.Scene.Lods.Count}.");

            // Verify CastShadows flag bit in GpuScene.Flags for both objects, and toggling via UpdateObject.
            var casterInst = rt.FindObject(casterId)!.Handles[0].InstanceIndex;
            var noShadowInst = rt.FindObject(noShadowId)!.Handles[0].InstanceIndex;
            Assert.True(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[casterInst]));
            Assert.False(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[noShadowInst]));

            rt.UpdateObject(rt.FindObject(noShadowId)!.Data with { CastShadows = true });
            Assert.True(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[noShadowInst]));
            rt.UpdateObject(rt.FindObject(noShadowId)!.Data with { CastShadows = false });
            Assert.False(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[noShadowInst]));

            // Render near (LOD0) -> streams chunks around origin; then move far (LOD2/3) -> unloads origin chunks!
            var cam = new PerspectiveCamera(new Vector3(0f, 8f, 4f), new Vector2i(128, 128));
            cam.LookAt(new Vector3(2f, 6f, -6f));
            cam.UpdateMatrix();

            rt.Update(1f / 60f);
            rt.PrepareFrame(cam.Position);
            Assert.InRange(rt.Level.ChunkCount, 1, 9);
            Assert.NotNull(rt.Level.TryGetChunk(new Vector2i(0, 0)));
            Assert.Null(rt.Level.TryGetChunk(new Vector2i(2, 2)));

            var cmd0 = device.BeginFrame();
            renderer.RenderFrame(cmd0, rt.Scene, cam, 128, 128, 1f / 60f);
            device.EndFrame();

            // Move camera far away: exercises coarse LOD selection in cull.slang AND chunk unload/load streaming.
            cam.Position = new Vector3(400f, 60f, 400f);
            cam.LookAt(new Vector3(0f, 6f, -6f));
            cam.UpdateMatrix();
            rt.Update(1f / 60f);
            rt.PrepareFrame(cam.Position);
            Assert.Equal(0, rt.Level.ChunkCount);

            var cmd1 = device.BeginFrame();
            renderer.RenderFrame(cmd1, rt.Scene, cam, 128, 128, 1f / 60f);
            device.EndFrame();

            var validationErrors = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RenderMessage())
                .ToList();
            foreach (var err in validationErrors) output.WriteLine("VALIDATION: " + err);
            Assert.Empty(validationErrors);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static CookedMesh BuildSubdividedGridMesh(int segX, int segZ)
    {
        var vertsX = segX + 1;
        var vertsZ = segZ + 1;
        var positions = new Vector3[vertsX * vertsZ];
        var normals = new CookedOctahedral16x2[positions.Length];
        var tangents = new CookedOctahedral16x2[positions.Length];
        var tangentSigns = new sbyte[positions.Length];
        var uvs = new CookedHalf2[positions.Length];
        for (var z = 0; z < vertsZ; z++)
        for (var x = 0; x < vertsX; x++)
        {
            var i = z * vertsX + x;
            var fx = (x / (float)segX - 0.5f) * 2f;
            var fz = (z / (float)segZ - 0.5f) * 2f;
            var fy = MathF.Sqrt(MathF.Max(0f, 1f - 0.25f * (fx * fx + fz * fz)));
            positions[i] = new Vector3(fx, fy, fz);
            normals[i] = CookedMesh.EncodeOctahedral(Vector3.UnitY);
            tangents[i] = CookedMesh.EncodeOctahedral(Vector3.UnitX);
            tangentSigns[i] = 1;
            uvs[i] = new CookedHalf2 { U = (Half)(x / (float)segX), V = (Half)(z / (float)segZ) };
        }

        var indices = new uint[segX * segZ * 6];
        var k = 0;
        for (var z = 0; z < segZ; z++)
        for (var x = 0; x < segX; x++)
        {
            var v00 = (uint)(z * vertsX + x);
            var v10 = v00 + 1;
            var v01 = v00 + (uint)vertsX;
            var v11 = v01 + 1;
            indices[k++] = v00; indices[k++] = v01; indices[k++] = v10;
            indices[k++] = v10; indices[k++] = v01; indices[k++] = v11;
        }

        return new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = positions,
            Normals = normals,
            Tangents = tangents,
            TangentSigns = tangentSigns,
            UVs = uvs,
            Indices = indices,
            BoundsMin = new Vector3(-1f, 0f, -1f),
            BoundsMax = new Vector3(1f, 1f, 1f),
            BoundsCenter = new Vector3(0f, 0.5f, 0f),
            BoundsRadius = 1.5f,
            Materials = [new CookedMaterial { Name = "Rock", BaseColorFactor = new Vector4(0.6f, 0.55f, 0.5f, 1f), RoughnessFactor = 0.8f }],
            Submeshes =
            [
                new SubmeshDescriptor
                {
                    IndexOffset = 0,
                    IndexCount = (uint)indices.Length,
                    MaterialIndex = 0,
                    BoundsMin = new Vector3(-1f, 0f, -1f),
                    BoundsMax = new Vector3(1f, 1f, 1f)
                }
            ]
        };
    }

    private void WithRuntime(Level level, Action<LevelRuntime, Action<int>> body, LevelRuntimeOptions? options = null)
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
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
