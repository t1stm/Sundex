using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Sundex.Editor;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Stamped splines as layers: crossing ones stay right, sculpting on top stays, and props and undo follow.</summary>
public class SplineLayersTests
{
    private const int Reach = 60;

    private static LevelSpline Road(string name, byte material, params Vector3[] points) => new()
    {
        Name = name,
        Width = 6f,
        BlendWidth = 3f,
        MaterialId = material,
        Points = [.. points.Select(p => new LevelSplinePoint(p))]
    };

    private static LevelSpline EastWest(float z = 0f, float y = 6f) =>
        Road("A", SurfaceMaterialTable.BuiltInStone, new(-40f, y, z), new(40f, y, z));

    private static LevelSpline NorthSouth(float y = 9f) =>
        Road("B", SurfaceMaterialTable.BuiltInDirt, new(0f, y, -40f), new(0f, y, 40f));

    private static (World World, Level Level) Stamped(params LevelSpline[] splines)
    {
        var level = new Level { Name = "Layers", Generator = LevelGenerator.Flat };
        var world = new World(level);
        foreach (var spline in splines)
        {
            level.Splines.Add(spline);
            SplineLayers.Stamp(level, spline);
        }
        return (world, level);
    }

    private static List<IUndoCommand> Change(World world, Level level, string name, Func<LevelSpline, LevelSpline> edit,
        SplineStampPlace place = SplineStampPlace.Keep)
    {
        var steps = new List<IUndoCommand>();
        var before = level.Splines.Single(s => s.Name == name);
        SplineLayers.Change(level, before, edit(before), place, steps);
        return steps;
    }

    private static void Sculpt(Level level, int x, int z, float by)
    {
        var brush = new TerrainBrush();
        brush.BeginStroke("Raise", 0f);
        Assert.True(brush.AddHeightSample(level, x, z, by));
        brush.EndStroke(level);
    }

    private static void AssertSameTerrain(Level expected, Level actual)
    {
        for (var z = -Reach; z <= Reach; z++)
        for (var x = -Reach; x <= Reach; x++)
        {
            var (wantHeight, wantSurface) = TerrainBrush.ReadSample(expected, x, z);
            var (height, surface) = TerrainBrush.ReadSample(actual, x, z);
            Assert.True(MathF.Abs(wantHeight - height) < 1e-4f && wantSurface == surface,
                $"({x}, {z}): height {height}, expected {wantHeight}; surface {surface:X8}, expected {wantSurface:X8}");
            Assert.Equal(expected.IsVegetationExcluded(x, z), actual.IsVegetationExcluded(x, z));
        }
    }

    [Fact]
    public void ReshapingOrRemovingACrossedRoad_LeavesTheOtherAsIfStampedOnWhatIsLeft()
    {
        var (world, level) = Stamped(EastWest(), NorthSouth());

        Change(world, level, "A", a => a with { Points = EastWest(z: 20f, y: 3f).Points });
        AssertSameTerrain(Stamped(EastWest(z: 20f, y: 3f), NorthSouth()).Level, level);

        Change(world, level, "A", a => a, SplineStampPlace.Remove);
        AssertSameTerrain(Stamped(NorthSouth()).Level, level);

        Change(world, level, "B", b => b, SplineStampPlace.Remove);
        AssertSameTerrain(Stamped().Level, level);
        Assert.False(level.IsVegetationExcluded(0f, 0f));
    }

    [Fact]
    public void StampingAgain_PutsTheRoadOverTheOneItCrosses()
    {
        var (world, level) = Stamped(EastWest(), NorthSouth());
        var crossing = TerrainBrush.ReadSample(level, 0, 0).Surface;
        Change(world, level, "A", a => a, SplineStampPlace.Top);
        Assert.NotEqual(crossing, TerrainBrush.ReadSample(level, 0, 0).Surface);
        AssertSameTerrain(Stamped(NorthSouth(), EastWest()).Level, level);
    }

    [Fact]
    public void WhereSplinesMeet_TheLaterTakesTheEarliersHeight_AndFollowsIt()
    {
        var (world, level) = Stamped(EastWest(), NorthSouth());
        for (var z = -3; z <= 3; z++) Assert.Equal(6f, world.EvalHeight(0f, z), 2);
        Assert.Equal(9f, world.EvalHeight(0f, 40f), 2);
        for (var z = 0; z < 39; z++)
            Assert.InRange(world.EvalHeight(0f, z + 1) - world.EvalHeight(0f, z), -0.01f, 0.2f);

        Change(world, level, "A", a => a with { Points = EastWest(y: 11f).Points });
        Assert.Equal(11f, world.EvalHeight(0f, 0f), 2);
        AssertSameTerrain(Stamped(EastWest(y: 11f), NorthSouth()).Level, level);

        // One that starts or ends on another meets it there.
        var (branch, _) = Stamped(EastWest(), Road("B", SurfaceMaterialTable.BuiltInDirt, new(0f, 9f, 40f), new(0f, 9f, 1f)));
        Assert.Equal(6f, branch.EvalHeight(0f, 1f), 2);
    }

    [Fact]
    public void NothingDigsUnderAPavedRoad_WhicheverIsStampedLast()
    {
        var paved = EastWest(y: 8f) with { Road = RoadProfile.Country };
        foreach (var trail in new[] { NorthSouth(y: 1f), NorthSouth(y: 1f) with { Kind = SplineKind.River } })
        foreach (var splines in new[] { new[] { paved, trail }, [trail, paved] })
        {
            var (world, level) = Stamped(splines);
            for (var x = -20; x <= 20; x++)
                Assert.Equal(8f - RoadProfile.BedDepth, world.EvalHeight(x, 0f), 2);
            var trailNow = level.Splines.Single(s => s.Name == "B");
            Assert.Equal(trail.Kind != SplineKind.River, trailNow.Joins.Count > 0);

            // Sculpting beside it reaches up to the road, which holds its height.
            var brush = new TerrainBrush();
            brush.BeginStroke("Raise", 0f);
            var originals = new Dictionary<Guid, LevelSpline>();
            var before = world.EvalHeight(20f, 12f);
            for (var dab = 0; dab < 4; dab++)
            {
                SplineLayers.SculptUnderStamps(brush, world, level, new Vector2(12f, 0f), new Vector2(28f, 16f),
                    () => brush.ApplySculpt(world, level, new Vector2(20f, 8f), 8f, 1f, SculptMode.Raise, 0.05f), originals);
                brush.FlushFrame(level);
            }
            brush.EndStroke(level);
            Assert.True(world.EvalHeight(20f, 12f) > before + 0.2f);
            Assert.Equal(8f - RoadProfile.BedDepth, world.EvalHeight(20f, 0f), 2);

            // And all of it comes off again.
            Change(world, level, "A", a => a, SplineStampPlace.Remove);
            Change(world, level, "B", b => b, SplineStampPlace.Remove);
            Assert.Equal(0f, world.EvalHeight(0f, 0f), 3);
            Assert.Equal(0f, world.EvalHeight(-30f, 3f), 3);
        }
    }

    [Fact]
    public void ReshapingPartOfALongSpline_GivesWhatStampingItAnewWould()
    {
        LevelSpline Long(float z) => Road("Long", SurfaceMaterialTable.BuiltInStone, new(-55f, 2f, 0f), new(-30f, 5f, 10f), new(-10f, 1f, z),
            new(15f, 6f, -10f), new(35f, 3f, 0f), new(55f, 8f, 20f)) with { BankMaterialId = SurfaceMaterialTable.BuiltInDirt };
        var (world, level) = Stamped(EastWest(), Long(-20f), NorthSouth());
        Change(world, level, "Long", s => s with { Points = Long(12f).Points });
        AssertSameTerrain(Stamped(EastWest(), Long(12f), NorthSouth()).Level, level);
    }

    [Fact]
    public void ReshapingAPavedRoad_LeavesWhatStandsOnTheRestOfItInPlace()
    {
        LevelSpline Street(float x) => Road("Street", SurfaceMaterialTable.BuiltInStone,
            new(-55f, 2f, 0f), new(x, 2f, 8f), new(-10f, 2f, 0f), new(20f, 2f, 0f), new(55f, 2f, 0f)) with
        {
            Road = RoadProfile.Street with
            {
                Stretches = [new RoadStretch(85f, 95f, 0f, null)],
                Details = [RoadDetail.Create(RoadDetailKind.Crosswalk, 75f, 0f), RoadDetail.Create(RoadDetailKind.Pothole, 100f, 1f)]
            }
        };
        var (world, level) = Stamped(Street(-30f));
        var before = level.Splines[0];
        var was = RoadPath.Create(before)!;
        // The way the editor commits a dragged point.
        Change(world, level, "Street", s => RoadTool.KeepInPlace(s, s with
        {
            Points = [.. Street(-30f).Points.Select((p, i) => i == 1 ? new LevelSplinePoint(p.Position + new Vector3(0f, 0f, 12f)) : p)]
        }));
        var after = level.Splines[0];
        var now = RoadPath.Create(after)!;
        Assert.True(now.Length > was.Length + 3f);
        for (var i = 0; i < 2; i++)
            Assert.True((was.At(before.Road!.Details[i].Along).Position - now.At(after.Road!.Details[i].Along).Position).Length < 0.05f);
        Assert.True((was.At(85f).Position - now.At(after.Road!.Stretches[0].From).Position).Length < 0.05f);

        // Only the ground along the moved point was graded again, and it's as if it all had been.
        var (_, anew) = Stamped(after with { Stamp = null });
        for (var z = -Reach; z <= Reach; z++)
        for (var x = -Reach; x <= Reach; x++)
            Assert.Equal(TerrainBrush.ReadSample(anew, x, z).HeightDelta, TerrainBrush.ReadSample(level, x, z).HeightDelta, 1);
    }

    [Fact]
    public void SculptingAndPaintingOnARoad_StayWhenItIsReshaped()
    {
        var (world, level) = Stamped(EastWest(), NorthSouth());
        Sculpt(level, 15, 0, 1f);
        Sculpt(level, 0, 0, 0.5f); // on the crossing, over both
        var brush = new TerrainBrush();
        brush.BeginStroke("Paint", 0f);
        brush.PaintSample(level, 20, 1, SurfaceMaterialTable.BuiltInGrass, 1f);
        brush.EndStroke(level);
        var painted = TerrainBrush.ReadSample(level, 20, 1).Surface;

        Change(world, level, "A", a => a with { Points = EastWest(y: 4f).Points, Width = 8f });
        Assert.Equal(5f, world.EvalHeight(15f, 0f), 3);
        Assert.Equal(4f, world.EvalHeight(16f, 0f), 3);
        Assert.Equal(4.5f, world.EvalHeight(0f, 0f), 3);
        Assert.Equal(painted, TerrainBrush.ReadSample(level, 20, 1).Surface);

        // Away and back again: nothing is lost on the way.
        Change(world, level, "A", a => a with { Points = EastWest(z: 30f, y: 4f).Points });
        Assert.Equal(1f, world.EvalHeight(15f, 0f), 3);
        Change(world, level, "A", a => a, SplineStampPlace.Remove);
        Change(world, level, "B", b => b, SplineStampPlace.Remove);
        Assert.Equal(1f, world.EvalHeight(15f, 0f), 3);
        Assert.Equal(0.5f, world.EvalHeight(0f, 0f), 3);
        Assert.Equal(0f, world.EvalHeight(16f, 0f), 3);
    }

    [Fact]
    public void ADragIsOneUndoStep_AndStartsOverFromWhereItBegan()
    {
        var (world, level) = Stamped(EastWest(), NorthSouth());
        Sculpt(level, 15, 0, 1f);
        var chunks = level.LoadedChunks.ToDictionary(c => c.Coord, c => (c.HeightDelta.ToArray(), c.Surface.ToArray()));
        Assert.NotEmpty(chunks);
        var found = level.Splines.ToArray();
        var undo = new UndoStack();

        for (var z = 0f; z <= 30f; z += 3f)
        {
            Step(30f - z);
            // Grass and trees clear the way as the road comes, and grow back where it was.
            Assert.True(level.IsVegetationExcluded(-12f, 30f - z));
            if (z < 24f) Assert.False(level.IsVegetationExcluded(-12f, 0f));
        }
        undo.EndGesture();
        Assert.Equal(1, undo.Count);
        // Back where it began, the sculpting it passed off and on again is still there.
        Assert.Equal(7f, world.EvalHeight(15f, 0f), 3);

        undo.Undo();
        Assert.Equal(found, level.Splines);
        Assert.Empty(level.Chunks);
        foreach (var (coord, (heights, surfaces)) in chunks)
        {
            Assert.Equal(heights, level.TryGetChunk(coord)!.HeightDelta.ToArray());
            Assert.Equal(surfaces, level.TryGetChunk(coord)!.Surface.ToArray());
        }
        undo.Redo();
        Assert.Equal(7f, world.EvalHeight(15f, 0f), 3);

        void Step(float z)
        {
            if (undo.OpenCommand is SplineChangeCommand open) open.TakeBack();
            var start = level.Splines.Single(s => s.Name == "A");
            var steps = new List<IUndoCommand>();
            SplineLayers.Change(level, start, start with { Points = EastWest(z).Points }, SplineStampPlace.Keep, steps);
            undo.Push(new SplineChangeCommand(start.Id, "Drag", steps, () => { }));
        }
    }

    /// <summary>Elsewhere, grass and trees would be rebuilt at every step of a drag.</summary>
    [Fact]
    public void MovingAClearingOrARiver_ChangesOnlyTheGroundItLeavesAndReaches()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var far = new Vector2i(20, 20);
        var old = new Vector2i(0, 0);
        var reached = new Vector2i(0, 6);
        var river = EastWest(y: 1f) with { Kind = SplineKind.River };
        level.Splines.Add(river);
        level.WaterBodies.Add(new LevelWaterBody { Kind = WaterBodyKind.River, SplineId = river.Id });
        level.NotifyWaterBodiesChanged();
        level.VegetationExclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(new Vector2(10f, 10f), new Vector2(4f, 2f), 0.3f));
        level.NotifyExclusionsChanged();

        AssertLocal(() =>
        {
            level.VegetationExclusions[0] = VegetationExclusion.FromCenterHalfExtentsYaw(new Vector2(10f, 200f), new Vector2(4f, 2f), 0.3f);
            level.NotifyExclusionsChanged();
        });
        AssertLocal(() =>
        {
            level.Splines[0] = river with { Points = EastWest(200f, 1f).Points };
            level.NotifyWaterBodiesChanged();
        });

        void AssertLocal(Action change)
        {
            var before = (Far: level.GetNeighborhoodRevision(far), Old: level.GetNeighborhoodRevision(old), Reached: level.GetNeighborhoodRevision(reached));
            change();
            Assert.Equal(before.Far, level.GetNeighborhoodRevision(far));
            Assert.True(level.GetNeighborhoodRevision(old) > before.Old);
            Assert.True(level.GetNeighborhoodRevision(reached) > before.Reached);
        }
    }

    [Fact]
    public void RiverDepth_CarvesItsChannelAgain()
    {
        var river = EastWest(y: 0f) with { Kind = SplineKind.River, ChannelDepth = 2f };
        var (world, level) = Stamped(river);
        Assert.Equal(-2f, world.EvalHeight(10f, 0f), 3);
        Change(world, level, "A", a => a with { ChannelDepth = 3.5f });
        Assert.Equal(-3.5f, world.EvalHeight(10f, 0f), 3);
    }

    [Fact]
    public void Stamps_SurviveSaving_WithWhatWasEditedUnderAndOnTopOfThem()
    {
        var (_, level) = Stamped(EastWest() with { Kind = SplineKind.River, ChannelDepth = 2.5f }, NorthSouth());
        Sculpt(level, 15, 0, 1f);
        level.TrySetChunkUnder(new Vector2i(-1, -1), Bump(new Vector2i(-1, -1), 2f));
        InFolder(folder =>
        {
            LevelFile.Save(level, folder);
            var loaded = LevelFile.Load(folder);
            Assert.Equal(level.Splines.Select(s => s.Stamp), loaded.Splines.Select(s => s.Stamp));
            Assert.Equal(level.Splines[1].Joins, loaded.Splines[1].Joins);
            // The ground along the splines isn't saved, only what was edited.
            Assert.Equal([new Vector2i(-1, -1)], loaded.Chunks.Select(c => c.Coord));
            Assert.Equal([new Vector2i(0, 0)], loaded.ChunksOnTop.Select(c => c.Coord));
            AssertSameTerrain(level, loaded);

            Change(new World(loaded), loaded, "A", a => a, SplineStampPlace.Remove);
            Change(new World(loaded), loaded, "B", a => a, SplineStampPlace.Remove);
            Assert.Equal(2f, TerrainBrush.ReadSample(loaded, -5, -5).HeightDelta);
            Assert.Equal(1f, TerrainBrush.ReadSample(loaded, 15, 0).HeightDelta, 3);
        });
    }

    private static LevelChunk Bump(Vector2i coord, float by)
    {
        var (heights, surfaces) = LevelChunk.CreateEmptyBuffers();
        Array.Fill(heights, by);
        return new LevelChunk(coord, heights, surfaces, 0);
    }

    private static void InFolder(Action<string> action)
    {
        var folder = Path.Combine(Path.GetTempPath(), "sundex-layers-" + Guid.NewGuid().ToString("N"));
        try
        {
            action(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Levels used to hold the ground with the splines in it, and what each had changed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LevelsFromBefore_LookTheSame_AndTheirStampsStillComeOut(bool firstFormat)
    {
        LevelSpline[] splines = [EastWest() with { Kind = SplineKind.River, ChannelDepth = 2.5f }, NorthSouth()];
        var ground = Bump(new Vector2i(0, 0), 1.5f);

        // As it was saved then: one stamp after the other, each with its samples before and after.
        var now = new Level { Name = "Layers", Generator = LevelGenerator.Flat };
        now.TrySetChunkUnder(ground.Coord, ground);
        var stamps = new List<string>();
        for (var i = 0; i < splines.Length; i++)
        {
            var before = Samples(now);
            now.Splines.Add(splines[i]);
            SplineLayers.Stamp(now, now.Splines[i]);
            stamps.Add(OldStamp(before, Samples(now), i, firstFormat ? splines[i].ChannelDepth : null));
        }
        // On the river. The first format couldn't tell that from the ground.
        if (!firstFormat) Sculpt(now, 15, 0, 1f);
        Sculpt(now, 50, 50, 0.7f); // beside them
        var brush = new TerrainBrush();
        brush.BeginStroke("Paint", 0f);
        brush.PaintSample(now, 1, 20, SurfaceMaterialTable.BuiltInGrass, 1f);
        brush.EndStroke(now);
        InFolder(folder =>
        {
            var old = new Level { Name = "Layers", Generator = LevelGenerator.Flat };
            old.Splines.AddRange(now.Splines.Select(s => s with { Stamp = null }));
            old.LoadChunks(now.LoadedChunks.Select(c => new LevelChunk(c.Coord, c.HeightDelta.ToArray(), c.Surface.ToArray(), 0)));
            var box = VegetationExclusion.FromCenterHalfExtentsYaw(new Vector2(5f, 0f), new Vector2(3f, 3.5f), 0f);
            old.VegetationExclusions.Add(box);
            old.VegetationExclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(new Vector2(50f, 50f), new Vector2(1f), 0f));
            LevelFile.Save(old, folder);
            var manifest = Path.Combine(folder, LevelFile.ManifestFileName);
            var json = JsonNode.Parse(File.ReadAllText(manifest))!;
            for (var i = 0; i < splines.Length; i++)
            {
                json["splines"]![i]!["stamp"] = stamps[i];
                if (firstFormat) json["splines"]![i]!.AsObject().Remove("channelDepth");
            }
            File.WriteAllText(manifest, json.ToJsonString());

            var loaded = LevelFile.Load(folder);
            Assert.Equal(2.5f, loaded.Splines[0].ChannelDepth);
            Assert.Single(loaded.VegetationExclusions); // the one that wasn't a stamp's
            loaded.VegetationExclusions.Clear();
            loaded.NotifyExclusionsChanged();
            AssertSameTerrain(now, loaded);

            var world = new World(loaded);
            Change(world, loaded, "A", a => a, SplineStampPlace.Remove);
            Change(world, loaded, "B", b => b, SplineStampPlace.Remove);
            Assert.Equal(1.5f, world.EvalHeight(10f, 5f), 3);
            Assert.Equal(0f, world.EvalHeight(-10f, 0f), 3);
            Assert.Equal(firstFormat ? 1.5f : 2.5f, world.EvalHeight(15f, 0f), 3);
            Assert.Equal(0.7f, world.EvalHeight(50f, 50f), 3);
        });

        static Dictionary<(int X, int Z), (float Height, uint Surface)> Samples(Level level)
        {
            var samples = new Dictionary<(int X, int Z), (float Height, uint Surface)>();
            for (var z = -Reach; z <= Reach; z++)
            for (var x = -Reach; x <= Reach; x++)
                samples[(x, z)] = TerrainBrush.ReadSample(level, x, z);
            return samples;
        }

        static string OldStamp(Dictionary<(int X, int Z), (float Height, uint Surface)> before,
            Dictionary<(int X, int Z), (float Height, uint Surface)> after, int order, float? depth)
        {
            var changed = after.Where(s => s.Value != before[s.Key]).ToList();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            if (depth is null) writer.Write(-2);
            writer.Write(changed.Count);
            writer.Write(1);
            if (depth is { } d) writer.Write(d);
            else writer.Write(order);
            foreach (var ((x, z), (height, surface)) in changed)
            {
                var (heightBefore, surfaceBefore) = before[(x, z)];
                writer.Write(x);
                writer.Write(z);
                if (depth is null) writer.Write(heightBefore);
                writer.Write(depth is null ? height : height - heightBefore);
                writer.Write(surfaceBefore);
                writer.Write(surface);
            }
            foreach (var value in (float[])[5f, 0f, 3f, 3.5f, 1f, 0f, 0f, 0f]) writer.Write(value);
            return Convert.ToBase64String(stream.ToArray());
        }
    }

    /// <summary>Where there are more than are kept at once, the ground near the camera is there and what's far away goes.</summary>
    [Fact]
    public void ManyRoads_AreGradedOnlyAroundTheCamera_AndLookTheSameWhenItComesBack()
    {
        var level = new Level { Name = "Many", Generator = LevelGenerator.Flat };
        var world = new World(level);
        for (var i = 0; i < 40; i++)
            level.Splines.Add(Road($"R{i}", SurfaceMaterialTable.BuiltInStone, new(-4000f, 5f, i * 200f - 4000f), new(4000f, 5f, i * 200f - 4000f)) with { Stamp = i });
        level.ComposeAround(Vector2.Zero);
        var here = level.TryGetLoadedChunk(new Vector2i(0, 0));
        Assert.Equal(5f, here!.GetHeightDelta(3, 0));
        Assert.Null(level.TryGetLoadedChunk(new Vector2i(120, 0)));
        // Asked for, it's there anyway.
        Assert.Equal(5f, world.EvalHeight(3900f, 0f), 3);
        var revision = level.GetNeighborhoodRevision(new Vector2i(0, 0));

        ComposeAt(new Vector2(3500f, 0f));
        Assert.Null(level.TryGetLoadedChunk(new Vector2i(0, 0)));
        Assert.NotNull(level.TryGetLoadedChunk(new Vector2i(110, 0)));
        ComposeAt(Vector2.Zero);
        Assert.Equal(here.HeightDelta.ToArray(), level.TryGetLoadedChunk(new Vector2i(0, 0))!.HeightDelta.ToArray());
        // Nothing that was grown on it has to be grown again.
        Assert.Equal(revision, level.GetNeighborhoodRevision(new Vector2i(0, 0)));
        Assert.Equal(0, level.ChunkCount);

        void ComposeAt(Vector2 at)
        {
            Assert.True(SpinWait.SpinUntil(() =>
            {
                level.ComposeAround(at);
                return level.ComposedAround == at;
            }, TimeSpan.FromSeconds(20)));
        }
    }

    [Fact]
    public void DeletingARoadsMaterial_LeavesNoTraceOfIt()
    {
        var level = new Level { Name = "Material", Generator = LevelGenerator.Flat };
        var world = new World(level);
        var custom = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobble");
        level.Materials.Set(custom);
        level.Splines.Add(EastWest() with { MaterialId = custom.Id });
        SplineLayers.Stamp(level, level.Splines[0]);

        level.RemapMaterialInChunks(custom.Id, SurfaceMaterialTable.BuiltInDirt);
        SplineLayers.RemapMaterial(level, custom.Id, SurfaceMaterialTable.BuiltInDirt, []);
        level.Materials.RemoveCustom(custom.Id);

        Assert.Equal(SurfaceMaterialTable.BuiltInDirt, level.Splines[0].MaterialId);
        Change(world, level, "A", a => a with { Points = EastWest(z: 20f).Points });
        AssertSameTerrain(Stamped(EastWest(z: 20f) with { MaterialId = SurfaceMaterialTable.BuiltInDirt }).Level, level);
    }

    [Fact]
    public void Baking_KeepsStampsMovable()
    {
        var bounds = new LevelBounds(new Vector2i(-2, -2), new Vector2i(2, 2));
        var level = new Level { Name = "Bake", Generator = LevelGenerator.Forest, Bounds = bounds };
        var world = new World(level);
        var ground = world.EvalHeight(15f, 0f);
        level.Splines.Add(EastWest(y: ground + 5f));
        SplineLayers.Stamp(level, level.Splines[0]);

        var baked = Level.BakeFixedToFlat(world, bounds);
        baked.Splines.AddRange(level.Splines);
        baked.SyncSplines();
        var bakedWorld = new World(baked);
        Assert.Equal(ground + 5f, bakedWorld.EvalHeight(15f, 0f), 3);

        Change(bakedWorld, baked, "A", a => a with { Points = EastWest(z: 30f, y: ground).Points });
        Assert.Equal(ground, bakedWorld.EvalHeight(15f, 0f), 2);
        Assert.Equal(ground, bakedWorld.EvalHeight(15f, 30f), 3);
        var natural = Level.BakeFixedToFlat(new World(new Level { Generator = LevelGenerator.Forest }), bounds);
        Assert.Equal(TerrainBrush.ReadSample(natural, 15, 0).Surface, TerrainBrush.ReadSample(baked, 15, 0).Surface);
    }

    [Fact]
    public void Props_FollowTheirSpline_AndScatteringAgainReplacesTheirRow()
    {
        var (world, level) = Stamped(EastWest());
        var road = level.Splines[0] with { ScatterSpacing = 10f, ScatterOffset = new Vector3(5f, 0f, 0f) };
        Apply(SplineTool.Scatter(world, road, "Assets/post.snx.mesh", level.Objects));
        Assert.Equal(9, level.Objects.Count);
        level.Objects[2] = level.Objects[2] with { Scale = new Vector3(2f) };
        var ids = level.Objects.ConvertAll(o => o.Id);

        // Moved and half as long: the first five move along, each on the ground, and the rest go.
        road = road with { Points = Road("A", 0, new(-40f, 6f, 20f), new(0f, 6f, 20f)).Points };
        Apply(SplineTool.FollowSpline(world, road, level.Objects));
        Assert.Equal(ids[..5], level.Objects.ConvertAll(o => o.Id));
        Assert.Equal(new Vector3(2f), level.Objects[2].Scale);
        Assert.All(level.Objects, o => Assert.Equal(world.HeightAt(o.Position.X, o.Position.Z), o.Position.Y));
        Assert.All(level.Objects, o => Assert.Equal(5f, MathF.Abs(o.Position.Z - 20f), 3));
        Assert.Empty(SplineTool.FollowSpline(world, road, level.Objects));

        // Longer again: new ones fill the rest.
        road = road with { Points = EastWest(20f).Points };
        Apply(SplineTool.FollowSpline(world, road, level.Objects));
        Assert.Equal(9, level.Objects.Count);

        // The same side again is the same row; the other side is another one, and so is another model.
        Apply(SplineTool.Scatter(world, road with { ScatterSpacing = 20f, ScatterOffset = new Vector3(6f, 0f, 0f) }, "Assets/post.snx.mesh", level.Objects));
        Assert.Equal(5, level.Objects.Count);
        Apply(SplineTool.Scatter(world, road with { ScatterSpacing = 20f, ScatterOffset = new Vector3(-6f, 0f, 0f) }, "Assets/post.snx.mesh", level.Objects));
        Assert.Equal(10, level.Objects.Count);
        Apply(SplineTool.Scatter(world, road with { ScatterSpacing = 40f, ScatterOffset = new Vector3(6f, 0f, 0f) }, "Assets/lamp.snx.mesh", level.Objects));
        Assert.Equal(13, level.Objects.Count);
        Assert.Equal(3, level.Objects.Select(o => o.SplineLink!.SetId).Distinct().Count());

        void Apply(List<(LevelObject? Before, LevelObject? After)> plan)
        {
            foreach (var (before, after) in plan)
            {
                if (before is null) level.Objects.Add(after!);
                else if (after is null) level.Objects.RemoveAll(o => o.Id == before.Id);
                else level.Objects[level.Objects.FindIndex(o => o.Id == before.Id)] = after;
            }
        }
    }

    [Fact]
    public void PropLinks_SurviveSaving_AndALinkToAMissingSplineIsDropped()
    {
        var (_, level) = Stamped(EastWest());
        var link = new SplinePropLink(level.Splines[0].Id, Guid.NewGuid(), 7.5f, new Vector3(-2f, 0.5f, 1f), false);
        level.Objects.Add(new LevelObject { Name = "Kept", SplineLink = link });
        level.Objects.Add(new LevelObject { Name = "Loose", SplineLink = link with { SplineId = Guid.NewGuid() } });
        var folder = Path.Combine(Path.GetTempPath(), "sundex-links-" + Guid.NewGuid().ToString("N"));
        try
        {
            LevelFile.Save(level, folder);
            var loaded = LevelFile.Load(folder);
            Assert.Equal(link, loaded.Objects[0].SplineLink);
            Assert.Null(loaded.Objects[1].SplineLink);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void SculptingOverStampedRoadOrRiver_UpdatesControlPointsRegradesCorridorAndUnstampsCleanly()
    {
        // 1. 3-point stamped road on flat ground (Y = 0), sculpted up over its middle control point (0, 0).
        var road = Road("HillRoad", SurfaceMaterialTable.BuiltInStone, new(-40f, 0f, 0f), new(0f, 0f, 0f), new(40f, 0f, 0f));
        var (world, level) = Stamped(road);

        var brush = new TerrainBrush();
        brush.BeginStroke("Raise", 0f);
        var originals = new Dictionary<Guid, LevelSpline>();
        for (var dab = 0; dab < 5; dab++)
        {
            var touched = SplineLayers.SculptUnderStamps(
                brush, world, level,
                new Vector2(-10f, -10f), new Vector2(10f, 10f),
                () => brush.ApplySculpt(world, level, Vector2.Zero, 10f, 1f, SculptMode.Raise, 0.05f),
                originals);
            Assert.Contains(road.Id, touched);
            brush.FlushFrame(level);
        }
        var chunkCmd = brush.EndStroke(level);
        Assert.NotNull(chunkCmd);

        var updatedRoad = level.Splines[0];
        var raisedY = updatedRoad.Points[1].Position.Y;
        Assert.True(raisedY > 1.0f, $"Expected middle control point to rise with sculpt, got Y={raisedY:F3}");
        Assert.Equal(0f, updatedRoad.Points[0].Position.Y, 3);
        Assert.Equal(0f, updatedRoad.Points[2].Position.Y, 3);
        // Road cross-section at X=0 stays flat across its half-width (-2..+2 m) at the new control point height.
        Assert.Equal(raisedY, world.EvalHeight(0f, 0f), 2);
        Assert.Equal(raisedY, world.EvalHeight(0f, 2f), 2);
        Assert.Equal(raisedY, world.EvalHeight(0f, -2f), 2);

        // Unstamping removes the road cleanly and leaves the sculpted hill underneath (not doubled!).
        Change(world, level, "HillRoad", s => s, SplineStampPlace.Remove);
        Assert.Equal(raisedY, world.EvalHeight(0f, 0f), 2);
        Assert.Equal(0f, world.EvalHeight(-20f, 0f), 2);

        // 2. Stamped river (ChannelDepth = 2) sculpted up over its middle control point keeps its 2 m channel carved cleanly.
        var river = Road("ValleyRiver", SurfaceMaterialTable.BuiltInDirt, new(-40f, 4f, 0f), new(0f, 4f, 0f), new(40f, 4f, 0f)) with
        {
            Kind = SplineKind.River,
            ChannelDepth = 2f
        };
        var (rWorld, rLevel) = Stamped(river);
        Assert.Equal(2f, rWorld.EvalHeight(0f, 0f), 2);

        var rBrush = new TerrainBrush();
        rBrush.BeginStroke("Raise river", 2f);
        SplineLayers.SculptUnderStamps(
            rBrush, rWorld, rLevel,
            new Vector2(-10f, -10f), new Vector2(10f, 10f),
            () => rBrush.ApplySculpt(rWorld, rLevel, Vector2.Zero, 10f, 1f, SculptMode.Raise, 0.05f));
        rBrush.EndStroke(rLevel);

        var riverY = rLevel.Splines[0].Points[1].Position.Y;
        Assert.True(riverY > 4.2f, $"Expected river node Y to rise above 4, got {riverY:F3}");
        Assert.Equal(riverY - 2f, rWorld.EvalHeight(0f, 0f), 2);

        // 3. Lowering over a stamped road lowers both the control point and corridor (no floating preview/spline).
        var lBrush = new TerrainBrush();
        lBrush.BeginStroke("Lower", 0f);
        var lowerOriginals = new Dictionary<Guid, LevelSpline>();
        SplineLayers.SculptUnderStamps(
            lBrush, rWorld, rLevel,
            new Vector2(-10f, -10f), new Vector2(10f, 10f),
            () => lBrush.ApplySculpt(rWorld, rLevel, Vector2.Zero, 10f, 1f, SculptMode.Lower, 0.05f),
            lowerOriginals);
        lBrush.EndStroke(rLevel);
        Assert.True(rLevel.Splines[0].Points[1].Position.Y < riverY - 0.1f);
        Assert.Equal(rLevel.Splines[0].Points[1].Position.Y - 2f, rWorld.EvalHeight(0f, 0f), 2);
    }

    /// <summary>Passing over the parts of a long spline that are far away finds the same place as looking at all of it.</summary>
    [Fact]
    public void SplineLines_FindTheSamePlaceAsLookingEverywhere()
    {
        var random = new Random(7);
        foreach (var closed in (ReadOnlySpan<bool>)[false, true])
        foreach (var count in (ReadOnlySpan<int>)[2, 3, 40])
        {
            var points = new LevelSplinePoint[count];
            for (var i = 0; i < count; i++) points[i] = new LevelSplinePoint(new Vector3(i * 30f + random.NextSingle() * 40f, random.NextSingle() * 10f, random.NextSingle() * 60f));
            var spline = new LevelSpline { Points = points, Closed = closed };
            var line = LevelSplineMath.SamplePolyline(spline, 16);
            var quick = new SplineLine(spline, 16);
            for (var i = 0; i < 300; i++)
            {
                var at = new Vector2(random.NextSingle() * count * 35f - 20f, random.NextSingle() * 120f - 30f);
                Assert.True(LevelSplineMath.ClosestPointXZ(line, spline, at, out var distance, out var height, out _, out var segment, out var part));
                Assert.True(quick.Closest(at, out var quickDistance, out var quickHeight, out var quickSegment, out var quickPart));
                Assert.Equal((distance, height, segment, part), (quickDistance, quickHeight, quickSegment, quickPart));
            }
        }
    }
}
