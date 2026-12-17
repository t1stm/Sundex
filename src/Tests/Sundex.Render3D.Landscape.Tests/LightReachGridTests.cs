using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Tests;

public class LightReachGridTests
{
    [Fact]
    public void EveryPointInReach_IsMarked_AndFarOnesAreNot()
    {
        var random = new Random(7);
        var center = new Vector2(-1230f, -260f);
        var lights = new Vector4[40];
        for (var i = 0; i < lights.Length; i++)
            lights[i] = new Vector4(center.X + random.NextSingle() * 600f - 300f, 9f, center.Y + random.NextSingle() * 600f - 300f,
                4f + random.NextSingle() * 16f);
        var grid = new LightReachGrid();
        grid.Build(lights, center, 250f, 10f);

        var (marked, total) = (0, 0);
        for (var i = 0; i < 20_000; i++)
        {
            var p = center + new Vector2(random.NextSingle() * 490f - 245f, random.NextSingle() * 490f - 245f);
            var nearest = lights.Min(l => Vector2.Distance(p, l.Xz) - l.W - 10f);
            if (nearest <= 0f) Assert.True(grid.Contains(p.X, p.Y));
            // A marked cell is at most a cell's diagonal outside the square around the reach.
            else if (nearest > 30f) Assert.False(grid.Contains(p.X, p.Y));
            if (grid.Contains(p.X, p.Y)) marked++;
            total++;
        }
        Assert.InRange(marked, total / 10, total * 9 / 10);
        Assert.False(grid.Contains(center.X + 5_000f, center.Y));

        grid.Build(lights, center, 0f, 10f);
        Assert.False(grid.Contains(lights[0].X, lights[0].Z));
    }
}
