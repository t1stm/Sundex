using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Checks bridges of paved roads without a GPU: what they cross, the ground under them and their mesh.</summary>
public class RoadBridgeTests
{
    private static LevelSpline Line(string name, float width, RoadProfile profile, params Vector3[] points) => new()
    {
        Name = name, Width = width, BlendWidth = 4f, Road = profile, Points = Array.ConvertAll(points, p => new LevelSplinePoint(p))
    };

    private static World Build(params LevelSpline[] roads)
    {
        var level = new Level { Generator = LevelGenerator.Flat, Bounds = new LevelBounds(new Vector2i(-6, -6), new Vector2i(6, 6)) };
        var world = new World(level);
        foreach (var road in roads)
        {
            level.Splines.Add(road);
            SplineLayers.Change(level, road, road, SplineStampPlace.Top, []);
        }
        level.SyncSplines();
        world.Roads.Sync(level);
        return world;
    }

    private static float Flat { get; } = Build().HeightWithoutSplines(0f, 0f);

    // Over a road that runs along Z, from 40 m before it to 40 m after it.
    private static LevelSpline Over(RoadProfile profile) => Line("Over", 7f, profile with { Bridges = [new RoadBridge(60f, 140f)] },
        new(-100f, Flat, 0f), new(-40f, Flat + 6f, 0f), new(0f, Flat + 7f, 0f), new(40f, Flat + 6f, 0f), new(100f, Flat, 0f));

    private static LevelSpline Under => Line("Under", 6f, RoadProfile.Street, new(0f, Flat, -100f), new(0f, Flat, 0f), new(0f, Flat, 100f));

    public static TheoryData<bool, bool> Orders => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    [Theory]
    [MemberData(nameof(Orders))]
    public void ABridge_LeavesWhatItCrossesAlone(bool overFirst, bool country)
    {
        var over = Over(country ? RoadProfile.Country : RoadProfile.Street);
        var world = Build(overFirst ? [over, Under] : [Under, over]);
        var alone = Build(Under);
        var (deck, below) = (world.Roads.Roads.Single(r => r.Spline.Name == "Over"), world.Roads.Roads.Single(r => r.Spline.Name == "Under"));
        Assert.True(deck.Layout.Meets.IsEmpty);
        Assert.True(below.Layout.Meets.IsEmpty);
        Assert.Empty(world.Level!.Splines.SelectMany(s => s.Joins));

        for (var x = -20f; x <= 20f; x += 0.9f)
        for (var z = -30f; z <= 30f; z += 0.9f)
        {
            Assert.Equal(alone.HeightAt(x, z), world.HeightAt(x, z), 0.01f);
            if (MathF.Abs(z) > 3f) continue;
            Assert.InRange(world.HeightAt(x, z, float.MaxValue), Flat + 6f, Flat + 7.5f);
            Assert.Equal(alone.HeightAt(x, z), world.HeightAt(x, z, Flat + 3f), 0.01f);
        }

        // Both ends of the deck are on the ground, and none of it is in between.
        for (var x = -99f; x < 99f; x += 1f)
            if (MathF.Abs(x) is > 45f) Assert.Equal(world.HeightAt(x, 1f, float.MaxValue), world.HeightAt(x, 1f), 0.01f);
            else if (MathF.Abs(x) < 38f) Assert.True(world.HeightAt(x, 1f) < world.HeightAt(x, 1f, float.MaxValue) - RoadProfile.DeckDepth, $"The ground touches the deck at {x}.");

        // Piers go down to the ground, and not onto the road.
        var (lowest, standing) = (float.MaxValue, 0);
        foreach (ref readonly var vertex in deck.Mesh.Vertices)
        {
            if (vertex.Position.X is < -35f or > 35f || vertex.Position.Y > Flat + 3f) continue;
            standing++;
            lowest = MathF.Min(lowest, vertex.Position.Y);
            Assert.True(MathF.Abs(vertex.Position.X) > 3f + (Under.Road!.WidestSide), $"A pier stands on the road at {vertex.Position}.");
        }
        Assert.True(standing > 0);
        Assert.True(lowest < Flat);
        FacesOutwards(deck);
    }

    /// <summary>A ramp that leaves a bridge halfway: both decks are one, with no barrier across the roadway.</summary>
    [Fact]
    public void BridgesThatMeet_ShareOneDeck()
    {
        var over = Over(RoadProfile.Street);
        var ramp = Line("Ramp", 5f, RoadProfile.Street with { Bridges = [new RoadBridge(-50f, 40f)] },
            new(0f, Flat + 7f, 0f), new(12f, Flat + 6.5f, 25f), new(20f, Flat, 90f));
        var world = Build(over, ramp);
        Assert.All(world.Roads.Roads, r => Assert.False(r.Layout.Meets.IsEmpty));
        Assert.All(world.Roads.Roads, FacesOutwards);
        // From the middle of one road to the middle of the other.
        for (var along = 0f; along < 15f; along += 0.5f)
        {
            var at = world.Roads.Roads.Single(r => r.Spline.Name == "Ramp").Path.At(along).Position;
            Assert.Equal(at.Y, world.HeightAt(at.X, at.Z, float.MaxValue), 0.3f);
            Assert.True(world.HeightAt(at.X, at.Z) < Flat + 0.1f);
            foreach (var road in world.Roads.Roads)
                foreach (ref readonly var vertex in road.Mesh.Vertices)
                    Assert.False((RoadPart)vertex.Part is RoadPart.Concrete or RoadPart.Steel && vertex.Position.Y > at.Y + 0.1f &&
                                 (vertex.Position.Xz - at.Xz).Length < 1.8f, $"{road.Spline.Name} has a barrier on the roadway at {vertex.Position}.");
        }
    }

    /// <summary>Older bridges keep what runs under them free, reach the ground, and come back from a file as they were.</summary>
    [Theory]
    [InlineData(BridgeStyle.Stone, RoadPart.Stone)]
    [InlineData(BridgeStyle.Wood, RoadPart.Wood)]
    public void OlderBridges_StandOnTheGround(BridgeStyle style, RoadPart part)
    {
        var over = Over(RoadProfile.Country);
        over = over with { Road = over.Road! with { Bridges = [over.Road.Bridges[0] with { Style = style }] } };
        foreach (var world in (World[])[Build(over, Under), Build(over)])
        {
            var deck = world.Roads.Roads.Single(r => r.Spline.Name == "Over");
            FacesOutwards(deck);
            var lowest = float.MaxValue;
            foreach (ref readonly var vertex in deck.Mesh.Vertices)
            {
                if ((RoadPart)vertex.Part != part) continue;
                lowest = MathF.Min(lowest, vertex.Position.Y);
                if (world.Roads.Roads.Count > 1 && MathF.Abs(vertex.Position.X) < 4f) Assert.True(vertex.Position.Y > Flat + 4.5f, $"The road below is blocked at {vertex.Position}.");
            }
            Assert.True(lowest < Flat);
        }
        Assert.Equal(over.Road.Bridges, RoadDto.From(over.Road).ToProfile("Over", new SurfaceMaterialTable()).Bridges);
    }

    private static void FacesOutwards(Road road)
    {
        var mesh = road.Mesh;
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var (a, b, c) = (mesh.Vertices[mesh.Indices[i]], mesh.Vertices[mesh.Indices[i + 1]], mesh.Vertices[mesh.Indices[i + 2]]);
            Assert.True(float.IsFinite(a.Position.LengthSquared + b.Position.LengthSquared + c.Position.LengthSquared));
            var normal = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            if (normal.Length < 1e-5f) continue;
            Assert.True(Vector3.Dot(Vector3.Normalize(normal), Vector3.Normalize(a.Normal + b.Normal + c.Normal)) > -0.1f,
                $"A triangle of {road.Spline.Name} at {a.Position} {b.Position} {c.Position} N {a.Normal} part {a.Part} faces inwards.");
        }
    }
}
