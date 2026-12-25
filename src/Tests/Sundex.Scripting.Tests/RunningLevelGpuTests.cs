using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.ECS;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Physics;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting.Tests;

/// <summary>Graphs on a level that runs, with its physics. Nothing is drawn, but the level needs a graphics device.</summary>
public sealed class RunningLevelGpuTests
{
    private const float Step = 1f / 60f;
    private const string Door = "Graphs/door.snx.graph";
    private const string Lantern = "Graphs/lantern.snx.graph";

    private static readonly LevelComponentData Flame = new(ComponentLights.ComponentType,
        JsonDocument.Parse("""{ "type": "Point", "intensity": 40, "radius": 6, "nightOnly": true }""").RootElement);

    // A wall along x with an opening 1 m wide that a door closes. Its hinge is at the left of the opening, and it opens to -z.
    private static Level DoorLevel()
    {
        var level = new Level { Generator = LevelGenerator.Flat, Environment = new LevelEnvironment { Time = 12f, DayLengthMinutes = 0f } };
        LevelGraphs.AddBuiltIn(level, Door);
        LevelGraphs.AddBuiltIn(level, Lantern);
        level.Objects.Add(new LevelObject
        {
            Name = "Door", Position = new Vector3(-0.5f, 0f, -3f), Graphs = [new LevelGraphRef { Graph = Door }]
        });
        level.Objects.Add(new LevelObject
        {
            Name = "Panel", ParentId = level.Objects[0].Id, Mesh = "Assets/box.snx.mesh", Collider = ColliderMode.TriMesh,
            Position = new Vector3(0f, 1f, -3f), Scale = new Vector3(0.98f, 2f, 0.06f)
        });
        Wall(level, new Vector3(-2.5f, 1.25f, -3f), new Vector3(4f, 2.5f, 0.2f));
        Wall(level, new Vector3(2.5f, 1.25f, -3f), new Vector3(4f, 2.5f, 0.2f));
        return level;
    }

    private static void Wall(Level level, Vector3 center, Vector3 size) => level.Objects.Add(new LevelObject
    {
        Name = "Wall", Mesh = "Assets/box.snx.mesh", Collider = ColliderMode.Box, Position = center, Scale = size
    });

    private static void WithLevel(Level level, Action<LevelRuntime> body)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 },
            "No display server available for Vulkan GPU test.");
        var dir = Path.Combine(Path.GetTempPath(), "sundex-scripting-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Assets"));
        try
        {
            using (var file = File.Create(Path.Combine(dir, "Assets", "box.snx.mesh"))) ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f).Write(file);
            LevelFile.Save(level, dir);
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().CreateLogger();
            var settings = new NativeWindowSettings { ClientSize = new Vector2i(320, 180), StartVisible = false };
            backend.ConfigureWindow(settings);
            using var window = new NativeWindow(settings);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(LevelRuntime).Assembly, typeof(ReferenceRenderer3D).Assembly]);
            using var renderer = LandscapeRenderer.Create(device);
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, LevelFile.Load(dir), new LevelRuntimeOptions { EnablePhysics = true, EnableGrass = false });
            runtime.AppendLights = (lights, sun) => ComponentLights.Append(runtime, lights, sun);
            runtime.Update(0f);
            body(runtime);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class Player : IDisposable
    {
        private readonly LevelRuntime _runtime;
        private readonly ScriptHost _host;
        private readonly Vector3[] _around = new Vector3[1];
        public readonly KinematicCharacterController Body;

        public Player(LevelRuntime runtime, ScriptHost host, Vector3 feet)
        {
            (_runtime, _host, _around[0]) = (runtime, host, feet);
            runtime.Physics!.Update(0f, _around);
            Body = new KinematicCharacterController(runtime.Physics.Physics, (Vector3d)feet) { PushForce = 2500f };
            Body.EnableSensorVisitor();
            Body.EnableBody();
            runtime.Physics.Characters.Add(Body);
        }

        public Vector3 Feet => (Vector3)Body.Position;

        // The same order as Walk mode.
        public void Walk(Vector3 velocity, float seconds, Action? each = null)
        {
            for (var i = 0; i < seconds / Step; i++)
            {
                _runtime.Physics!.Update(Step, _around);
                Body.Move(velocity, Step);
                _host.Update(Step);
                _runtime.Update(Step);
                each?.Invoke();
            }
        }

        public void Dispose()
        {
            _runtime.Physics!.Characters.Remove(Body);
            Body.Dispose();
        }
    }

    // How far the capsule is from the panel, seen from above.
    private static float Gap(LevelRuntime runtime, LevelObjectRuntime panel, Vector3 feet)
    {
        var pose = runtime.PoseOf(panel.Id)!.Value;
        var local = Vector3.Transform(feet - pose.Position, Quaternion.Invert(pose.Rotation));
        var outside = new Vector2(MathF.Max(MathF.Abs(local.X) - 0.49f, 0f), MathF.Max(MathF.Abs(local.Z) - 0.03f, 0f));
        return outside.Length - 0.3f;
    }

    [Fact]
    public void Door_BlocksWhileClosed_LetsThePlayerThroughOnceOpen_AndIsBackAfterwards() => WithLevel(DoorLevel(), runtime =>
    {
        var saved = JsonSerializer.Serialize(runtime.Level.Objects.Select(o => (o.Position, o.Rotation).ToString()));
        var (door, panel) = (runtime.Objects[0], runtime.Objects[1]);
        var placed = panel.WorldMatrix;
        var host = new ScriptHost(runtime, new NodeRegistry());
        using (var player = new Player(runtime, host, new Vector3(0f, 0f, -1f)))
        {
            player.Walk(-Vector3.UnitZ * 3f, 1.5f);
            Assert.InRange(player.Feet.Z, -2.8f, -2.5f);

            Assert.True(host.FindInteractable(player.Feet + Vector3.UnitY * 1.6f, -Vector3.UnitZ, out var id, out var hint));
            Assert.Equal((door.Id, "Open"), (id, hint));
            host.Interact(id);
            player.Walk(Vector3.Zero, 0.4f);
            Assert.InRange(TurnOf(runtime, door), 20f, 80f);

            // E while it moves turns it back, and it takes less time for less of the way.
            host.Interact(id);
            player.Walk(Vector3.Zero, 0.6f);
            Assert.Equal(0f, TurnOf(runtime, door), 0.5f);

            host.Interact(id);
            player.Walk(Vector3.Zero, 1.1f);
            Assert.Equal(95f, TurnOf(runtime, door), 0.5f);
            Assert.NotEqual(placed, panel.WorldMatrix);
            player.Walk(-Vector3.UnitZ * 3f, 1.5f);
            Assert.True(player.Feet.Z < -4f, $"The player only got to {player.Feet.Z}.");
        }

        Assert.Empty(host.Errors);
        host.Dispose();
        Assert.Equal(placed, panel.WorldMatrix);
        Assert.Equal(saved, JsonSerializer.Serialize(runtime.Level.Objects.Select(o => (o.Position, o.Rotation).ToString())));
        // The closed door collides again as it did.
        using var after = new ScriptHost(runtime, new NodeRegistry());
        using var other = new Player(runtime, after, new Vector3(0f, 0f, -1f));
        other.Walk(-Vector3.UnitZ * 3f, 1.5f);
        Assert.InRange(other.Feet.Z, -2.8f, -2.5f);
    });

    [Fact]
    public void Door_PushesThePlayerAside_WithoutGoingThroughThem() => WithLevel(DoorLevel(), runtime =>
    {
        using var host = new ScriptHost(runtime, new NodeRegistry());
        using var player = new Player(runtime, host, new Vector3(0.1f, 0f, -3.5f));
        player.Walk(Vector3.Zero, 0.2f);
        host.Interact(runtime.Objects[0].Id);
        var least = 1f;
        player.Walk(Vector3.Zero, 2f, () => least = MathF.Min(least, Gap(runtime, runtime.Objects[1], player.Feet)));
        Assert.Equal(95f, TurnOf(runtime, runtime.Objects[0]), 0.5f);
        Assert.True(least > -0.03f, $"The door went {-least} m into the player.");
        Assert.InRange(player.Feet.Y, -0.05f, 0.3f);
    });

    [Fact]
    public void Door_WaitsForAPlayerWhoHasNoRoom()
    {
        var level = DoorLevel();
        // A box as tight as a cupboard behind the door, open to the opening.
        Wall(level, new Vector3(-0.75f, 1.25f, -3.8f), new Vector3(0.2f, 2.5f, 1.4f));
        Wall(level, new Vector3(0.75f, 1.25f, -3.8f), new Vector3(0.2f, 2.5f, 1.4f));
        Wall(level, new Vector3(0f, 1.25f, -3.95f), new Vector3(1.6f, 2.5f, 0.2f));
        WithLevel(level, runtime =>
        {
            using var host = new ScriptHost(runtime, new NodeRegistry());
            using var player = new Player(runtime, host, new Vector3(0f, 0f, -3.5f));
            player.Walk(Vector3.Zero, 0.2f);
            host.Interact(runtime.Objects[0].Id);
            var least = 1f;
            player.Walk(Vector3.Zero, 2f, () => least = MathF.Min(least, Gap(runtime, runtime.Objects[1], player.Feet)));
            Assert.InRange(TurnOf(runtime, runtime.Objects[0]), 1f, 90f);
            Assert.True(least > -0.03f, $"The door went {-least} m into the player.");
            Assert.InRange(player.Feet.X, -0.4f, 0.4f);
            Assert.InRange(player.Feet.Z, -3.7f, -3.2f);

            // E lets them out again.
            host.Interact(runtime.Objects[0].Id);
            player.Walk(Vector3.Zero, 1.2f);
            Assert.Equal(0f, TurnOf(runtime, runtime.Objects[0]), 0.5f);
        });
    }

    [Fact]
    public void Lantern_SwitchesItsLight_AndFollowsTheNightAgain()
    {
        var level = DoorLevel();
        level.Objects.Add(new LevelObject { Name = "Lantern", Position = new Vector3(3f, 2f, 0f), Mesh = "Assets/box.snx.mesh", Scale = new Vector3(0.3f), Graphs = [new LevelGraphRef { Graph = Lantern }] });
        level.Objects.Add(new LevelObject { Name = "Flame", ParentId = level.Objects[^1].Id, Position = new Vector3(3f, 2f, 0f), Components = [Flame] });
        WithLevel(level, runtime =>
        {
            var lantern = runtime.Objects[^2].Id;
            var materials = runtime.Scene.Materials.Count;
            using (var host = new ScriptHost(runtime, new NodeRegistry()))
            {
                int Lights()
                {
                    host.Update(Step);
                    runtime.Update(0f);
                    return runtime.Scene.Lights.Count;
                }

                Assert.Equal(0, Lights());
                Assert.True(host.FindInteractable(new Vector3(3f, 2f, 1.5f), -Vector3.UnitZ, out var seen, out _));
                Assert.Equal(lantern, seen);
                host.Interact(lantern);
                Assert.Equal(1, Lights());
                host.Interact(lantern);
                Assert.Equal(0, Lights());
                Assert.Equal(materials + 1, runtime.Scene.Materials.Count); // The lantern is dark, the walls stay as they are.
                runtime.DayNight.TimeOfDay = 23f;
                runtime.Update(0f);
                Assert.Equal(1, Lights());
                host.Interact(lantern);
                Assert.Equal(0, Lights());
                Assert.Empty(host.Errors);
            }
            runtime.Update(0f);
            Assert.Equal(1, runtime.Scene.Lights.Count);
        });
    }

    [Fact]
    public void EverythingAGraphChanges_IsTakenBackOnStop()
    {
        var level = DoorLevel();
        level.Graphs["Graphs/all.snx.graph"] = """
            { "nodes": [
              { "id": "start", "type": "event/onStart", "flows": { "out": { "node": "all", "socket": "in" } } },
              { "id": "all", "type": "flow/sequence", "config": { "outputs": 10 }, "flows": {
                "1": { "node": "time", "socket": "in" }, "2": { "node": "season", "socket": "in" }, "3": { "node": "weather", "socket": "in" }, "4": { "node": "spawn", "socket": "in" },
                "5": { "node": "move", "socket": "in" }, "6": { "node": "field", "socket": "in" }, "7": { "node": "glow", "socket": "in" }, "8": { "node": "color", "socket": "in" },
                "9": { "node": "wall", "socket": "in" }, "10": { "node": "fade", "socket": "in" } } },
              { "id": "time", "type": "environment/setTime", "inputs": { "hours": { "value": 23 } } },
              { "id": "season", "type": "environment/setSeason", "inputs": { "season": { "value": 3 } } },
              { "id": "weather", "type": "environment/setWeather", "inputs": { "weather": { "value": "HeavySnow" } } },
              { "id": "spawn", "type": "object/spawn", "inputs": { "asset": { "value": "Assets/box.snx.mesh" }, "position": { "value": [9, 1, 9] } } },
              { "id": "move", "type": "object/setPosition", "inputs": { "position": { "value": [5, 3, 5] } } },
              { "id": "field", "type": "component/set", "config": { "component": "sundex.light_emitter", "field": "radius" }, "inputs": { "value": { "value": 9 } } },
              { "id": "glow", "type": "material/setGlow" }, { "id": "color", "type": "light/setColor" },
              { "id": "found", "type": "object/findByName", "inputs": { "name": { "value": "Wall" } } },
              { "id": "wall", "type": "object/destroy", "inputs": { "object": { "link": { "node": "found", "socket": "object" } } } },
              { "id": "fade", "type": "light/fadeTo", "inputs": { "intensity": { "value": 10 }, "seconds": { "value": 0.1 } } }
            ] }
            """;
        level.Objects.Add(new LevelObject
        {
            Name = "Thing", Position = new Vector3(5f, 1f, 5f), Mesh = "Assets/box.snx.mesh", Collider = ColliderMode.Box, Components = [Flame],
            Graphs = [new LevelGraphRef { Graph = "Graphs/all.snx.graph" }]
        });
        WithLevel(level, runtime =>
        {
            var thing = runtime.Objects[^1];
            var physics = runtime.Physics!;
            (float, float, WeatherMode, Matrix4, int, int, int, uint) State() => (runtime.DayNight.TimeOfDay, runtime.World.Season, runtime.World.Weather, thing.WorldMatrix,
                physics.ObjectCount, runtime.Scene.OpaqueScene.InstanceCount, runtime.Scene.Lights.Count, runtime.Scene.OpaqueScene.MaterialIndices[thing.InstanceHandles[0].InstanceIndex]);
            var before = State();
            var data = runtime.Level.Objects.ToArray();
            for (var run = 0; run < 2; run++)
            {
                using (var host = new ScriptHost(runtime, new NodeRegistry()))
                {
                    for (var i = 0; i < 20; i++)
                    {
                        physics.Update(Step, []);
                        host.Update(Step);
                        runtime.Update(Step);
                    }
                    Assert.Empty(host.Errors);
                    Assert.Equal((23f, 3f, WeatherMode.HeavySnow), (runtime.DayNight.TimeOfDay, runtime.World.Season, runtime.World.Weather));
                    Assert.Equal(new Vector3(5f, 3f, 5f), thing.WorldMatrix.Row3.Xyz);
                    Assert.Single(runtime.Spawned);
                    Assert.Equal(1, runtime.Scene.Lights.Count);
                    Assert.Equal(10f, runtime.LightOverrideOf(thing.Id).Intensity);
                    Assert.Equal(9f, ComponentLights.Read(thing.Components[0]).Radius);
                    Assert.Single(runtime.Objects, o => o.Hidden);

                    // Nothing is left to do now, so a frame is free.
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < 100; i++) host.Update(Step);
                    Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocated);
                }
                runtime.Update(0f);
                Assert.Equal(before, State());
                Assert.Equal(data, runtime.Level.Objects);
                Assert.Empty(runtime.Spawned);
            }
        });
    }

    [Fact]
    public void Triggers_TellWhoCameIn()
    {
        var level = DoorLevel();
        level.Volumes.Add(new LevelVolume { Name = "Mat", Kind = LevelVolumeKind.Trigger, ParentId = level.Objects[0].Id, Position = new Vector3(0f, 1f, -1.5f), Extents = new Vector3(0.5f, 1f, 0.3f) });
        level.Graphs["Graphs/mat.snx.graph"] = """
            { "nodes": [
              { "id": "in", "type": "event/onTriggerEnter", "flows": { "out": { "node": "log", "socket": "in" } } },
              { "id": "out", "type": "event/onTriggerExit", "flows": { "out": { "node": "bye", "socket": "in" } } },
              { "id": "log", "type": "debug/log", "inputs": { "text": { "link": { "node": "in", "socket": "isPlayer" } } } }, { "id": "bye", "type": "debug/log", "inputs": { "text": { "value": "bye" } } }
            ] }
            """;
        level.Objects[0] = level.Objects[0] with { Graphs = [new LevelGraphRef { Graph = "Graphs/mat.snx.graph" }] };
        WithLevel(level, runtime =>
        {
            using var host = new ScriptHost(runtime, new NodeRegistry());
            var log = new List<string>();
            host.Logged += (_, text) => log.Add(text);
            using var player = new Player(runtime, host, new Vector3(0f, 0f, 0f));
            player.Walk(-Vector3.UnitZ * 3f, 0.6f);
            Assert.Equal(["true"], log);
            player.Walk(Vector3.UnitZ * 3f, 0.6f);
            Assert.Equal(["true", "bye"], log);
        });
    }

    private static float TurnOf(LevelRuntime runtime, LevelObjectRuntime live)
    {
        var turn = Quaternion.Invert(runtime.RestPoseOf(live.Id)!.Value.Rotation) * runtime.PoseOf(live.Id)!.Value.Rotation;
        return MathHelper.RadiansToDegrees(2f * MathF.Atan2(turn.Xyz.Length, MathF.Abs(turn.W)));
    }
}
