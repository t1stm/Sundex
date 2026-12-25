using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Checks the surface that paved roads share where they meet.</summary>
public class RoadJunctionTests
{
    private static LevelSpline Line(string name, float width, RoadProfile profile, params Vector3[] points) => new()
    {
        Name = name, Width = width, BlendWidth = 4f, Road = profile, Points = Array.ConvertAll(points, p => new LevelSplinePoint(p))
    };

    private static LevelSpline OfLanes(LevelSpline road, int back, int along) => road with
    {
        Road = road.Road! with
        {
            Lanes = [.. Enumerable.Repeat(new RoadLane(RoadLaneKind.Car, RoadLaneDirection.Backward), back), .. Enumerable.Repeat(new RoadLane(RoadLaneKind.Car, RoadLaneDirection.Forward), along)]
        }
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
        world.Roads.Sync(level);
        return world;
    }

    private static LevelSpline Main(RoadProfile profile) => Line("Main", 7f, profile, new(-80f, 20f, 3f), new(0f, 24f, 0f), new(80f, 27f, 4f));

    public static TheoryData<string> Shapes => ["T", "X", "Skew", "Merge", "Bend", "Star", "Wider", "Country", "Roundabout", "Divided", "Beside", "Carriageways", "Ramp", "Narrows"];

    private static LevelSpline[] Shape(string shape) => shape switch
    {
        "T" => [Main(RoadProfile.Street), Line("Side", 5.5f, RoadProfile.Street, new(0f, 24f, 0f), new(4f, 22f, 60f))],
        "X" => [Main(RoadProfile.Street), Line("Side", 6f, RoadProfile.Street, new(-6f, 27f, -60f), new(0f, 24f, 0f), new(5f, 21f, 60f))],
        "Skew" => [Main(RoadProfile.Street), Line("Side", 5.5f, RoadProfile.Street, new(-50f, 24f, -40f), new(0f, 24f, 0f), new(50f, 23f, 42f))],
        "Merge" => [Main(RoadProfile.Country), Line("Side", 4f, RoadProfile.Country, new(0f, 24f, 0f), new(40f, 25f, 7f), new(80f, 24f, 30f))],
        "Bend" => [Line("Main", 7f, RoadProfile.Street, new(-60f, 23f, 0f), new(0f, 24f, 0f)), Line("Side", 6f, RoadProfile.Street, new(0f, 24f, 0f), new(30f, 24f, 50f))],
        "Star" => [Line("Main", 7f, RoadProfile.Street, new(-60f, 23f, 0f), new(0f, 24f, 0f)), Line("Side", 6f, RoadProfile.Street, new(0f, 24f, 0f), new(40f, 24f, 45f)),
            Line("Third", 5f, RoadProfile.Street, new(0f, 24f, 0f), new(35f, 24f, -50f))],
        "Wider" => [Line("Main", 8f, RoadProfile.Street, new(-60f, 23f, 0f), new(0f, 24f, 0f)), Line("Side", 6f, RoadProfile.Country, new(0f, 24f, 0f), new(60f, 24f, 4f))],
        "Country" => [Main(RoadProfile.Country), Line("Side", 3.2f, RoadProfile.Track, new(0f, 24f, 0f), new(-12f, 22f, 50f))],
        // Two carriageways that part, with a driveway to one of them.
        "Divided" => [Line("Main", 8f, RoadProfile.Street, new(-60f, 24f, 0f), new(0f, 24f, 0f)), Line("There", 4f, RoadProfile.Street, new(0f, 24f, 0f), new(25f, 24f, 4f), new(70f, 24f, 6f)),
            Line("Back", 4f, RoadProfile.Street, new(0f, 24f, 0f), new(25f, 24f, -4f), new(70f, 24f, -6f)), Line("Drive", 3.2f, RoadProfile.Track, new(24f, 24f, 4f), new(22f, 24f, 40f))],
        // Five lanes that part into two and one, with a side road on the other side of it.
        "Carriageways" => [OfLanes(Line("Main", 16.25f, RoadProfile.Street, new(-60f, 24f, 0f), new(0f, 24f, 0f)), 3, 2), OfLanes(Line("There", 6.5f, RoadProfile.Street, new(0f, 24f, 0f), new(25f, 24f, 6f), new(70f, 24f, 9f)), 0, 2),
            OfLanes(Line("Back", 3.25f, RoadProfile.Street, new(70f, 24f, -9f), new(25f, 24f, -6f), new(0f, 24f, 0f)), 0, 1), Line("Side", 6f, RoadProfile.Street, new(-20f, 24f, 0f), new(-18f, 24f, 60f))],
        "Ramp" => [OfLanes(Line("Main", 9.75f, RoadProfile.Country, new(-80f, 24f, 0f), new(80f, 24f, 0f)), 0, 3), OfLanes(Line("On", 4f, RoadProfile.Country, new(-70f, 24f, 35f), new(-25f, 24f, 10f), new(0f, 24f, 2f)), 0, 1)],
        "Narrows" => [OfLanes(Line("Main", 13f, RoadProfile.Street, new(-60f, 24f, 0f), new(0f, 24f, 0f)), 2, 2), OfLanes(Line("On", 6.5f, RoadProfile.Street, new(0f, 24f, 0f), new(70f, 24f, 0f)), 1, 1)],
        // A frontage road on the main road's sidewalk.
        "Beside" => [Main(RoadProfile.Street), Line("Side", 4f, RoadProfile.Street, new(-80f, 20f, 10f), new(0f, 24f, 7f), new(80f, 27f, 11f))],
        _ => [Line("Ring", 6f, RoadProfile.Street, [.. Enumerable.Range(0, 12).Select(i => new Vector3(15f * MathF.Cos(i * MathF.PI / 6f), 24f, 15f * MathF.Sin(i * MathF.PI / 6f)))]) with { Closed = true },
            Line("East", 6f, RoadProfile.Street, new(15f, 24f, 0f), new(70f, 24f, 3f)), Line("North", 5f, RoadProfile.Street, new(0f, 24f, -15f), new(5f, 24f, -70f))]
    };

    /// <summary>Everywhere around a meeting there's one surface without holes, with the ground below it.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void RoadsThatMeet_ShareOneSurface(string shape)
    {
        var world = Build(Shape(shape));
        var roads = world.Roads.Roads;
        Assert.All(roads, r => Assert.False(r.Layout.Meets.IsEmpty));
        var triangles = new Dictionary<Vector2i, List<(Vector3 A, Vector3 B, Vector3 C)>>();
        foreach (var road in roads)
            for (var i = 0; i < road.Mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (Vertex(i), Vertex(i + 1), Vertex(i + 2));
                var normal = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
                if (normal.Length < 1e-5f) continue;
                Assert.True(Vector3.Dot(Vector3.Normalize(normal), Vector3.Normalize(a.Normal + b.Normal + c.Normal)) > -0.1f, $"A triangle of {road.Spline.Name} at {a.Position} {b.Position} {c.Position} N {a.Normal} {b.Normal} {c.Normal} part {a.Part} side {a.Side} {b.Side} {c.Side} along {a.Along} {b.Along} {c.Along} edge {a.Edge} {b.Edge} {c.Edge} faces inwards.");
                if (Vector3.Normalize(normal).Y < 0.01f) continue;
                var min = Vector2.ComponentMin(a.Position.Xz, Vector2.ComponentMin(b.Position.Xz, c.Position.Xz));
                var max = Vector2.ComponentMax(a.Position.Xz, Vector2.ComponentMax(b.Position.Xz, c.Position.Xz));
                for (var z = (int)MathF.Floor(min.Y); z <= MathF.Floor(max.Y); z++)
                for (var x = (int)MathF.Floor(min.X); x <= MathF.Floor(max.X); x++)
                {
                    if (!triangles.TryGetValue(new Vector2i(x, z), out var there)) triangles[new Vector2i(x, z)] = there = [];
                    there.Add((a.Position, b.Position, c.Position));
                }

                RoadVertex Vertex(int n) => road.Mesh.Vertices[road.Mesh.Indices[n]];
            }

        var (holes, high, twice, places) = (new List<Vector2>(), new List<(Vector2, float)>(), new List<(Vector2, float)>(), 0);
        for (var z = -30f; z < 30f; z += 0.237f)
        for (var x = -30f; x < 30f; x += 0.241f)
        {
            var at = new Vector2(x, z);
            var surface = float.NaN;
            var outside = float.MaxValue;
            foreach (var road in roads)
            {
                if (road.Path.NearestRow(at, 12f, out _) is not (>= 0 and var row)) continue;
                var place = road.Path.Locate(at, row - 3, row + 4);
                if (place.Beyond > 0f && road.Layout.Meets.IsEmpty) continue;
                var spot = road.Layout.At(at, place);
                outside = MathF.Min(outside, spot.Outside - spot.Cover);
            }
            if (outside > -0.05f) continue;
            places++;
            var (low, top) = (float.MaxValue, float.MinValue);
            foreach (var (a, b, c) in triangles.GetValueOrDefault(new Vector2i((int)MathF.Floor(x), (int)MathF.Floor(z)), []))
                if (HeightIn(a, b, c, at) is { } y) (low, top) = (MathF.Min(low, y), MathF.Max(top, y));
            if (top == float.MinValue)
            {
                holes.Add(at);
                continue;
            }
            surface = world.Roads.Raise(x, z, float.MinValue);
            // At a curb the two may be on different sides of its face.
            if (MathF.Abs(surface - top) > 0.17f) twice.Add((at, surface - top));
            var ground = Terrain(world, x, z);
            if (outside < -0.3f && ground > top + 0.03f) high.Add((at, ground - top));
        }
        Assert.True(places > 5000);
        Assert.True(holes.Count == 0, $"{holes.Count} of {places} places are holes: {string.Join(" ", holes.Take(8))}");
        Assert.True(twice.Count == 0, $"{twice.Count} of {places} places have another height: {string.Join(" ", twice.Take(8))}");
        Assert.True(high.Count == 0, $"The ground is above {high.Count} of {places} places: {string.Join(" ", high.Take(8))}");
    }

    /// <summary>A driveway to one carriageway leaves the sidewalk between it and the other one alone.</summary>
    [Fact]
    public void ARoad_RoundsNoCornersWithOnesThatItDoesntReach()
    {
        var roads = Shape("Divided");
        var (with, without) = (Build(roads), Build(roads[..^1]));
        var island = 0;
        for (var x = 14f; x < 28f; x += 0.25f)
        for (var z = -2f; z < 1f; z += 0.25f)
        {
            if (without.Roads.Roads.Min(r => OutsideOf(r, new Vector2(x, z))) is not (> 0.1f and var outside)) continue;
            island++;
            Assert.Equal(outside, with.Roads.Roads.Min(r => OutsideOf(r, new Vector2(x, z))), 0.02f);
        }
        Assert.True(island > 100);

        static float OutsideOf(Road road, Vector2 at) =>
            road.Path.NearestRow(at, 12f, out _) is >= 0 and var row ? road.Layout.At(at, road.Path.Locate(at, row - 3, row + 4)).Outside : float.MaxValue;
    }

    /// <summary>A long road is open to every one of the many side roads along it.</summary>
    [Fact]
    public void ALongRoad_MeetsAllOfItsSideRoads()
    {
        const int sides = 40;
        var world = Build([Line("Main", 7f, RoadProfile.Street, new(-500f, 24f, 0f), new(500f, 24f, 0f)),
            .. Enumerable.Range(0, sides).Select(i => Line("Side", 4f, RoadProfile.Street, new(-480f + i * 24f, 24f, 0f), new(-480f + i * 24f, 24f, 30f)))]);
        var layout = world.Roads.Roads.Single(r => r.Spline.Name == "Main").Layout;
        for (var i = 0; i < sides; i++)
        {
            var mouth = new Vector2(-480f + i * 24f, 4.5f);
            Assert.True(layout.At(mouth, layout.Path.Locate(mouth, 0, layout.Path.Rows.Length - 1)).Outside < 0f, $"The road at {mouth} is closed.");
        }
    }

    /// <summary>A track in a street leaves its lines, its corners and its sidewalks alone, and has its rails on top of it.</summary>
    [Fact]
    public void Rails_LieInTheStreet()
    {
        var street = Main(RoadProfile.Street);
        var world = Build(street, Line("Track", 2.4f, RoadProfile.Tram, new(-80f, 20f, 1f), new(0f, 24f, 1f), new(80f, 27f, 30f)));
        var (road, track) = (world.Roads.Roads[0], world.Roads.Roads[1]);
        Assert.False(road.Layout.Meets[0].StopsLines);
        Assert.False(track.Layout.Meets[0].StopsLines);
        var beside = road.Path.PointAt(60f, -4.5f);
        var spot = road.Layout.At(beside, road.Path.PlaceAt(60f, -4.5f));
        Assert.Equal((1f, 2f), (MathF.Round(spot.Outside, 1), MathF.Round(spot.Beside.Sidewalk, 1)));

        var (inStreet, onBallast) = (0, 0);
        foreach (ref readonly var v in track.Mesh.Vertices)
        {
            if (v.Part != (float)RoadPart.Rail || v.Extra != 0f) continue;
            var above = v.Position.Y - world.Roads.Raise(v.Position.X, v.Position.Z, float.MinValue);
            if (above < 0.03f) inStreet++;
            else onBallast++;
            Assert.InRange(above, 0.005f, 0.1f);
        }
        Assert.True(inStreet > 200 && onBallast > 100, $"{inStreet} {onBallast}");
    }

    /// <summary>A road that moves away leaves the other one, and the ground, as if it had never been there.</summary>
    [Fact]
    public void RoadsAreWholeAgain_WhenAnotherOneLeaves()
    {
        var roads = Shape("T");
        var alone = Build(roads[0]);
        var world = Build(roads);
        var met = world.Roads.Of(roads[0].Id)!;
        Assert.False(met.Layout.Meets.IsEmpty);
        for (var x = -40; x < 40; x++) world.EvalHeight(x, 6);
        world.Level!.Splines.RemoveAt(1);
        world.Roads.Sync(world.Level);
        var whole = world.Roads.Of(roads[0].Id)!;
        Assert.NotSame(met, whole);
        Assert.True(whole.Layout.Meets.IsEmpty);
        for (var z = -30; z < 60; z++)
        for (var x = -40; x < 40; x++)
            Assert.Equal(alone.EvalHeight(x, z), world.EvalHeight(x, z), 0.001f);
    }

    /// <summary>The main road's centre line goes on past a side road, whose own stops.</summary>
    [Fact]
    public void LinesGoOn_PastRoadsThatOnlyEndThere()
    {
        var (t, x) = (Build(Shape("T")).Roads.Roads, Build(Shape("X")).Roads.Roads);
        Assert.False(t[0].Layout.Meets[0].StopsLines);
        Assert.True(t[1].Layout.Meets[0].StopsLines);
        Assert.True(x[0].Layout.Meets[0].StopsLines && x[1].Layout.Meets[0].StopsLines);
        Assert.All(Build(Shape("Wider")).Roads.Roads, r => Assert.False(r.Layout.Meets[0].StopsLines));
    }

    private static float? HeightIn(Vector3 a, Vector3 b, Vector3 c, Vector2 at)
    {
        var (u, v, w) = (b.Xz - a.Xz, c.Xz - a.Xz, at - a.Xz);
        var area = u.X * v.Y - u.Y * v.X;
        if (MathF.Abs(area) < 1e-9f) return null;
        var (s, t) = ((w.X * v.Y - w.Y * v.X) / area, (u.X * w.Y - u.Y * w.X) / area);
        const float slack = -1e-3f;
        return s >= slack && t >= slack && s + t <= 1f - slack ? a.Y + (b.Y - a.Y) * s + (c.Y - a.Y) * t : null;
    }

    // The ground without the roads.
    private static float Terrain(World world, float x, float z)
    {
        var (ix, iz) = ((int)MathF.Floor(x), (int)MathF.Floor(z));
        var (fx, fz) = (x - ix, z - iz);
        var (a, b, c, d) = (world.EvalHeight(ix, iz), world.EvalHeight(ix + 1, iz), world.EvalHeight(ix, iz + 1), world.EvalHeight(ix + 1, iz + 1));
        return fx + fz < 1f ? a + (b - a) * fx + (c - a) * fz : d + (c - d) * (1f - fx) + (b - d) * (1f - fz);
    }
}
