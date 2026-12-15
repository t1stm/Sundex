using OpenTK.Mathematics;
using Serilog.Core;
using Sundex.Audio.Null;
using Sundex.Editor;
using Sundex.Editor.Terrain;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Audio;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Water;

namespace Sundex.Render3D.Landscape.Tests;

public class LevelWaterTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-water-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void WaterBodiesJsonV2RoundtripAndV1Compatibility()
    {
        var dir = TempDir();
        try
        {
            var level = new Level { Name = "Hydrology Roundtrip", Generator = LevelGenerator.Flat };
            var riverSpline = new LevelSpline
            {
                Name = "Creek",
                Kind = SplineKind.River,
                Width = 6f,
                Points =
                [
                    new LevelSplinePoint(new Vector3(0f, 5f, 0f)),
                    new LevelSplinePoint(new Vector3(40f, 4f, 0f))
                ]
            };
            level.Splines.Add(riverSpline);

            var lakeId = Guid.NewGuid();
            var polyId = Guid.NewGuid();
            var riverId = Guid.NewGuid();
            var oceanId = Guid.NewGuid();

            level.WaterBodies.Add(new LevelWaterBody
            {
                Id = lakeId,
                Name = "Meadow Lake",
                Kind = WaterBodyKind.Lake,
                Elevation = 14.5f,
                Center = new Vector2(-100f, 80f),
                HalfExtents = new Vector2(45f, 35f),
                WaveScale = 1.1f,
                Clarity = 7.5f,
                ShallowColor = new Vector3(0.14f, 0.42f, 0.38f),
                DeepColor = new Vector3(0.02f, 0.08f, 0.14f),
                FoamThreshold = 0.5f,
                FlowSpeed = 0f,
                RefractionStrength = 0.04f,
                Roughness = 0.05f,
                Tags = ["swimmable", "lake"]
            });
            level.WaterBodies.Add(new LevelWaterBody
            {
                Id = polyId,
                Name = "Pond",
                Kind = WaterBodyKind.Lake,
                Elevation = 8f,
                Center = new Vector2(20f, 30f),
                Polygon = [new(-8f, -6f), new(9f, -5f), new(7f, 8f), new(-6f, 7f)]
            });
            level.WaterBodies.Add(new LevelWaterBody
            {
                Id = riverId,
                Name = "Creek Water",
                Kind = WaterBodyKind.River,
                SplineId = riverSpline.Id,
                Elevation = -0.1f,
                FlowSpeed = 2.2f
            });
            level.WaterBodies.Add(new LevelWaterBody
            {
                Id = oceanId,
                Name = "Global Sea",
                Kind = WaterBodyKind.Ocean,
                Elevation = -2f,
                WaveScale = 1.4f
            });

            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);

            Assert.Equal(4, loaded.WaterBodies.Count);
            var lake = loaded.FindWaterBody(lakeId);
            Assert.NotNull(lake);
            Assert.Equal("Meadow Lake", lake.Name);
            Assert.Equal(WaterBodyKind.Lake, lake.Kind);
            Assert.Equal(14.5f, lake.Elevation, 3);
            Assert.Equal(new Vector2(-100f, 80f), lake.Center);
            Assert.Equal(new Vector2(45f, 35f), lake.HalfExtents);
            Assert.Equal(7.5f, lake.Clarity, 3);
            Assert.Equal(0.04f, lake.RefractionStrength, 4);
            Assert.Equal(["swimmable", "lake"], lake.Tags);

            var poly = loaded.FindWaterBody(polyId);
            Assert.NotNull(poly);
            Assert.Equal(4, poly.Polygon.Count);
            Assert.Equal(new Vector2(9f, -5f), poly.Polygon[1]);

            var river = loaded.FindWaterBody(riverId);
            Assert.NotNull(river);
            Assert.Equal(WaterBodyKind.River, river.Kind);
            Assert.Equal(riverSpline.Id, river.SplineId);
            Assert.Equal(2.2f, river.FlowSpeed, 3);

            var ocean = loaded.FindWaterBody(oceanId);
            Assert.NotNull(ocean);
            Assert.Equal(WaterBodyKind.Ocean, ocean.Kind);
            Assert.Equal(-2f, ocean.Elevation, 3);

            // Legacy v1 manifest without waterBodies loads cleanly with empty list.
            var v1Dir = TempDir();
            try
            {
                File.WriteAllText(Path.Combine(v1Dir, "level.json"), """
                    {
                      "version": 1,
                      "name": "Legacy",
                      "base": { "generator": "flat", "seed": 1 },
                      "spawn": { "position": [0, 0], "yaw": -90, "pitch": 0 }
                    }
                    """);
                var v1 = LevelFile.Load(v1Dir);
                Assert.Empty(v1.WaterBodies);
            }
            finally
            {
                Directory.Delete(v1Dir, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void QueryWaterAccuracyAcrossLakePolygonRiverAndOcean()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var lake = new LevelWaterBody
        {
            Name = "RectLake",
            Kind = WaterBodyKind.Lake,
            Elevation = 5f,
            Center = new Vector2(0f, 0f),
            HalfExtents = new Vector2(10f, 8f)
        };
        var polyLake = new LevelWaterBody
        {
            Name = "TriPond",
            Kind = WaterBodyKind.Lake,
            Elevation = 3f,
            Center = new Vector2(40f, 0f),
            Polygon = [new(0f, -10f), new(10f, 10f), new(-10f, 10f)]
        };
        var riverSpline = new LevelSpline
        {
            Name = "EastRiver",
            Kind = SplineKind.River,
            Width = 8f,
            Points =
            [
                new LevelSplinePoint(new Vector3(-20f, 6f, 40f)),
                new LevelSplinePoint(new Vector3(20f, 4f, 40f))
            ]
        };
        var river = new LevelWaterBody
        {
            Name = "EastRiverWater",
            Kind = WaterBodyKind.River,
            SplineId = riverSpline.Id,
            Elevation = 0f,
            FlowSpeed = 3.0f
        };
        level.Splines.Add(riverSpline);
        level.WaterBodies.Add(lake);
        level.WaterBodies.Add(polyLake);
        level.WaterBodies.Add(river);
        level.NotifyWaterBodiesChanged();

        var world = new World(level, VistaFeatures.None);

        // Inside rectangular lake (flat terrain Y=0 -> depth = 5 m)
        var sLake = world.QueryWater(2f, -3f);
        Assert.True(sLake.InWater);
        Assert.Equal(5f, sLake.SurfaceY, 2);
        Assert.Equal(5f, sLake.Depth, 2);
        Assert.Equal(lake.Id, sLake.WaterBodyId);
        Assert.True(world.TryGetWaterHeight(2f, -3f, out var wy) && MathF.Abs(wy - 5f) < 0.01f);

        // Outside rectangular lake
        Assert.False(world.QueryWater(15f, 0f).InWater);
        Assert.False(world.TryGetWaterHeight(15f, 0f, out _));

        // Inside vs outside triangle polygon pond
        var sPolyIn = world.QueryWater(40f, 4f);
        Assert.True(sPolyIn.InWater);
        Assert.Equal(polyLake.Id, sPolyIn.WaterBodyId);
        Assert.False(world.QueryWater(49f, -9f).InWater); // inside AABB but outside triangle

        // Midpoint of river: graded height = 5 m, tangent = (+1, 0), flowSpeed = 3 m/s
        var sRiver = world.QueryWater(0f, 40f);
        Assert.True(sRiver.InWater);
        Assert.Equal(river.Id, sRiver.WaterBodyId);
        Assert.InRange(sRiver.SurfaceY, 4.8f, 5.2f);
        Assert.InRange(sRiver.FlowVelocity.X, 2.8f, 3.2f);
        Assert.InRange(MathF.Abs(sRiver.FlowVelocity.Y), 0f, 0.2f);
        Assert.False(world.QueryWater(0f, 50f).InWater);

        // Add global ocean below ground (Y = -2) -> terrain is at 0 so ocean is NOT above terrain
        level.WaterBodies.Add(new LevelWaterBody { Name = "LowSea", Kind = WaterBodyKind.Ocean, Elevation = -2f });
        level.NotifyWaterBodiesChanged();
        Assert.False(world.QueryWater(200f, 200f).InWater);

        // Raise ocean above terrain (Y = 2.5) -> submerged everywhere outside higher bodies
        level.WaterBodies[^1] = level.WaterBodies[^1] with { Elevation = 2.5f };
        level.NotifyWaterBodiesChanged();
        var sOcean = world.QueryWater(200f, 200f);
        Assert.True(sOcean.InWater);
        Assert.Equal(2.5f, sOcean.Depth, 2);
    }

    [Fact]
    public void UnderwaterVegetationSuppression_ZeroGrassAndTreesUnderWater()
    {
        var level = new Level { Generator = LevelGenerator.Forest, Seed = 42 };
        // Place a lake well above the terrain around spawn so the center is deeply submerged.
        var baseWorld = new World(level, VistaFeatures.None);
        var spawn = baseWorld.SpawnPosition;
        var spawnY = baseWorld.HeightAt(spawn.X, spawn.Y);

        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "FloodedBasin",
            Kind = WaterBodyKind.Lake,
            Elevation = spawnY + 12f,
            Center = spawn,
            HalfExtents = new Vector2(24f, 24f)
        });
        level.NotifyWaterBodiesChanged();

        var world = new World(level, VistaFeatures.None);
        Assert.Equal(0f, world.GrassDensityAt(spawn.X, spawn.Y));
        Assert.Equal(0f, world.GrassSplatAt(spawn.X, spawn.Y).X);

        var trunks = new List<TreeTrunkInfo>();
        world.QueryTreeTrunks(spawn - new Vector2(20f), spawn + new Vector2(20f), trunks);
        foreach (var trunk in trunks)
        {
            var water = world.QueryWater(trunk.Position.X, trunk.Position.Z);
            Assert.False(water.InWater && water.Depth > 0.05f,
                $"Tree spawned underwater at {trunk.Position} (depth {water.Depth:F2} m).");
        }
    }

    [Fact]
    public void BuoyancySystem_DynamicBoxSettlesAtArchimedesEquilibriumAndDriftsInRiver()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "TestPool",
            Kind = WaterBodyKind.Lake,
            Elevation = 10f,
            Center = Vector2.Zero,
            HalfExtents = new Vector2(40f, 40f)
        });
        level.NotifyWaterBodiesChanged();

        var world = new World(level, VistaFeatures.None);
        using var levelPhysics = new LevelPhysics(world, _ => throw new NotSupportedException());

        // 1x1x1 m wooden box (density 500 kg/m^3 -> should float with 50% submerged, center at Y ≈ 10.0 m).
        var boxBody = levelPhysics.Physics.CreateBody(BodyType.Dynamic, new Vector3d(0.0, 11.5, 0.0));
        levelPhysics.Physics.AddBox(boxBody, new Vector3(0.5f, 0.5f, 0.5f), Vector3.Zero, new ShapeOptions { Density = 500f });
        Assert.InRange(levelPhysics.Physics.GetMass(boxBody), 495f, 505f);

        levelPhysics.Buoyancy.Register(boxBody, new BuoyancyBodyConfig(new Vector3(0.5f, 0.5f, 0.5f)));

        var focus = new Vector3[1];
        for (var i = 0; i < 300; i++)
            levelPhysics.Update(LevelPhysics.TimeStep, focus);

        var finalPos = levelPhysics.Physics.GetPosition(boxBody);
        var submerged = levelPhysics.Buoyancy.GetSubmergedFraction(boxBody);
        Assert.InRange(finalPos.Y, 9.75, 10.25);
        Assert.InRange(submerged, 0.35f, 0.65f);

        // Now test river current drifting a buoyant crate downstream along +X.
        var riverSpline = new LevelSpline
        {
            Name = "CurrentTest",
            Kind = SplineKind.River,
            Width = 16f,
            Points =
            [
                new LevelSplinePoint(new Vector3(80f, 10f, 0f)),
                new LevelSplinePoint(new Vector3(160f, 10f, 0f))
            ]
        };
        level.Splines.Add(riverSpline);
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "CurrentWater",
            Kind = WaterBodyKind.River,
            SplineId = riverSpline.Id,
            Elevation = 0f,
            FlowSpeed = 3.5f
        });
        level.NotifyWaterBodiesChanged();

        var crate = levelPhysics.Physics.CreateBody(BodyType.Dynamic, new Vector3d(100.0, 10.0, 0.0));
        levelPhysics.Physics.AddBox(crate, new Vector3(0.5f, 0.5f, 0.5f), Vector3.Zero, new ShapeOptions { Density = 500f });
        levelPhysics.Buoyancy.Register(crate, new BuoyancyBodyConfig(new Vector3(0.5f, 0.5f, 0.5f)));

        focus[0] = new Vector3(100f, 10f, 0f);
        for (var i = 0; i < 120; i++)
            levelPhysics.Update(LevelPhysics.TimeStep, focus);

        var driftedPos = levelPhysics.Physics.GetPosition(crate);
        Assert.True(driftedPos.X > 102.0, $"Expected river current to push crate downstream (+X), got X={driftedPos.X:F2}.");
        Assert.InRange(driftedPos.Y, 9.5, 10.5);
    }

    [Fact]
    public void KinematicCharacterController_TransitionsGroundedWadingSwimmingAndFootsteps()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        // Shallow wading pool at X in [10..30] (depth 0.6 m), deep swimming pool at X in [40..80] (depth 4.0 m).
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "ShallowPool",
            Kind = WaterBodyKind.Lake,
            Elevation = 0.6f,
            Center = new Vector2(20f, 0f),
            HalfExtents = new Vector2(10f, 10f)
        });
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "DeepLake",
            Kind = WaterBodyKind.Lake,
            Elevation = 4.0f,
            Center = new Vector2(60f, 0f),
            HalfExtents = new Vector2(20f, 20f)
        });
        level.NotifyWaterBodiesChanged();

        var world = new World(level, VistaFeatures.None);
        using var levelPhysics = new LevelPhysics(world, _ => throw new NotSupportedException());
        var focus = new Vector3[1];

        using var cc = new KinematicCharacterController(levelPhysics.Physics, new Vector3d(0.0, 0.05, 0.0))
        {
            WaterQuery = (x, z) =>
            {
                var w = world.QueryWater((float)x, (float)z);
                return (w.InWater, w.SurfaceY, w.FlowVelocity);
            }
        };

        // 1. Dry ground -> Grounded, not wading, not swimming.
        focus[0] = (Vector3)cc.Position;
        levelPhysics.Update(0f, focus);
        for (var i = 0; i < 10; i++) cc.Move(new Vector3(4f, 0f, 0f), 1f / 60f);
        Assert.True(cc.Grounded);
        Assert.False(cc.IsWading);
        Assert.False(cc.IsSwimming);

        // 2. Shallow wading pool (0.6 m depth) -> IsWading, speed reduced, landing cushioned.
        cc.Teleport(new Vector3d(20.0, 0.5, 0.0));
        focus[0] = (Vector3)cc.Position;
        levelPhysics.Update(0f, focus);
        for (var i = 0; i < 40; i++) cc.Move(new Vector3(4f, 0f, 0f), 1f / 60f);
        Assert.True(cc.Grounded);
        Assert.True(cc.IsWading);
        Assert.False(cc.IsSwimming);
        Assert.True(cc.Velocity.X < 3.6f, $"Expected wading to slow walk speed below 3.6 m/s, got {cc.Velocity.X:F2}.");
        Assert.Equal(0f, cc.LandingSpeed);

        // Footsteps in wading pool use the "water" tag.
        using var audioDevice = new NullAudioDevice(Logger.None, 48000);
        using var footsteps = new FootstepController(world, audioDevice);
        footsteps.TriggerStep((Vector3)cc.Position);
        Assert.Equal("water", footsteps.LastPlayedTag);

        // 3. Deep lake (4.0 m depth) -> IsSwimming, buoyant, Space ascends and Ctrl dives.
        cc.Teleport(new Vector3d(60.0, 2.0, 0.0));
        focus[0] = (Vector3)cc.Position;
        levelPhysics.Update(0f, focus);
        for (var i = 0; i < 15; i++) cc.Move(new Vector3(2f, 0f, 0f), 1f / 60f, swimVerticalInput: 0f);
        Assert.True(cc.IsSwimming);
        Assert.False(cc.Grounded);

        var yBeforeDive = cc.Position.Y;
        for (var i = 0; i < 20; i++) cc.Move(Vector3.Zero, 1f / 60f, swimVerticalInput: -1f);
        Assert.True(cc.Position.Y < yBeforeDive - 0.3, "Expected swim dive (-1) to descend.");

        var yBeforeAscend = cc.Position.Y;
        for (var i = 0; i < 20; i++) cc.Move(Vector3.Zero, 1f / 60f, swimVerticalInput: +1f);
        Assert.True(cc.Position.Y > yBeforeAscend + 0.3, "Expected swim ascend (+1) to rise.");
    }

    [Fact]
    public void RiverSplineCarving_AndValidation_AndUndoCommand()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var riverSpline = new LevelSpline
        {
            ChannelDepth = 2f,
            Name = "CarvedRiver",
            Kind = SplineKind.River,
            Width = 8f,
            BlendWidth = 3f,
            Points =
            [
                new LevelSplinePoint(new Vector3(0f, 0f, 0f)),
                new LevelSplinePoint(new Vector3(30f, 0f, 0f))
            ]
        };
        level.Splines.Add(riverSpline);
        var riverWater = new LevelWaterBody
        {
            Name = "CarvedRiverWater",
            Kind = WaterBodyKind.River,
            SplineId = riverSpline.Id,
            Elevation = -0.1f,
            FlowSpeed = 1.8f
        };
        level.WaterBodies.Add(riverWater);
        level.NotifyWaterBodiesChanged();

        var world = new World(level, VistaFeatures.None);
        var cmd = SplineLayers.Stamp(world, level, riverSpline);
        Assert.NotNull(cmd);

        // Centerline carved ~2 m down while outer bank stays near 0 m.
        var centerBedY = world.HeightAt(15f, 0f);
        var bankY = world.HeightAt(15f, 10f);
        Assert.InRange(centerBedY, -2.15f, -1.75f);
        Assert.InRange(bankY, -0.15f, 0.15f);

        // Water query over carved riverbed reports ~1.9 m water depth!
        var sample = world.QueryWater(15f, 0f);
        Assert.True(sample.InWater);
        Assert.InRange(sample.Depth, 1.6f, 2.1f);

        // Validation: broken river spline & non-positive lake extents flagged as Errors.
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "BrokenRiver",
            Kind = WaterBodyKind.River,
            SplineId = Guid.NewGuid()
        });
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = "BadLake",
            Kind = WaterBodyKind.Lake,
            HalfExtents = new Vector2(0f, -5f)
        });
        var report = LevelValidator.Validate(level, assetsRoot: null);
        Assert.Contains(report.Issues, i => i.Category == "Water" && i.Message.Contains("BrokenRiver"));
        Assert.Contains(report.Issues, i => i.Category == "Water" && i.Message.Contains("BadLake"));
    }

    [Fact]
    public void MovingOrScalingLake_InvalidatesOnlyOverlappingChunks_NotGlobalRevision()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var lake = new LevelWaterBody
        {
            Name = "Pond",
            Kind = WaterBodyKind.Lake,
            Elevation = 4f,
            Center = new Vector2(16f, 16f),
            HalfExtents = new Vector2(10f, 10f)
        };
        level.WaterBodies.Add(lake);
        level.NotifyWaterBodiesChanged();

        var oldChunk = new Vector2i(0, 0);
        var movedChunk = new Vector2i(6, 0);   // X in [192..224]
        var scaledChunk = new Vector2i(7, 0);  // X in [224..256]
        var farChunk = new Vector2i(20, 20);

        // 1. Moving the lake invalidates only the old and new chunk neighborhoods, leaving farChunk & GlobalRevision intact.
        var globalBeforeMove = level.GlobalRevision;
        var farBeforeMove = level.GetNeighborhoodRevision(farChunk);
        var oldBeforeMove = level.GetNeighborhoodRevision(oldChunk);
        var movedBeforeMove = level.GetNeighborhoodRevision(movedChunk);

        level.WaterBodies[0] = lake = lake with { Center = new Vector2(208f, 16f) };
        level.NotifyWaterBodiesChanged();

        Assert.Equal(globalBeforeMove, level.GlobalRevision);
        Assert.Equal(farBeforeMove, level.GetNeighborhoodRevision(farChunk));
        Assert.True(level.GetNeighborhoodRevision(oldChunk) > oldBeforeMove);
        Assert.True(level.GetNeighborhoodRevision(movedChunk) > movedBeforeMove);

        // 2. Scaling the lake invalidates only chunks touched by the new footprint.
        var globalBeforeScale = level.GlobalRevision;
        var farBeforeScale = level.GetNeighborhoodRevision(farChunk);
        var scaledBeforeScale = level.GetNeighborhoodRevision(scaledChunk);

        level.WaterBodies[0] = lake = lake with { HalfExtents = new Vector2(24f, 10f) };
        level.NotifyWaterBodiesChanged();

        Assert.Equal(globalBeforeScale, level.GlobalRevision);
        Assert.Equal(farBeforeScale, level.GetNeighborhoodRevision(farChunk));
        Assert.True(level.GetNeighborhoodRevision(scaledChunk) > scaledBeforeScale);

        // 3. Visual-only water edits (clarity, wave scale, colors) update WaterRevision without touching ground/boxes.
        var waterRevBeforeVisual = level.WaterRevision;
        var waterBoxRevBeforeVisual = level.WaterBoxRevision;
        var revBeforeVisual = level.Revision;
        var globalBeforeVisual = level.GlobalRevision;
        var movedBeforeVisual = level.GetNeighborhoodRevision(movedChunk);

        level.WaterBodies[0] = lake with { Clarity = 12f, WaveScale = 2.0f, ShallowColor = new Vector3(0.2f, 0.5f, 0.4f) };
        level.NotifyWaterBodiesChanged();

        Assert.True(level.WaterRevision > waterRevBeforeVisual);
        Assert.Equal(waterBoxRevBeforeVisual, level.WaterBoxRevision);
        Assert.Equal(revBeforeVisual, level.Revision);
        Assert.Equal(globalBeforeVisual, level.GlobalRevision);
        Assert.Equal(movedBeforeVisual, level.GetNeighborhoodRevision(movedChunk));

        // 4. Adding a global Ocean still bumps GlobalRevision so all terrain/vegetation updates.
        var globalBeforeOcean = level.GlobalRevision;
        level.WaterBodies.Add(new LevelWaterBody { Name = "Sea", Kind = WaterBodyKind.Ocean, Elevation = 2f });
        level.NotifyWaterBodiesChanged();
        Assert.True(level.GlobalRevision > globalBeforeOcean);
    }
}
