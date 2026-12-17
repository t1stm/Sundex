using System.Diagnostics;
using OpenTK.Mathematics;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine.Renderer.Assets;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Collision of Forest's seed-1337 spawn: no GPU needed.</summary>
public sealed class LevelPhysicsTests(ITestOutputHelper output)
{
    private const float Dt = LevelPhysics.TimeStep;
    private static readonly Vector2 Spawn = new(-1104f, 996f);

    [Fact]
    public void HeightField_MatchesHeightAt()
    {
        var world = new World(1337, VistaFeatures.All);
        using var physics = new PhysicsWorld();
        using var colliders = new LandscapeColliders(physics, world) { Margin = 40f };
        var at = new Vector3(Spawn.X, 0f, Spawn.Y);
        var clock = Stopwatch.StartNew();
        colliders.Update([at]);
        output.WriteLine($"{colliders.ChunkCount} chunks in {clock.Elapsed.TotalMilliseconds:F1} ms");

        var random = new Random(7);
        var worst = 0.0;
        for (var i = 0; i < 400; i++)
        {
            var x = Spawn.X + (random.NextSingle() * 2f - 1f) * 39f;
            var z = Spawn.Y + (random.NextSingle() * 2f - 1f) * 39f;
            Assert.True(physics.CastRay(new Vector3d(x, 500, z), new Vector3(0, -1000, 0), out var hit,
                CollisionLayers.Terrain), $"No ground at ({x}, {z}).");
            worst = Math.Max(worst, Math.Abs(hit.Point.Y - world.HeightAt(x, z)));
        }
        output.WriteLine($"Worst height error {worst * 1000:F2} mm");
        Assert.True(worst < 0.01, $"The height field strays {worst} m from HeightAt.");

        // Moving away drops the old chunks.
        colliders.Update([at + new Vector3(1000f, 0f, 0f)]);
        Assert.False(physics.CastRay(new Vector3d(Spawn.X, 500, Spawn.Y), new Vector3(0, -1000, 0), out _));
    }

    [Fact]
    public void Character_WalkingOverTerrain_KeepsItsFeetOnTheGround()
    {
        var world = new World(1337, VistaFeatures.All);
        using var physics = new LevelPhysics(world, path => path);
        physics.Landscape.Trees = false;
        var feet = new Vector3(Spawn.X, world.HeightAt(Spawn.X, Spawn.Y), Spawn.Y);
        var player = new KinematicCharacterController(physics.Physics, (Vector3d)feet);

        var worst = 0f;
        var grounded = 0;
        const int frames = 600;
        for (var i = 0; i < frames; i++)
        {
            var p = (Vector3)player.Position;
            physics.Update(Dt, [p]);
            // Walk a wide circle at running speed.
            var heading = i * 0.006f;
            player.Move(new Vector3(MathF.Cos(heading), 0f, MathF.Sin(heading)) * 8.5f, Dt);
            if (!player.Grounded) continue;
            grounded++;
            p = (Vector3)player.Position;
            worst = MathF.Max(worst, MathF.Abs(p.Y - world.HeightAt(p.X, p.Z)));
        }

        // Standing still streams nothing new, so a frame allocates nothing.
        for (var i = 0; i < 60; i++)
        {
            physics.Update(Dt, [(Vector3)player.Position]);
            player.Move(Vector3.Zero, Dt);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 300; i++)
        {
            physics.Update(Dt, [(Vector3)player.Position]);
            player.Move(Vector3.Zero, Dt);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        var travelled = ((Vector3)player.Position).Xz - Spawn;
        output.WriteLine($"Grounded {grounded}/{frames} frames, worst gap {worst * 1000:F1} mm, ended {travelled.Length:F1} m away");
        Assert.True(grounded > frames * 0.95, $"Grounded only {grounded} of {frames} frames.");
        Assert.True(worst < 0.02f, $"Feet strayed {worst} m from the ground.");
        Assert.True(travelled.Length > 20f, "The player barely moved.");
    }

    [Fact]
    public void Trees_StopTheCharacter()
    {
        var world = new World(1337, VistaFeatures.All);
        var trunks = new List<TreeTrunkInfo>();
        world.QueryTreeTrunks(Spawn - new Vector2(96f), Spawn + new Vector2(96f), trunks);
        // A grown tree with open ground 4 m to its west.
        var tree = trunks.First(t => t.Radius > 0.15f && trunks.All(o =>
            o.Equals(t) || (o.Position.Xz - (t.Position.Xz - new Vector2(2f, 0f))).Length > 3f));

        using var physics = new LevelPhysics(world, path => path);
        var start = tree.Position.Xz - new Vector2(4f, 0f);
        var player = new KinematicCharacterController(physics.Physics,
            new Vector3d(start.X, world.HeightAt(start.X, start.Y), start.Y));
        for (var i = 0; i < 180; i++)
        {
            physics.Update(Dt, [(Vector3)player.Position]);
            player.Move(new Vector3(3f, 0f, 0f), Dt);
        }

        var gap = (((Vector3)player.Position).Xz - tree.Position.Xz).Length;
        output.WriteLine($"Trunk radius {tree.Radius:F2} m; stopped {gap:F2} m from its centre");
        Assert.InRange(gap, tree.Radius + player.Radius - 0.05f, tree.Radius + player.Radius + 0.3f);
    }

    [Fact]
    public void House_BlocksTheCharacter_AndHoldsItUpOnItsRoof()
    {
        var gltf = Path.Combine(RepoRoot(), "Assets3D", "raw", "KayKit", "building_home_B_red.gltf");
        Assert.SkipUnless(File.Exists(gltf), "KayKit house missing; run scripts/download-3d-scenes.sh.");
        var dir = Directory.CreateTempSubdirectory("sundex-house-physics-").FullName;
        try
        {
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(gltf, Path.Combine(dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
            var world = new World(level, VistaFeatures.All);
            var pad = new Vector2(-1108f, 978f);
            TerrainBrush.FlattenAndPaintCircle(world, level, pad, 14f, 20.9f, SurfaceMaterialTable.BuiltInDirt);
            using var physics = new LevelPhysics(world, path => Path.Combine(dir, path));

            foreach (var mode in new[] { ColliderMode.TriMesh, ColliderMode.Convex, ColliderMode.Box })
            {
                var house = new LevelObject
                {
                    Mesh = mesh, Position = new Vector3(pad.X, 20.9f, pad.Y), Rotation = new Vector3(0f, 20f, 0f),
                    Scale = new Vector3(7f), Collider = mode
                };
                physics.AddObject(house);
                var points = new[] { new Vector3(pad.X, 20.9f, pad.Y) };
                physics.Update(Dt, points);

                // Straight down onto the house hits it well above the pad.
                Assert.True(physics.Physics.CastRay(new Vector3d(pad.X, 80, pad.Y), new Vector3(0, -100, 0), out var roof));
                Assert.Equal(house.Id, physics.FindObject(roof.Shape));
                Assert.True(roof.Point.Y > 23.0, $"{mode}: roof at {roof.Point.Y}");

                // Walking at the house from 12 m east stops outside it.
                var start = pad + new Vector2(12f, 0f);
                var player = new KinematicCharacterController(physics.Physics,
                    new Vector3d(start.X, world.HeightAt(start.X, start.Y), start.Y));
                for (var i = 0; i < 240; i++)
                {
                    physics.Update(Dt, points);
                    player.Move(new Vector3(-4f, 0f, 0f), Dt);
                }
                var stop = (Vector3)player.Position;
                output.WriteLine($"{mode}: roof {roof.Point.Y:F2} m, player stopped at x {stop.X - pad.X:F2} m from the centre");
                Assert.True(stop.X - pad.X > 1.5f, $"{mode}: walked into the house to {stop}.");
                Assert.True(stop.X - pad.X < 11f, $"{mode}: never reached the house.");

                // Dropped onto the roof, the player lands on it.
                var drop = new KinematicCharacterController(physics.Physics, new Vector3d(pad.X, 60, pad.Y));
                for (var i = 0; i < 240; i++) drop.Move(Vector3.Zero, Dt);
                Assert.True(drop.Grounded, $"{mode}: fell through the roof.");
                Assert.True(drop.Position.Y > 23.0, $"{mode}: landed at {drop.Position.Y}.");

                physics.RemoveObject(house.Id);
                Assert.False(physics.Physics.CastRay(new Vector3d(pad.X, 80, pad.Y), new Vector3(0, -100, 0), out var bare,
                    CollisionLayers.All & ~CollisionLayers.Terrain & ~CollisionLayers.Trees), $"{mode}: {bare.Point}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ObjectCollider_IsPlacedLikeTheObjectIsDrawn()
    {
        var dir = Directory.CreateTempSubdirectory("sundex-collider-pose-").FullName;
        try
        {
            var glb = Path.Combine(dir, "triangle.glb");
            TestModels.WriteMinimalGlb(glb);
            var cooked = SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName));
            var source = CookedMesh.Load(cooked);
            var level = new Level { Generator = LevelGenerator.Flat };
            using var physics = new LevelPhysics(new World(level), path => Path.Combine(dir, path));
            var obj = new LevelObject
            {
                Mesh = Path.GetRelativePath(dir, cooked), Position = new Vector3(5f, 3f, -2f),
                Rotation = new Vector3(30f, 60f, 10f), Scale = new Vector3(2f, 3f, 1.5f), Collider = ColliderMode.TriMesh
            };
            physics.AddObject(obj);

            // Aim at the triangle's centre where drawing puts it, from in front of its face.
            var m = obj.BuildWorldMatrix();
            var a = Vector3.TransformPosition(source.DequantizePosition((int)source.Indices[0]), m);
            var b = Vector3.TransformPosition(source.DequantizePosition((int)source.Indices[1]), m);
            var c = Vector3.TransformPosition(source.DequantizePosition((int)source.Indices[2]), m);
            var centre = (a + b + c) / 3f;
            var normal = Vector3.Cross(b - a, c - a).Normalized();
            Assert.True(physics.Physics.CastRay((Vector3d)(centre + normal * 2f), -normal * 4f, out var hit,
                CollisionLayers.All), "The ray missed the collider.");
            Assert.True((hit.Point - (Vector3d)centre).Length < 0.01, $"Hit {hit.Point}, drawn at {centre}.");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SculptedPlateau_RebuildsTheGround_AndTheCharacterWalksUpIt()
    {
        var level = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
        var world = new World(level, VistaFeatures.All);
        using var physics = new LevelPhysics(world, path => path);
        physics.Landscape.Trees = false;
        var center = Spawn + new Vector2(30f, 0f);
        var at = new Vector3(center.X, 0f, center.Y);
        physics.Update(Dt, [at]);

        var top = world.HeightAt(center.X, center.Y) + 1.5f;
        TerrainBrush.FlattenAndPaintCircle(world, level, center, 20f, top, SurfaceMaterialTable.BuiltInDirt);
        physics.Update(Dt, [at]);
        Assert.True(physics.Physics.CastRay(new Vector3d(center.X, 500, center.Y), new Vector3(0, -1000, 0), out var hit));
        Assert.Equal(top, hit.Point.Y, 0.01);

        var start = center - new Vector2(30f, 0f);
        var player = new KinematicCharacterController(physics.Physics,
            new Vector3d(start.X, world.HeightAt(start.X, start.Y), start.Y));
        for (var i = 0; i < 400; i++)
        {
            physics.Update(Dt, [(Vector3)player.Position]);
            player.Move(new Vector3(5f, 0f, 0f), Dt);
        }

        var p = (Vector3)player.Position;
        output.WriteLine($"Ended at {p.X - center.X:F1} m from the plateau's centre, {p.Y - top:F3} m from its top");
        Assert.True(p.X > center.X, "Didn't cross the plateau.");
        Assert.True(player.Grounded);
        Assert.Equal(world.HeightAt(p.X, p.Z), p.Y, 0.02f);
    }

    [Theory]
    [InlineData(ColliderMode.Box, 1f)]
    [InlineData(ColliderMode.Convex, 1f)]
    [InlineData(ColliderMode.TriMesh, 1f)]
    [InlineData(ColliderMode.Convex, 8f)] // As big as a truck: its weight is capped, so it can still be shoved.
    public void MovingObject_FallsToTheGround_FarFromThePlayer_AndCanBePushed(ColliderMode collider, float scale)
    {
        var dir = Directory.CreateTempSubdirectory("sundex-moving-").FullName;
        try
        {
            var glb = Path.Combine(dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            var world = new World(new Level { Generator = LevelGenerator.Flat });
            using var physics = new LevelPhysics(world, path => Path.Combine(dir, path)) { MoveObjects = true };
            physics.Landscape.Trees = false;
            var at = new Vector3(300f, world.HeightAt(300f, 0f) + 4f, 0f);
            LevelObject Box(Vector3 position, bool isStatic) => new()
            {
                Mesh = mesh, Position = position, Scale = new Vector3(scale), Collider = collider, Static = isStatic
            };
            var moving = Box(at, false);
            var still = Box(at + new Vector3(0f, 0f, 50f), true);
            physics.AddObject(moving);
            physics.AddObject(still);
            Assert.Single(physics.Moving);

            // The player is 300 m away, so only the object keeps the ground under it.
            for (var i = 0; i < 300; i++) physics.Update(Dt, [Vector3.Zero]);
            var landed = physics.PoseOf(physics.Moving[0]).Position;
            Assert.Equal(world.HeightAt(at.X, at.Z), landed.Y, 0.05f);
            Assert.Equal(at.Y, physics.Physics.GetPosition(physics.GetObjectBody(still.Id)).Y, 0.001);

            var start = at.X - scale * 0.5f - 2f;
            var player = new KinematicCharacterController(physics.Physics, new Vector3d(start, world.HeightAt(start, 0f), 0))
                { PushForce = 2500f };
            for (var i = 0; i < 180; i++)
            {
                physics.Update(Dt, [(Vector3)player.Position]);
                player.Move(new Vector3(4f, 0f, 0f), Dt);
            }
            var pushed = physics.PoseOf(physics.Moving[0]).Position.X - landed.X;
            output.WriteLine($"{collider} x{scale}: landed at {landed}, pushed {pushed:F1} m");
            Assert.True(pushed > 2f, $"Only pushed {pushed} m.");

            physics.RemoveObject(moving.Id);
            Assert.Empty(physics.Moving);
            Assert.Equal(0, physics.Buoyancy.BodyCount);
            physics.Update(Dt, [Vector3.Zero]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A model's origin is usually at its base, so the water has to lift it by its middle.</summary>
    [Fact]
    public void MovingObject_FloatsUpright_WithAFifthUnderWater()
    {
        var dir = Directory.CreateTempSubdirectory("sundex-floating-").FullName;
        try
        {
            var glb = Path.Combine(dir, "box.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            var level = new Level { Generator = LevelGenerator.Flat };
            level.WaterBodies.Add(new LevelWaterBody
            {
                Name = "Pool", Kind = WaterBodyKind.Lake, Elevation = 10f, Center = Vector2.Zero, HalfExtents = new Vector2(40f)
            });
            level.NotifyWaterBodiesChanged();
            using var physics = new LevelPhysics(new World(level), path => Path.Combine(dir, path)) { MoveObjects = true };
            physics.AddObject(new LevelObject
            {
                Mesh = mesh, Position = new Vector3(0f, 12f, 0f), Scale = new Vector3(2f), Collider = ColliderMode.Convex, Static = false
            });
            for (var i = 0; i < 900; i++) physics.Update(Dt, [Vector3.Zero]);

            var (position, rotation) = physics.PoseOf(physics.Moving[0]);
            var up = Vector3.Transform(Vector3.UnitY, rotation);
            output.WriteLine($"Floats with its base at {position.Y:F2} m, up {up}");
            Assert.InRange(position.Y, 9.4f, 9.8f); // 2 m tall, water at 10 m
            Assert.True(up.Y > 0.98f, $"Tipped over: {up}.");

            // Someone standing on it pushes it deeper, and it comes back up without them.
            using (var rider = new KinematicCharacterController(physics.Physics, new Vector3d(0, position.Y + 2f, 0)))
            {
                rider.EnableBody();
                for (var i = 0; i < 600; i++)
                {
                    physics.Update(Dt, [Vector3.Zero]);
                    rider.Move(Vector3.Zero, Dt);
                }
                var loaded = physics.PoseOf(physics.Moving[0]).Position.Y;
                output.WriteLine($"With a rider {loaded:F2} m");
                Assert.True(rider.Grounded);
                Assert.Equal(loaded + 2f, rider.Position.Y, 0.05);
                Assert.Equal(position.Y - 0.16f, loaded, 0.05f);
            }
            for (var i = 0; i < 600; i++) physics.Update(Dt, [Vector3.Zero]);
            Assert.Equal(position.Y, physics.PoseOf(physics.Moving[0]).Position.Y, 0.03f);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void PhysicsPolish_HeightRange_FastSetTransform_And_TriggerVolumeEvents()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-polish-phys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var glbPath = Path.Combine(tempDir, "box.glb");
            TestModels.WriteBoxGlb(glbPath);
            var meshPath = Path.Combine(tempDir, "box.snx.mesh");
            GltfCooker.Cook(glbPath).Save(meshPath);

            // 1. Custom tall HeightRange (-200..500 m) with terrain sculpted to +420 m must NOT clamp at 384 m.
            var level = new Level
            {
                Generator = LevelGenerator.Flat,
                HeightRange = new LevelHeightRange(-200f, 500f)
            };
            var tallH = new float[LevelChunk.SampleCount];
            Array.Fill(tallH, 420f);
            level.TrySetChunk(new Vector2i(0, 0), new LevelChunk(new Vector2i(0, 0), tallH, new uint[LevelChunk.SampleCount], 1));

            var world = new World(level, VistaFeatures.None);
            using var physics = new LevelPhysics(world, _ => meshPath);
            physics.Update(LevelPhysics.TimeStep, [new Vector3(16f, 420f, 16f)]);

            Assert.True(physics.Physics.CastRay(new Vector3d(16, 450, 16), new Vector3(0, -100, 0), out var hit),
                "Expected raycast to hit +420 m terrain heightfield.");
            Assert.Equal(420.0, hit.Point.Y, 0.05);

            // 2. Fast SetTransform on UpdateObject preserves BodyId when only Position/Rotation changes,
            //    and rebuilds when Scale changes.
            var obj = new LevelObject
            {
                Name = "Crate",
                Mesh = "box.snx.mesh",
                Position = new Vector3(5f, 421f, 5f),
                Collider = ColliderMode.Box
            };
            physics.AddObject(obj);
            var bodyBefore = physics.GetObjectBody(obj.Id);
            Assert.False(bodyBefore.IsNull);

            var moved = obj with { Position = new Vector3(12f, 421f, 5f), Rotation = new Vector3(0f, 45f, 0f) };
            physics.UpdateObject(moved);
            var bodyAfterMove = physics.GetObjectBody(obj.Id);
            Assert.Equal(bodyBefore, bodyAfterMove);
            Assert.Equal(12.0, physics.Physics.GetPosition(bodyAfterMove).X, 0.01);

            var scaled = moved with { Scale = new Vector3(2f, 2f, 2f) };
            physics.UpdateObject(scaled);
            var bodyAfterScale = physics.GetObjectBody(obj.Id);
            Assert.NotEqual(bodyBefore, bodyAfterScale);

            // 3. KinematicCharacterController with EnableSensorVisitor walking through a Trigger volume emits Enter + Exit.
            var trigger = new LevelVolume
            {
                Name = "QuestZone",
                Kind = LevelVolumeKind.Trigger,
                Shape = LevelVolumeShape.Box,
                Position = new Vector3(18f, 421f, 16f),
                Extents = new Vector3(1.5f, 2f, 3f)
            };
            physics.AddVolume(trigger);

            using var walker = new KinematicCharacterController(physics.Physics, new Vector3d(14.0, 420.1, 16.0));
            walker.EnableSensorVisitor(userData: 777UL);

            var entered = false;
            var exited = false;
            Span<Vector3> focus = stackalloc Vector3[1];
            for (var step = 0; step < 180; step++)
            {
                walker.Move(new Vector3(4f, 0f, 0f), LevelPhysics.TimeStep);
                focus[0] = (Vector3)walker.Position;
                physics.Update(LevelPhysics.TimeStep, focus);
                foreach (var ev in physics.TriggerEvents)
                {
                    if (ev.VolumeId != trigger.Id || ev.VisitorUserData != 777UL) continue;
                    if (ev.Entered) entered = true;
                    else exited = true;
                }
            }

            Assert.True(entered, "Walking character never triggered Enter on Trigger volume.");
            Assert.True(exited, "Walking character never triggered Exit on Trigger volume.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "Sundex.slnx"))) dir = Directory.GetParent(dir)!.FullName;
        return dir;
    }
}
