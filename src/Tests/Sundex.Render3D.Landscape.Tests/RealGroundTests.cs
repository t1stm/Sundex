using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class RealGroundTests
{
    private const int Side = 120;
    private const float Spacing = 30f;

    /// <summary>A 3.6 km square of hills between 1200 and 1800 m whose east half is forest.</summary>
    internal static RealGround Mountain(Vector2 origin)
    {
        var heights = new float[Side * Side];
        const int cells = Side * RealGround.ForestCells;
        var forest = new byte[cells * cells];
        for (var i = 0; i < forest.Length; i++) forest[i] = (byte)(i % cells >= cells / 2 ? 1 : 0);
        for (var z = 0; z < Side; z++)
        for (var x = 0; x < Side; x++)
            heights[z * Side + x] = HeightOf(x, z);
        return RealGround.Create(heights, forest, Side, Side, origin, Spacing, margin: 1500f);
    }

    private static float HeightOf(int x, int z) => 1500f + 300f * MathF.Sin(x * 0.07f) * MathF.Cos(z * 0.09f) + 10f * MathF.Sin(x * 0.6f + z * 0.4f);

    [Fact]
    public void HeightAt_GoesThroughTheMeasuredHeights()
    {
        var ground = Mountain(new Vector2(-1800f));
        for (var z = 0; z < Side; z += 7)
        for (var x = 0; x < Side; x += 7)
            Assert.Equal(HeightOf(x, z), ground.HeightAt(-1800f + x * Spacing, -1800f + z * Spacing, out _), 0.1f);
    }

    [Fact]
    public void Ground_HasNoStepsFromTheMiddleToTheGeneratedGroundAround()
    {
        var level = new Level { Ground = Mountain(new Vector2(-1800f)), TreeLine = 1900f };
        var world = new World(level);
        var range = level.Ground.HeightRange;
        foreach (var direction in new[] { new Vector2(1f, 0f), new Vector2(0f, -1f), new Vector2(-0.8f, 0.6f) })
        {
            var last = world.EvalHeight(0f, 0f);
            for (var d = 1f; d < 4500f; d += 1f)
            {
                var h = world.EvalHeight(direction.X * d, direction.Y * d);
                Assert.True(MathF.Abs(h - last) < 3f, $"{h - last} m step {d} m out");
                Assert.InRange(h, range.Min, range.Max);
                last = h;
            }
        }
        var bare = new World(new Level());
        Assert.Equal(bare.EvalHeight(9000f, 200f) + level.Ground.Lift, world.EvalHeight(9000f, 200f), 0.001f);
    }

    [Fact]
    public void Forest_StandsWhereItWasMeasured()
    {
        // A tree line below all of it: what's measured counts, not what the generator would do.
        var world = new World(new Level { Ground = Mountain(new Vector2(-1800f)), TreeLine = 500f });
        float west = 0f, east = 0f;
        for (var z = -1500f; z <= 1500f; z += 50f)
        for (var d = 30f; d <= 1500f; d += 50f)
        {
            west = MathF.Max(west, world.VistaSurfaceAt(-d, z, VistaFeatures.ForestEdges).W);
            east += world.VistaSurfaceAt(d, z, VistaFeatures.ForestEdges).W;
        }
        Assert.True(west < 0.01f, $"{west} forest where there is none");
        Assert.True(east / (61 * 30) > 0.97f, $"only {east / (61 * 30)} forest where it's full");
    }

    [Fact]
    public void SaveAndLoad_KeepTheGroundAndTheLines()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-ground-" + Guid.NewGuid().ToString("N"));
        try
        {
            var level = new Level { Ground = Mountain(new Vector2(100f, -50f)), TreeLine = 1900f, SnowLine = 2300f };
            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);
            Assert.True(RealGround.Same(level.Ground, loaded.Ground));
            Assert.Equal((1900f, 2300f), (loaded.TreeLine, loaded.SnowLine));

            var bundle = Path.Combine(dir, "packed" + LevelFile.BundleExtension);
            LevelExporter.Export(loaded, dir, bundle, new LevelExportOptions { PackSingleArchive = true });
            Assert.True(RealGround.Same(level.Ground, LevelFile.Load(bundle).Ground));

            var path = Path.Combine(dir, LevelFile.GroundFileName);
            var file = File.ReadAllBytes(path);
            File.WriteAllBytes(path, file[..(file.Length / 2)]);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));
            File.WriteAllBytes(path, new byte[100]);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));

            level.Ground = null;
            LevelFile.Save(level, dir);
            Assert.False(File.Exists(path));
            Assert.Null(LevelFile.Load(dir).Ground);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
