using System.Text.Json;
using Arch.Core;
using Forest.Components;
using OpenTK.Mathematics;
using Sundex.ECS;
using Sundex.ECS.Components;
using Sundex.Engine.Renderer.Scene;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS.Tests;

public sealed class LevelEcsBridgeAndSystemsTests
{
    private struct Velocity(Vector3 value)
    {
        public Vector3 Value = value;
    }

    private struct RuntimeHealth(float hp)
    {
        public float Hp = hp;
    }

    [Fact]
    public void ThousandMovingEntities_SyncToGpuScene_ZeroManagedAllocationsInSteadyState()
    {
        const int entityCount = 1000;
        using var gpuScene = new GpuScene(entityCount);
        using var world = World.Create();

        var meshHandle = new MeshHandle(0, 0, 3, 0, 3, 0, 1, Vector3.Zero, 1f, default, Vector3.One, Vector3.Zero);
        var handleTable = new RenderMeshHandleTable();

        for (var i = 0; i < entityCount; i++)
        {
            var pos = new Vector3(i * 2f, 0f, 0f);
            var mat = Matrix4.CreateTranslation(pos);
            var instanceIdx = gpuScene.AddInstance(in mat, in meshHandle, materialIndex: 0);

            var entity = world.Create(
                new LocalTransform(pos, Quaternion.Identity, Vector3.One),
                new WorldTransform(mat),
                new Velocity(new Vector3(1f, 0.5f, -0.25f)),
                new TransformDirty());

            var rm = handleTable.RegisterSingle(entity, instanceIdx, transparent: false);
            world.Add(entity, in rm);
        }

        var moveQuery = new QueryDescription().WithAll<LocalTransform, Velocity, TransformDirty>();
        var hierarchy = new HierarchyTransformSystem();
        var renderSync = new EcsToRenderSystem(gpuScene, transparentScene: null, handleTable: handleTable, clearTransformDirty: false);

        void StepOnce(float dt)
        {
            var q = world.Query(in moveQuery);
            foreach (ref var chunk in q.GetChunkIterator())
            {
                var count = chunk.Count;
                var locals = chunk.GetUsedSpan<LocalTransform>();
                var vels = chunk.GetUsedSpan<Velocity>();
                for (var i = 0; i < count; i++)
                    locals[i].Position += vels[i].Value * dt;
            }
            hierarchy.Execute(world, dt);
            renderSync.Execute(world, dt);
        }

        // Warmup frames so JIT, Arch query caches, and scratch arrays are all allocated beforehand
        for (var f = 0; f < 5; f++)
            StepOnce(1f / 60f);

        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (var f = 0; f < 20; f++)
            StepOnce(1f / 60f);
        var afterBytes = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0L, afterBytes - beforeBytes);
        Assert.Equal(entityCount, renderSync.LastUpdatedInstances);

        // Verify entity 500 actually moved in GpuScene.Transforms (25 total steps * 1/60s * (1, 0.5, -0.25))
        var expectedDt = 25f / 60f;
        var expectedPos = new Vector3(500 * 2f + 1f * expectedDt, 0.5f * expectedDt, -0.25f * expectedDt);
        var gpuMat = gpuScene.Transforms[500];
        Assert.Equal(expectedPos.X, gpuMat.M41, 3);
        Assert.Equal(expectedPos.Y, gpuMat.M42, 3);
        Assert.Equal(expectedPos.Z, gpuMat.M43, 3);
    }

    [Fact]
    public void HierarchyTransformSystem_PropagatesMultiLevelParentChildTransforms()
    {
        using var world = World.Create();
        var root = world.Create(
            new LocalTransform(new Vector3(10, 0, 0), Quaternion.Identity, Vector3.One),
            WorldTransform.Identity,
            new TransformDirty());

        var child = world.Create(
            new LocalTransform(new Vector3(0, 5, 0), Quaternion.Identity, Vector3.One),
            WorldTransform.Identity,
            new ParentEntity(root));

        var grandChild = world.Create(
            new LocalTransform(new Vector3(0, 0, 3), Quaternion.Identity, Vector3.One),
            WorldTransform.Identity,
            new ParentEntity(child));

        var hierarchy = new HierarchyTransformSystem();
        hierarchy.Execute(world, 1f / 60f);

        var grandWorld = world.Get<WorldTransform>(grandChild).Value;
        Assert.Equal(10f, grandWorld.M41, 3);
        Assert.Equal(5f, grandWorld.M42, 3);
        Assert.Equal(3f, grandWorld.M43, 3);
        Assert.True(world.Has<TransformDirty>(grandChild));
    }

    [Fact]
    public void LevelChildren_StayWherePlaced_FollowTheirParent_AndOutliveIt()
    {
        var registry = new ComponentRegistry();
        registry.RegisterBuiltIns();
        using var gpuScene = new GpuScene(16);
        using var world = World.Create();
        using var bridge = new LevelEcsBridge(world, registry, gpuScene);

        var truck = new LevelObject { Name = "Truck", Position = new Vector3(10, 0, 5), Rotation = new Vector3(0, 90, 0), Scale = new Vector3(2f) };
        var mount = new LevelObject { Name = "Mount", ParentId = truck.Id, Position = new Vector3(10, 2, 5), Scale = new Vector3(-1, 1, 3) };
        var lamp = new LevelObject
        {
            Name = "Lamp",
            ParentId = mount.Id,
            Position = new Vector3(10, 3, 8),
            Rotation = new Vector3(0, 90, 0),
            Components = [new LevelComponentData("sundex.light_emitter", registry.CreateDefaultJson("sundex.light_emitter"))]
        };
        var level = new Level { Name = "Hierarchy" };
        level.Objects.AddRange([lamp, mount, truck]); // Children can come before their parents.
        bridge.SyncFromLevel(level);
        bridge.Update(1f / 60f);

        foreach (var obj in level.Objects)
            AssertMatrix(obj.BuildWorldMatrix(), WorldOf(obj.Id));
        Assert.True(bridge.TryGetEntity(lamp.Id, out var lampEntity));
        Assert.True(world.Has<LightEmitter>(lampEntity));

        // The truck drives off and turns: everything on it keeps its place against it.
        Assert.True(bridge.TryGetEntity(truck.Id, out var truckEntity));
        var moved = truck with { Position = new Vector3(-40, 1, 20), Rotation = new Vector3(0, 200, 0) };
        world.Set(truckEntity, LocalTransform.FromLevelObject(moved));
        bridge.MarkTransformDirty(truckEntity);
        bridge.Update(1f / 60f);
        var motion = truck.BuildWorldMatrix().Inverted() * moved.BuildWorldMatrix();
        AssertMatrix(mount.BuildWorldMatrix() * motion, WorldOf(mount.Id));
        AssertMatrix(lamp.BuildWorldMatrix() * motion, WorldOf(lamp.Id));

        // Without the truck, the rest stays where it was.
        Assert.True(bridge.DestroyObject(truck.Id));
        Assert.True(bridge.TryGetEntity(mount.Id, out var mountEntity));
        Assert.False(world.Has<ParentEntity>(mountEntity));
        bridge.MarkTransformDirty(mountEntity);
        bridge.Update(1f / 60f);
        AssertMatrix(mount.BuildWorldMatrix() * motion, WorldOf(mount.Id));
        AssertMatrix(lamp.BuildWorldMatrix() * motion, WorldOf(lamp.Id));

        Matrix4 WorldOf(Guid id)
        {
            Assert.True(bridge.TryGetEntity(id, out var entity));
            return world.Get<WorldTransform>(entity).Value;
        }

        static void AssertMatrix(Matrix4 expected, Matrix4 actual)
        {
            for (var row = 0; row < 4; row++)
                for (var column = 0; column < 4; column++)
                    Assert.Equal(expected[row, column], actual[row, column], 1e-3f);
        }
    }

    [Fact]
    public void SwapRemove_UpdatesHandleTableSoRemainingEntitiesWriteCorrectGpuSlots()
    {
        using var gpuScene = new GpuScene(16);
        using var world = World.Create();
        var meshHandle = new MeshHandle(0, 0, 3, 0, 3, 0, 1, Vector3.Zero, 1f, default, Vector3.One, Vector3.Zero);
        var table = new RenderMeshHandleTable();

        var entities = new Entity[3];
        for (var i = 0; i < 3; i++)
        {
            var pos = new Vector3(i * 10f, 0, 0);
            var mat = Matrix4.CreateTranslation(pos);
            var slot = gpuScene.AddInstance(in mat, in meshHandle, 0);
            entities[i] = world.Create(
                new LocalTransform(pos, Quaternion.Identity, Vector3.One),
                new WorldTransform(mat));
            var rm = table.RegisterSingle(entities[i], slot, transparent: false);
            world.Add(entities[i], in rm);
        }

        // Remove entity 0 -> GpuScene swap-removes slot 2 into slot 0!
        var rm0 = world.Get<RenderMesh>(entities[0]);
        table.RemoveHandles(in rm0, gpuScene);
        world.Destroy(entities[0]);

        Assert.Equal(2, gpuScene.InstanceCount);

        // Move entity 2 to X = 999 and sync -> must update slot 0 (where entity 2 was moved), not crash on stale slot 2!
        world.Get<LocalTransform>(entities[2]).Position = new Vector3(999f, 2f, 3f);
        world.Add<TransformDirty>(entities[2]);

        var hierarchy = new HierarchyTransformSystem();
        var renderSync = new EcsToRenderSystem(gpuScene, null, table);
        hierarchy.Execute(world, 1f / 60f);
        renderSync.Execute(world, 1f / 60f);

        Assert.Equal(999f, gpuScene.Transforms[0].M41, 3);
        Assert.Equal(10f, gpuScene.Transforms[1].M41, 3);
    }

    [Fact]
    public void PhysicsToEcs_And_EcsToPhysics_SyncDynamicAndKinematicBodies()
    {
        using var physics = new PhysicsWorld(new Vector3(0, -9.81f, 0));
        using var world = World.Create();

        var dynBody = physics.CreateBody(BodyType.Dynamic, new Vector3d(0, 10, 0));
        physics.AddBox(dynBody, new Vector3(0.5f), Vector3.Zero, new ShapeOptions());

        var kinBody = physics.CreateBody(BodyType.Kinematic, new Vector3d(5, 0, 0));
        physics.AddBox(kinBody, new Vector3(0.5f), Vector3.Zero, new ShapeOptions());

        var dynEntity = world.Create(
            new LocalTransform(new Vector3(0, 10, 0), Quaternion.Identity, Vector3.One),
            WorldTransform.Identity,
            new PhysicsBody(dynBody, ColliderMode.Box, syncFromPhysics: true));

        var kinEntity = world.Create(
            new LocalTransform(new Vector3(12, 3, -4), Quaternion.Identity, Vector3.One),
            WorldTransform.Identity,
            new PhysicsBody(kinBody, ColliderMode.Box, syncFromPhysics: false),
            new TransformDirty());

        var physToEcs = new PhysicsToEcsSystem(physics);
        var hierarchy = new HierarchyTransformSystem();
        var ecsToPhys = new EcsToPhysicsSystem(physics);

        for (var i = 0; i < 10; i++)
            physics.Step(1f / 60f);

        physToEcs.Execute(world, 1f / 60f);
        hierarchy.Execute(world, 1f / 60f);
        ecsToPhys.Execute(world, 1f / 60f);

        // Dynamic entity fell under gravity and was marked dirty
        Assert.True(world.Get<LocalTransform>(dynEntity).Position.Y < 9.9f);
        Assert.True(world.Has<TransformDirty>(dynEntity));

        // Kinematic body in PhysicsWorld received ECS position
        var kinPos = physics.GetPosition(kinBody);
        Assert.Equal(12.0, kinPos.X, 2);
        Assert.Equal(3.0, kinPos.Y, 2);
        Assert.Equal(-4.0, kinPos.Z, 2);
    }

    [Fact]
    public void ObjectProperties_ReachEntityMeta_AndFollowEdits()
    {
        var registry = new ComponentRegistry();
        registry.RegisterBuiltIns();
        using var gpuScene = new GpuScene(16);
        using var world = World.Create();
        using var bridge = new LevelEcsBridge(world, registry, gpuScene);

        var id = Guid.NewGuid();
        var level = new Level { Name = "Properties" };
        level.Objects.Add(new LevelObject
        {
            Id = id,
            Name = "Door",
            Properties = new Dictionary<string, JsonElement> { ["locked"] = JsonSerializer.SerializeToElement(true) }
        });
        bridge.SyncFromLevel(level);
        Assert.True(bridge.TryGetEntity(id, out var entity));
        Assert.True(world.Get<EntityMeta>(entity).Properties["locked"].GetBoolean());

        var edited = new Level { Name = "Properties" };
        edited.Objects.Add(level.Objects[0] with
        {
            Properties = new Dictionary<string, JsonElement> { ["locked"] = JsonSerializer.SerializeToElement(false) }
        });
        bridge.SyncFromLevel(edited);
        Assert.False(world.Get<EntityMeta>(entity).Properties["locked"].GetBoolean());
    }

    [Fact]
    public void HotReload_UpdatesAuthoredComponentsWhilePreservingRuntimeOnlyComponents()
    {
        var registry = new ComponentRegistry();
        registry.RegisterBuiltIns();
        registry.RegisterAssembly(typeof(Campfire).Assembly);

        using var gpuScene = new GpuScene(64);
        using var world = World.Create();
        using var bridge = new LevelEcsBridge(world, registry, gpuScene);

        var idStay = Guid.NewGuid();
        var idRemoved = Guid.NewGuid();
        var idAdded = Guid.NewGuid();

        using var fireV1 = JsonDocument.Parse("""{"fuelSeconds": 500, "warmthRadius": 5.0, "isLit": true}""");
        using var unknownDoc = JsonDocument.Parse("""{"custom": 99}""");

        var level = new Level { Name = "HotReloadTest" };
        level.Objects.Add(new LevelObject
        {
            Id = idStay,
            Name = "Campfire",
            Position = new Vector3(1, 2, 3),
            Components =
            [
                new LevelComponentData("forest.campfire", fireV1.RootElement.Clone()),
                new LevelComponentData("unregistered.mod", unknownDoc.RootElement.Clone())
            ]
        });
        level.Objects.Add(new LevelObject { Id = idRemoved, Name = "OldProp", Position = new Vector3(5, 0, 0) });

        bridge.SyncFromLevel(level);
        Assert.Equal(2, bridge.EntityCount);
        Assert.True(bridge.TryGetEntity(idStay, out var stayEntity));
        Assert.Equal(500f, world.Get<Campfire>(stayEntity).FuelSeconds);

        // Attach a runtime-only gameplay component (e.g., live HP / simulation state) that is NOT in level.snx.json
        world.Add(stayEntity, new RuntimeHealth(73.5f));

        // Simulate hot-reload: move Campfire, update fuelSeconds to 1200, remove OldProp, add NewProp
        using var fireV2 = JsonDocument.Parse("""{"fuelSeconds": 1200, "warmthRadius": 8.0, "isLit": false}""");
        var reloaded = new Level { Name = "HotReloadTest" };
        reloaded.Objects.Add(new LevelObject
        {
            Id = idStay,
            Name = "Campfire",
            Position = new Vector3(10, 20, 30),
            Components =
            [
                new LevelComponentData("forest.campfire", fireV2.RootElement.Clone()),
                new LevelComponentData("unregistered.mod", unknownDoc.RootElement.Clone())
            ]
        });
        reloaded.Objects.Add(new LevelObject { Id = idAdded, Name = "NewProp", Position = new Vector3(9, 9, 9) });

        bridge.SyncFromLevel(reloaded);

        Assert.Equal(2, bridge.EntityCount);
        Assert.False(bridge.TryGetEntity(idRemoved, out _));
        Assert.True(bridge.TryGetEntity(idAdded, out _));
        Assert.True(bridge.TryGetEntity(idStay, out var stayAfter));
        Assert.Equal(stayEntity, stayAfter);

        // Authored fields & transform updated in-place
        Assert.Equal(new Vector3(10, 20, 30), world.Get<LocalTransform>(stayAfter).Position);
        Assert.Equal(1200f, world.Get<Campfire>(stayAfter).FuelSeconds);
        Assert.False(world.Get<Campfire>(stayAfter).IsLit);

        // Runtime-only component survived hot-reload intact!
        Assert.True(world.Has<RuntimeHealth>(stayAfter));
        Assert.Equal(73.5f, world.Get<RuntimeHealth>(stayAfter).Hp);

        // Unknown component survived export intact!
        var exported = bridge.ExportComponents(stayAfter);
        Assert.Contains(exported, c => c.Type == "unregistered.mod" && c.Data.GetProperty("custom").GetInt32() == 99);
    }

    [Fact]
    public void SystemScheduler_ExecutesPhasesInOrderWithFixedTimestep()
    {
        using var world = World.Create();
        var log = new List<string>();
        var scheduler = new SystemScheduler { FixedDeltaTime = 1f / 60f };

        scheduler.Add(EcsPhase.SyncToRender, (_, _) => log.Add("SyncToRender"));
        scheduler.Add(EcsPhase.Update, (_, _) => log.Add("Update"));
        scheduler.Add(EcsPhase.FixedUpdate, (_, _) => log.Add("FixedUpdate"));
        scheduler.Add(EcsPhase.LateUpdate, (_, _) => log.Add("LateUpdate"));

        // 2/60s should run FixedUpdate twice, then Update, LateUpdate, SyncToRender once
        scheduler.Step(world, 2f / 60f + 0.0001f);

        Assert.Equal(["FixedUpdate", "FixedUpdate", "Update", "LateUpdate", "SyncToRender"], log);
    }
}
