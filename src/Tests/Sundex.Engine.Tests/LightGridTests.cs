using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Engine.Tests;

public class LightGridTests
{
    /// <summary>Every point a light reaches finds it once in its square's list, wherever the light is and however wide.</summary>
    [Fact]
    public void EachSquare_ListsTheLightsThatReachIt_Once()
    {
        var random = new Random(7);
        var lights = new Vector4[300];
        for (var i = 0; i < lights.Length; i++)
        {
            var radius = i % 50 == 0 ? 900f : random.NextSingle() * 60f;
            lights[i] = new Vector4(random.NextSingle() * 3000f - 1500f, 3f, random.NextSingle() * 3000f - 1500f, radius);
        }
        var grid = new uint[LightTable.GridHeader];
        var length = LightTable.BuildGrid(lights, ref grid);
        Assert.Equal(LightTable.GridHeader + grid[LightTable.GridHeader - 1], (uint)length);

        for (var i = 0; i < lights.Length; i++)
        for (var s = 0; s < 40; s++)
        {
            var angle = random.NextSingle() * MathF.Tau;
            var reach = lights[i].W * random.NextSingle() * 0.999f;
            var x = lights[i].X + MathF.Cos(angle) * reach;
            var z = lights[i].Z + MathF.Sin(angle) * reach;
            Assert.Equal(1, Square(grid, x, z).ToArray().Count(light => light == i));
        }
    }

    [Fact]
    public void Rebuilding_ForgetsTheLightsBefore()
    {
        var grid = new uint[LightTable.GridHeader];
        LightTable.BuildGrid([new Vector4(8f, 0f, 8f, 4f), new Vector4(8f, 0f, 8f, 100f)], ref grid);
        Assert.Equal(2, Square(grid, 8f, 8f).Length);

        Assert.Equal(LightTable.GridHeader, LightTable.BuildGrid([], ref grid));
        Assert.Equal(0, Square(grid, 8f, 8f).Length);
    }

    // The same lookup as SampleRtHitLight in r3d_rt_hit.
    private static ReadOnlySpan<uint> Square(uint[] grid, float x, float z)
    {
        const int mask = LightTable.GridSize - 1;
        var cell = ((int)MathF.Floor(z / LightTable.GridCellMeters) & mask) * LightTable.GridSize
                   + ((int)MathF.Floor(x / LightTable.GridCellMeters) & mask);
        var (start, end) = ((int)grid[cell], (int)grid[cell + 1]);
        return grid.AsSpan(LightTable.GridHeader + start, end - start);
    }
}
