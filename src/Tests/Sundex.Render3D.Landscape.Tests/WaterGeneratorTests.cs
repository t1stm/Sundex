using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Water;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class WaterGeneratorTests(ITestOutputHelper output)
{
    private static readonly Vector2 Center = new(-1100f, 700f);

    /// <summary>Lakes have to be held in by the ground on every side, and streams mustn't run uphill.</summary>
    [Fact]
    public void GeneratedWater_StaysInItsBedAndRunsDownhill()
    {
        var level = new Level { Seed = 6969 };
        var world = new World(level);
        var water = WaterGenerator.Generate(world, Center, 700f);
        output.WriteLine($"{water.Lakes.Count} lakes, {water.Streams.Count} streams");
        foreach (var lake in water.Lakes)
        {
            output.WriteLine($"{lake.Name}: {lake.Center} y {lake.Elevation}, {lake.Polygon.Count} points, bounds {lake.ComputeLakeBoundsXZ()}");
            foreach (var point in lake.Polygon)
            {
                var at = lake.Center + point;
                Assert.True(world.EvalHeight(at.X, at.Y) > lake.Elevation - 0.6f, $"{lake.Name} spills over at {at}.");
            }
        }
        foreach (var (course, body) in water.Streams)
        {
            output.WriteLine($"{course.Name}: {course.Width} m wide, {course.Points.Count} points, {course.Points[0].Position} to {course.Points[^1].Position}, flow {body.FlowSpeed}");
            for (var i = 1; i < course.Points.Count; i++)
                Assert.True(course.Points[i].Position.Y <= course.Points[i - 1].Position.Y + 1e-3f, $"{course.Name} runs uphill at {i}.");
        }
        Assert.NotEmpty(water.Lakes);
        Assert.NotEmpty(water.Streams);

        level.WaterBodies.AddRange(water.Lakes);
        foreach (var (course, body) in water.Streams)
        {
            level.Splines.Add(course);
            level.WaterBodies.Add(body);
            Assert.NotNull(SplineLayers.Stamp(world, level, course));
        }
        level.NotifyWaterBodiesChanged();
        // Every stream has water in the middle of its bed.
        foreach (var (course, _) in water.Streams)
        {
            var dry = 0;
            var samples = LevelSplineMath.SampleBySpacing(course, 4f);
            for (var i = 1; i < samples.Count - 1; i++)
                if (!world.QueryWater(samples[i].Position.X, samples[i].Position.Z).InWater)
                    dry++;
            Assert.True(dry <= samples.Count / 10, $"{course.Name} is dry at {dry} of {samples.Count} points.");
        }

        // What is there already stays as it is.
        Assert.Empty(WaterGenerator.Generate(world, water.Lakes[0].Center, 120f).Lakes.Where(l =>
            (l.Center - water.Lakes[0].Center).Length < 20f));
    }
}
