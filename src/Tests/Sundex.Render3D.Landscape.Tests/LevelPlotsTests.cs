using OpenTK.Mathematics;
using Sundex.Import;
using Sundex.Render3D.Landscape.Levels;
using Xunit;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelPlotsTests
{
    private static readonly Vector2[] House = [new(-5f, -4f), new(5f, -4f), new(5f, 4f), new(-5f, 4f)];

    private static LevelPlots Houses(params Vector2[] places) => LevelPlots.Create(
        [.. places.Select(at => new LevelPlots.Plot(Array.ConvertAll(House, p => p + at), SurfaceMaterialTable.BuiltInDirt))]);

    private static byte MaterialAt(Level level, int x, int z)
    {
        var chunk = level.TryGetChunk(new Vector2i(LevelChunk.FloorDiv32(x), LevelChunk.FloorDiv32(z)));
        var (material, _, _, cover) = LevelChunk.UnpackSurface(chunk?.Surface[(LevelChunk.Mod32(z) << 5) | LevelChunk.Mod32(x)] ?? 0u);
        return cover > 200 ? material : byte.MaxValue;
    }

    [Fact]
    public void HousesHaveAFloorWithoutPlants()
    {
        // On the corner of four chunks, so that each has a part of it.
        var level = new Level { Plots = Houses(Vector2.Zero, new Vector2(-4000f, 9000f)) };
        foreach (var at in new Vector2i[] { new(0, 0), new(-4, -3), new(4, 3), new(-4000, 9000) })
        {
            Assert.Equal(SurfaceMaterialTable.BuiltInDirt, MaterialAt(level, at.X, at.Y));
            Assert.True(level.IsVegetationExcluded(at.X, at.Y));
        }
        Assert.True(level.IsVegetationExcluded(6.5f, 0f));
        Assert.False(level.IsVegetationExcluded(8.5f, 0f));
        Assert.Equal(byte.MaxValue, MaterialAt(level, 12, 0));
        Assert.Equal(0, level.ChunkCount);
        Assert.Equal(new World(new Level()).EvalHeight(2f, 1f), new World(level).EvalHeight(2f, 1f));

        level.Plots = null;
        Assert.Equal(byte.MaxValue, MaterialAt(level, 0, 0));
        Assert.False(level.IsVegetationExcluded(0f, 0f));
    }

    [Fact]
    public void RoadsAndPaintGoOverFloors()
    {
        var level = new Level { Plots = Houses(Vector2.Zero) };
        level.Splines.Add(new LevelSpline
        {
            Kind = SplineKind.Trail, Width = 2f, BlendWidth = 0.5f, MaterialId = SurfaceMaterialTable.BuiltInStone, Stamp = 0,
            Points = [new(new Vector3(-30f, 0f, 0f)), new(new Vector3(30f, 0f, 0f))]
        });
        level.SyncSplines();
        Assert.Equal(SurfaceMaterialTable.BuiltInStone, MaterialAt(level, 2, 0));
        Assert.Equal(SurfaceMaterialTable.BuiltInDirt, MaterialAt(level, 2, 3));

        var (heights, surfaces) = level.TryGetChunk(Vector2i.Zero)!.CloneBuffers();
        surfaces[(3 << 5) | 2] = LevelChunk.PackSurface(SurfaceMaterialTable.BuiltInGrass, SurfaceMaterialTable.BuiltInGrass, 0, 255);
        Assert.True(level.TrySetChunk(Vector2i.Zero, new LevelChunk(Vector2i.Zero, heights, surfaces, 0)));
        Assert.Equal(SurfaceMaterialTable.BuiltInGrass, MaterialAt(level, 2, 3));
        Assert.Equal(SurfaceMaterialTable.BuiltInDirt, MaterialAt(level, 3, 3));
        Assert.Equal(0, level.ChunkCount);
    }

    [Fact]
    public void PlotsAreSavedAndRemoved()
    {
        var folder = Directory.CreateTempSubdirectory("sundex-plots-").FullName;
        try
        {
            var level = new Level { Plots = Houses(new Vector2(20_000.04f, -20_000f), new Vector2(3f, 7f)) };
            LevelFile.Save(level, folder);
            var loaded = LevelFile.Load(folder);
            Assert.True(LevelPlots.Same(level.Plots, loaded.Plots));
            Assert.Equal(level.Plots!.All[0].Outline.ToArray(), loaded.Plots!.All[0].Outline.ToArray());
            Assert.Equal(SurfaceMaterialTable.BuiltInDirt, MaterialAt(loaded, 3, 7));

            loaded.Plots = null;
            LevelFile.Save(loaded, folder);
            Assert.Null(LevelFile.Load(folder).Plots);
            Assert.False(File.Exists(Path.Combine(folder, LevelFile.PlotsFileName)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void BakingAndExportingKeepPlots()
    {
        var baked = Level.BakeFixedToFlat(new World(new Level { Plots = Houses(new Vector2(8f, 9f)) }), new LevelBounds(new Vector2i(-1), new Vector2i(1)));
        Assert.Equal(SurfaceMaterialTable.BuiltInDirt, MaterialAt(baked, 8, 9));
        Assert.True(baked.IsVegetationExcluded(8f, 9f));

        var folder = Directory.CreateTempSubdirectory("sundex-plots-").FullName;
        try
        {
            var source = Path.Combine(folder, "level");
            LevelFile.Save(baked, source);
            var archive = Path.Combine(folder, "level" + LevelFile.BundleExtension);
            LevelExporter.Export(baked, source, archive, new LevelExportOptions { PackSingleArchive = true });
            var loaded = LevelFile.Load(archive);
            Assert.True(LevelPlots.Same(baked.Plots, loaded.Plots));
            Assert.Equal(SurfaceMaterialTable.BuiltInDirt, MaterialAt(loaded, 8, 9));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void DamagedFilesAreRefused()
    {
        var file = Houses(Vector2.Zero, new Vector2(50f, 0f)).Encode();
        Assert.Throws<InvalidDataException>(() => LevelPlots.Decode(file[..8]));
        Assert.Throws<InvalidDataException>(() => LevelPlots.Decode(file[..^6]));
        var more = file.ToArray();
        more[8] = 200; // says it has more plots than it does
        Assert.Throws<InvalidDataException>(() => LevelPlots.Decode(more));
        more[11] = 0x7F;
        Assert.Throws<InvalidDataException>(() => LevelPlots.Decode(more));
    }

    [Fact]
    public void ImportedHousesStandClearOfTheForest()
    {
        // All forest, 1.5 km across.
        const int side = 51;
        var cover = new byte[side * side * GroundGrid.CoverCells * GroundGrid.CoverCells];
        Array.Fill(cover, (byte)10);
        var ground = new GroundGrid(new float[side * side], cover, side, new Vector2(-(side - 1) * GroundGrid.Spacing * 0.5f));
        var plots = BuildingMaker.Make([new MapOutline(new Dictionary<string, string> { ["building"] = "house" }, [.. House], [])], [], [], ground);
        var real = ground.Build();

        Assert.Equal(1, plots.All.Length);
        foreach (var corner in House) Assert.True(real.ForestAt(corner.X, corner.Y) < 0.3f, $"{corner} {real.ForestAt(corner.X, corner.Y)}");
        Assert.Equal(1f, real.ForestAt(25f, 0f));
    }
}
