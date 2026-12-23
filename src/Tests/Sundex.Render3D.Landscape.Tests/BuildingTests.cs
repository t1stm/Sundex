using System.Buffers.Binary;
using System.IO.Compression;
using OpenTK.Mathematics;
using Sundex.Import;
using Sundex.Render3D.Landscape.Buildings;
using Sundex.Render3D.Landscape.Levels;
using Xunit;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class BuildingTests
{
    private static readonly Vector2[] House = [new(-5f, -4f), new(5f, -4f), new(5f, 4f), new(-5f, 4f)];
    private static readonly Vector2[] Angled = [new(0f, 0f), new(30f, 0f), new(30f, 10f), new(10f, 10f), new(10f, 40f), new(0f, 40f)];

    private static LevelPlots.Plot At(Vector2[] outline, Vector2 at, float height) => new(Array.ConvertAll(outline, p => p + at), SurfaceMaterialTable.BuiltInDirt, height);

    private static MapOutline Mapped(Vector2[] outline, Vector2 at, params (string, string)[] tags)
    {
        var all = new Dictionary<string, string> { ["building"] = "yes" };
        foreach (var (name, value) in tags) all[name] = value;
        return new MapOutline(all, [.. Array.ConvertAll(outline, p => p + at)], []);
    }

    private static GroundGrid FlatGround()
    {
        const int side = 101;
        return new GroundGrid(new float[side * side], new byte[side * side * GroundGrid.CoverCells * GroundGrid.CoverCells], side,
            new Vector2(-(side - 1) * GroundGrid.Spacing * 0.5f));
    }

    private static float VolumeOf(List<RtVertex> vertices, List<uint> indices, Vector3 from)
    {
        var volume = 0f;
        for (var i = 0; i < indices.Count; i += 3)
        {
            var (a, b, c) = (vertices[(int)indices[i]].Position - from, vertices[(int)indices[i + 1]].Position - from, vertices[(int)indices[i + 2]].Position - from);
            volume += Vector3.Dot(a, Vector3.Cross(b, c)) / 6f;
        }
        return volume;
    }

    [Fact]
    public void BlocksFaceOutwardsAndFillTheirOutline()
    {
        var world = new World(new Level { Generator = LevelGenerator.Flat });
        var courtyard = Lines.CutOut([new(-20f, -20f), new(20f, -20f), new(20f, 20f), new(-20f, 20f)], [[new(-5f, -5f), new(5f, -5f), new(5f, 5f), new(-5f, 5f)], [new(-15f, 8f), new(-12f, 8f), new(-12f, 12f)]]);
        foreach (var (outline, area) in new[] { (House, 80f), (Angled, 600f), (courtyard.ToArray(), 1600f - 100f - 6f) })
        foreach (var turned in new[] { false, true })
        {
            var points = (Vector2[])outline.Clone();
            if (turned) Array.Reverse(points);
            var (vertices, indices) = (new List<RtVertex>(), new List<uint>());
            BuildingMesh.Add(world, At(points, new Vector2(300f, -200f), 9f), vertices, indices);
            // From the middle of the missing floor, everything that faces outwards adds to the volume.
            var (bottom, top) = BuildingMesh.Stand(world, At(points, new Vector2(300f, -200f), 9f));
            Assert.Equal(9f, top);
            Assert.True(bottom < -1f);
            Assert.Equal(area * (top - bottom), VolumeOf(vertices, indices, new Vector3(300f, bottom, -200f)), 0.5f);

            var (_, half, _) = BuildingMesh.BoxOf(points);
            Assert.Equal(area, half.X * half.Y * 4f, 0.5f);
        }
    }

    [Fact]
    public void HeightsAreSavedAndOldFilesHaveNone()
    {
        var plots = LevelPlots.Create([At(House, Vector2.Zero, 12.34f), At(House, new Vector2(500f, 0f), 0f), At(Angled, new Vector2(-900f, 20_000f), 100f)]);
        var loaded = LevelPlots.Decode(plots.Encode());
        Assert.Equal([12.3f, 0f, 100f], loaded.All.ToArray().Select(p => p.Height), (a, b) => MathF.Abs(a - b) < 1e-3f);
        Assert.True(loaded.HasBuildings);
        Assert.False(LevelPlots.Create([At(House, Vector2.Zero, 0f)]).HasBuildings);
        Assert.Throws<ArgumentException>(() => LevelPlots.Create([At(House, Vector2.Zero, float.NaN)]));

        // The first version of the file: a header, then the material, the number of points and the steps between them.
        using var old = new MemoryStream();
        var header = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x54_4F_4C_50);
        header[4] = header[8] = 1;
        old.Write(header);
        using (var packed = new BrotliStream(old, CompressionLevel.Fastest, leaveOpen: true)) packed.Write([2, 3, 20, 20, 20, 0, 0, 20]);
        var plot = LevelPlots.Decode(old.ToArray()).All[0];
        Assert.Equal((2, 0f, 3), (plot.MaterialId, plot.Height, plot.Outline.Length));
        Assert.Equal(new Vector2(2f, 2f), plot.Outline.Span[2]);
    }

    [Fact]
    public void BuildingsAreFoundByTheirWalls()
    {
        // Its middle is two squares away from its end.
        Vector2[] hall = [new(-300f, -10f), new(300f, -10f), new(300f, 10f), new(-300f, 10f)];
        var plots = LevelPlots.Create([At(hall, Vector2.Zero, 8f), At(House, new Vector2(290f, 40f), 0f), At(House, new Vector2(290f, 60f), 5f)]);
        var found = new List<int>();
        plots.FindBuildings(new Vector2(280f, 0f), new Vector2(295f, 45f), found);
        Assert.Equal([0], found);
        found.Clear();
        plots.FindBuildings(new Vector2(280f, 0f), new Vector2(295f, 58f), found);
        Assert.Equal([0, 2], found.Order());
    }

    [Fact]
    public void BlocksCollide()
    {
        var level = new Level { Generator = LevelGenerator.Flat, Plots = LevelPlots.Create([At(House, Vector2.Zero, 9f)]) };
        using var physics = new LevelPhysics(new World(level), path => path);
        physics.Update(1f / 60f, [new Vector3(20f, 1f, 0f)]);
        Assert.True(physics.Physics.CastRay(new Vector3d(20.0, 5.0, 0.0), new Vector3(-40f, 0f, 0f), out var hit));
        Assert.Equal(5f, (float)hit.Point.X, 0.01f);
        level.Plots = null;
        physics.Update(1f / 60f, [new Vector3(20f, 1f, 0f)]);
        Assert.False(physics.Physics.CastRay(new Vector3d(20.0, 5.0, 0.0), new Vector3(-40f, 0f, 0f), out _));
    }

    [Fact]
    public void HeightsComeFromTheMapThenNeighboursThenEstimates()
    {
        Vector2 far = new(1500f, 0f), alone = new(-1500f, 0f);
        List<MapOutline> houses =
        [
            Mapped(House, Vector2.Zero, ("height", "12.5 m"), ("building:levels", "9")),
            Mapped(House, new Vector2(30f, 0f), ("building:levels", "5;6")),
            Mapped(House, new Vector2(60f, 0f), ("building:levels", "2")),
            Mapped(House, new Vector2(90f, 0f)),
            Mapped(House, new Vector2(120f, 0f), ("building", "garage")),
            Mapped(House, new Vector2(150f, 0f), ("building", "roof"), ("height", "6")),
            Mapped(Angled, new Vector2(200f, 0f)),
            Mapped(House, far),
            Mapped(House, alone)
        ];
        List<KnownBuilding> known = [new([.. Array.ConvertAll(House, p => p + far + new Vector2(1f, 0f))], 21f, true)];
        var plots = BuildingMaker.Make(houses, known, [], FlatGround());
        float[] expected = [12.5f, 16f, 7f, 12.5f, 3f, 0f, 7f, 21f, 7f];
        Assert.Equal(expected, plots.All.ToArray().Select(p => p.Height), (a, b) => MathF.Abs(a - b) < 0.05f);
    }

    [Fact]
    public void MissingBuildingsKeepOffWaysAndOtherBuildings()
    {
        KnownBuilding At(float x, bool isFromOsm = false) => new([.. Array.ConvertAll(House, p => p + new Vector2(x, 0f))], 5f, isFromOsm);
        var road = new MapWay(new Dictionary<string, string> { ["highway"] = "residential" }, [new(100f, -50f), new(100f, 50f)]);
        var plots = BuildingMaker.Make([Mapped(House, Vector2.Zero)], [At(3f), At(40f), At(96f), At(160f, isFromOsm: true)], [road], FlatGround());
        Assert.Equal([-5f, 35f], plots.All.ToArray().Select(p => p.Outline.Span[0].X));
    }
}
