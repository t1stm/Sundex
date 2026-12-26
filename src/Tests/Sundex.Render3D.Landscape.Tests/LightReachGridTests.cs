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

    [Fact]
    public void SpotLight_MarksFrontCone_AndCullsBehind()
    {
        var grid = new LightReachGrid();
        var bounds = new[] { new Vector4(0f, 2f, 0f, 40f) };
        var cosInner = MathF.Cos(MathHelper.DegreesToRadians(12f));
        var cosOuter = MathF.Cos(MathHelper.DegreesToRadians(24f));
        var invRange = 1f / (cosInner - cosOuter);
        var shades = new[]
        {
            new LightShade
            {
                ColorIntensity = new Vector4(1f, 1f, 1f, 100f),
                SpotDirScale = new Vector4(0f, 0f, -invRange, -cosOuter * invRange)
            }
        };
        grid.Build(bounds, Vector2.Zero, 100f, 10f, shades);

        Assert.True(grid.Contains(0f, -30f));   // straight ahead in cone
        Assert.True(grid.Contains(8f, -25f));   // inside cone + crown margin
        Assert.True(grid.Contains(0f, 5f));     // right next to lamp origin (within crown margin)
        Assert.False(grid.Contains(0f, 30f));   // far behind flashlight
        Assert.False(grid.Contains(35f, 10f));  // far to the side behind cone
    }
}
