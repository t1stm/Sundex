using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Water;
using Xunit;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Water of levels with thousands of lakes and rivers.</summary>
public sealed class WaterStreamingTests
{
    private static readonly Vector2[] Bean = [new(-900f, -300f), new(0f, -500f), new(1000f, -200f), new(300f, 0f), new(900f, 420f), new(-700f, 350f)];

    private static Level Lakes(int rivers)
    {
        var level = new Level { Name = "Water", Generator = LevelGenerator.Flat };
        level.WaterBodies.Add(new LevelWaterBody { Name = "Bean", Elevation = 3f, Center = new Vector2(100f, 50f), Polygon = Bean });
        level.WaterBodies.Add(new LevelWaterBody { Name = "Pond", Elevation = 5f, Center = new Vector2(-1500f, 0f), HalfExtents = new Vector2(20f, 30f) });
        for (var i = 0; i < rivers; i++)
        {
            var z = i * 90f - rivers * 45f;
            var spline = new LevelSpline
            {
                Name = $"R{i}", Kind = SplineKind.River, Width = 6f,
                Points = [new(new Vector3(-3000f, 8f, z)), new(new Vector3(0f, 6f, z + 40f)), new(new Vector3(3000f, 2f, z))]
            };
            level.Splines.Add(spline);
            level.WaterBodies.Add(new LevelWaterBody { Name = $"R{i}", Kind = WaterBodyKind.River, SplineId = spline.Id, Elevation = 0f, FlowSpeed = 1f });
        }
        level.NotifyWaterBodiesChanged();
        return level;
    }

    // What level_data.slang does.
    private static float? SampleGrid(WaterGpuGrid grid, Vector2 at)
    {
        float? best = null;
        var cell = (at - grid.Origin) / grid.CellSize;
        var (x, z) = ((int)MathF.Floor(cell.X), (int)MathF.Floor(cell.Y));
        if (x < 0 || z < 0 || x >= grid.Side || z >= grid.Side) return null;
        var lists = grid.Side * grid.Side + 1;
        for (var i = grid.Words[z * grid.Side + x]; i < grid.Words[z * grid.Side + x + 1]; i++)
        {
            var w = grid.BoxesAt + 8 * (int)grid.Words[lists + i];
            var box = new Func<int, float>(n => BitConverter.UInt32BitsToSingle(grid.Words[w + n]));
            var o = at - new Vector2(box(0), box(1));
            if (MathF.Abs(o.X * box(4) + o.Y * box(5)) > box(2) || MathF.Abs(o.Y * box(4) - o.X * box(5)) > box(3)) continue;
            best = MathF.Max(best ?? float.MinValue, box(6));
        }
        return best;
    }

    [Theory]
    [InlineData(1)] // all of it at once
    [InlineData(200)] // only around the camera
    public void TheGpusGrid_HoldsTheWaterThatQueriesFind(int rivers)
    {
        var level = Lakes(rivers);
        var index = level.GetWaterIndex();
        var camera = new Vector2(400f, 300f);
        var grid = index.GridAround(camera);
        Assert.Equal(rivers > 100, grid.Around is not null);
        var random = new Random(5);
        var (wet, differ) = (0, 0);
        for (var i = 0; i < 20000; i++)
        {
            var at = camera + new Vector2(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) * 2300f;
            var found = index.TrySampleSurface(at.X, at.Y, out var y, out _, out _, out _);
            var onGpu = SampleGrid(grid, at);
            if (found) wet++;
            // Boxes are only about as wide as the water where it bends.
            if (found != onGpu is not null || found && MathF.Abs(y - onGpu!.Value) > 0.05f) differ++;
        }
        Assert.True(wet > 1000, $"{wet} wet");
        Assert.True(differ < 200, $"{differ} of 20000 differ");
        Assert.True(grid.Suits(index, camera + new Vector2(20f)));
    }

    [Fact]
    public void ChangingOneRiver_KeepsWhatIsKnownOfTheRest_AndMarksOnlyItsGround()
    {
        var level = Lakes(200);
        var before = level.GetWaterIndex();
        var (far, near) = (level.GetNeighborhoodRevision(new Vector2i(0, 0)), level.GetNeighborhoodRevision(new Vector2i(-94, -281)));
        level.Splines[0] = level.Splines[0] with { Width = 9f };
        level.NotifyWaterBodiesChanged();
        var after = level.GetWaterIndex();
        Assert.NotSame(before.Shapes[2], after.Shapes[2]);
        Assert.Same(before.Shapes[0], after.Shapes[0]);
        Assert.Same(before.Shapes[3], after.Shapes[3]);
        Assert.Equal(far, level.GetNeighborhoodRevision(new Vector2i(0, 0)));
        Assert.True(level.GetNeighborhoodRevision(new Vector2i(-94, -281)) > near);
    }

    /// <summary>However coarse, the tiles of a lake cover all of it and hardly more, and none lie over each other.</summary>
    [Theory]
    [InlineData(128f)]
    [InlineData(512f)]
    [InlineData(2048f)]
    public void LakeTiles_CoverTheLake(float size)
    {
        var lake = (WaterSpatialIndex.Lake)Lakes(0).GetWaterIndex().Shapes[0]!;
        var area = 0f;
        for (var z = 0; z * size < 1000f; z++)
        for (var x = 0; x * size < 2000f; x++)
        {
            List<WaterVertex> vertices = [];
            List<uint> indices = [];
            WaterMeshBuilder.AppendLakeTile(lake, lake.MinXZ + new Vector2(x, z) * size, size, 32, vertices, indices);
            for (var i = 0; i < indices.Count; i += 3)
            {
                var (a, b, c) = (vertices[(int)indices[i]].Position, vertices[(int)indices[i + 1]].Position, vertices[(int)indices[i + 2]].Position);
                area += Vector3.Cross(b - a, c - a).Y * 0.5f;
            }
        }
        var expected = 0f;
        for (int i = 0, j = Bean.Length - 1; i < Bean.Length; j = i++) expected += (Bean[j].X * Bean[i].Y - Bean[i].X * Bean[j].Y) * 0.5f;
        Assert.InRange(area / MathF.Abs(expected), 0.99f, 1.03f);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(32)]
    public void RiverStretches_StartAndEndWhereTheirNeighboursDo(int step)
    {
        var level = Lakes(1);
        var spline = level.Splines[0];
        var samples = LevelSplineMath.SampleBySpacing(spline, 2f);
        var last = samples.Count - 1;
        Assert.Equal(Ends(1), Ends(step));

        (Vector2 First, Vector2 Last) Ends(int every)
        {
            List<WaterVertex> vertices = [];
            List<uint> indices = [];
            WaterMeshBuilder.AppendRiverRows(level.WaterBodies[2], spline, samples, 2f, 64, Math.Min(last, 64 + 100), every, level.GetWaterIndex(), null,
                vertices, indices);
            for (var i = 0; i < indices.Count; i += 3)
            {
                var (a, b, c) = (vertices[(int)indices[i]].Position, vertices[(int)indices[i + 1]].Position, vertices[(int)indices[i + 2]].Position);
                Assert.True(Vector3.Cross(b - a, c - a).Y > 0f);
            }
            return (vertices[0].Position.Xz, vertices[^1].Position.Xz);
        }
    }
}
