using OpenTK.Mathematics;
using Sundex.Import;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;
using Xunit;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class AreaImportTests
{
    private const int Side = 101; // 3 km

    private static Dictionary<string, string> Tags(params (string Name, string Value)[] tags) => tags.ToDictionary(t => t.Name, t => t.Value);

    // Falls towards the east, with a bump wherever asked.
    private static GroundGrid Slope(Func<Vector2, float>? bump = null, byte cover = 30)
    {
        var origin = new Vector2(-(Side - 1) * GroundGrid.Spacing * 0.5f);
        var heights = new float[Side * Side];
        for (var i = 0; i < heights.Length; i++)
        {
            var at = origin + new Vector2(i % Side, i / Side) * GroundGrid.Spacing;
            heights[i] = 500f - at.X * 0.02f + (bump?.Invoke(at) ?? 0f);
        }
        var covers = new byte[heights.Length * GroundGrid.CoverCells * GroundGrid.CoverCells];
        Array.Fill(covers, cover);
        return new GroundGrid(heights, covers, Side, origin);
    }

    private static (Level Level, World World) Build(GroundGrid ground, List<MapWay> ways, List<MapOutline> outlines, List<Vector2>? crossings = null)
    {
        var level = new Level();
        var water = new WaterMaker(outlines, ways, ground);
        water.CarveLakes();
        level.Ground = ground.Build();
        level.HeightRange = level.Ground.HeightRange;
        var world = new World(level);
        water.AddTo(level, world);
        RoadMaker.AddTo(level, world, ways, crossings ?? [], ground);
        level.SyncSplines();
        return (level, world);
    }

    [Fact]
    public void WaysThatGoOnFromEachOtherBecomeOneRoad()
    {
        MapWay Street(params Vector2[] points) => new(Tags(("highway", "residential"), ("name", "Main")), [.. points]);
        var ways = new List<MapWay>
        {
            Street(new Vector2(0, 0), new Vector2(100, 0)),
            Street(new Vector2(200, 10), new Vector2(100, 0)), // drawn the other way round
            Street(new Vector2(100, 0), new Vector2(100, 90)), // turns off
            new(Tags(("highway", "residential"), ("name", "Main"), ("tunnel", "yes")), [new Vector2(200, 10), new Vector2(300, 10)])
        };
        var (level, _) = Build(Slope(), ways, []);

        Assert.Equal(2, level.Splines.Count);
        var main = level.Splines.Single(s => s.Points.Any(p => p.Position.Xz == Vector2.Zero));
        Assert.Contains(main.Points, p => p.Position.Xz == new Vector2(200, 10));
        // Both have the same height where they meet.
        var heights = level.Splines.Select(s => s.Points.Single(p => p.Position.Xz == new Vector2(100, 0)).Position.Y).ToArray();
        Assert.Equal(heights[0], heights[1]);
    }

    [Fact]
    public void OneWayRoadsKeepTheirDirection()
    {
        var oneWay = ("oneway", "yes");
        var ways = new List<MapWay>
        {
            new(Tags(("highway", "primary"), oneWay), [new Vector2(100, 0), new Vector2(200, 0)]),
            new(Tags(("highway", "primary"), oneWay), [new Vector2(0, 0), new Vector2(100, 0)]),
            new(Tags(("highway", "primary"), oneWay), [new Vector2(300, 0), new Vector2(200, 0)])
        };
        var (level, _) = Build(Slope(), ways, []);

        Assert.Equal(2, level.Splines.Count);
        Assert.Contains(level.Splines, s => s.Points[0].Position.X == 0f && s.Points[^1].Position.X == 200f);
        Assert.Contains(level.Splines, s => s.Points[0].Position.X == 300f && s.Points[^1].Position.X == 200f);
    }

    [Fact]
    public void PlacesBecomeBookmarks()
    {
        var (level, world) = Build(Slope(), [], []);
        PlaceMaker.AddTo(level, world,
        [
            (Tags(("place", "suburb"), ("name", "Център")), new Vector2(100, 100)),
            (Tags(("place", "village"), ("name", "Рударци"), ("name:en", "Rudartsi")), new Vector2(0, 0)),
            (Tags(("place", "locality"), ("name", "Поляна")), new Vector2(50, 0)),
            (Tags(("place", "village")), new Vector2(60, 0)),
            // The same one as an outline, and another of that name far away.
            (Tags(("place", "quarter"), ("name", "Център")), new Vector2(300, 100)),
            (Tags(("place", "suburb"), ("name", "Център")), new Vector2(-2500, 100))
        ]);
        Assert.Equal([("Рударци (Rudartsi)", "Village"), ("Център", "District"), ("Център", "District")], level.Bookmarks.Select(b => (b.Name, b.Kind)));
        // The place is in the middle of the view.
        var village = level.Bookmarks[0];
        var pitch = MathHelper.DegreesToRadians(village.Pitch);
        var reach = (village.Position.Y - world.HeightAt(0f, 0f)) / -MathF.Sin(pitch);
        Assert.InRange((village.Position + new Vector3(0f, MathF.Sin(pitch), -MathF.Cos(pitch)) * reach).Xz.Length, 0f, 60f);
        Assert.True(village.Position.Y > world.HeightAt(village.Position.X, village.Position.Z) + 15f);
    }

    [Fact]
    public void SidewalksAreWhereTheMapHasThem()
    {
        MapWay Street(float z, params (string, string)[] more) => new(Tags([("highway", "residential"), .. more]), [new Vector2(-300, z), new Vector2(300, z)]);
        MapWay Sidewalk(float from, float to, float z) => new(Tags(("highway", "footway"), ("footway", "sidewalk")), [new Vector2(from, z), new Vector2(to, z)]);
        var ways = new List<MapWay>
        {
            Street(0, ("name", "Mapped")), Sidewalk(-300, 0, 4.5f), Sidewalk(8, 100, 4.5f), // to the right, with a gap at a crossing
            Street(200, ("name", "Tagged"), ("sidewalk:left", "yes"), ("sidewalk:right", "no")),
            Street(400, ("name", "Separate"), ("sidewalk", "separate")),
            Street(600, ("name", "Main")), Street(610, ("name", "Frontage")), Sidewalk(-300, 300, 615)
        };
        var (level, _) = Build(Slope(cover: 50), ways, []);

        var mapped = Road("Mapped");
        Assert.InRange(mapped.SidewalkAt(right: true, 100f), 1.5f, 3f);
        Assert.InRange(mapped.SidewalkAt(right: true, 304f), 1.5f, 3f);
        // What the map doesn't tell stays as is usual in a town.
        Assert.Equal(1.5f, mapped.SidewalkAt(right: true, 500f));
        Assert.Equal(1.5f, mapped.SidewalkAt(right: false, 100f));
        Assert.Equal((1.5f, 0f), (Road("Tagged").LeftSidewalk, Road("Tagged").RightSidewalk));
        Assert.Equal((0f, 0f), (Road("Separate").LeftSidewalk, Road("Separate").RightSidewalk));
        // None between the two roads, though only one of them has a mapped sidewalk beside it.
        Assert.Equal((1.5f, 0f), (Road("Main").LeftSidewalk, Road("Main").RightSidewalk));
        Assert.Equal(0f, Road("Frontage").LeftSidewalk);
        Assert.InRange(Road("Frontage").RightSidewalk, 1.5f, 3f);

        RoadProfile Road(string name) => level.Splines.Single(s => s.Name == name).Road!;
    }

    [Fact]
    public void CrosswalksAreOnTheRoadsThatTheyCross()
    {
        var ways = new List<MapWay>
        {
            new(Tags(("highway", "residential"), ("name", "A")), [new Vector2(-200, 0), new Vector2(200, 0)]),
            // In two parts that differ, with a crosswalk where they meet.
            new(Tags(("highway", "tertiary"), ("name", "B"), ("lanes", "2")), [new Vector2(0, 100), new Vector2(100, 100)]),
            new(Tags(("highway", "tertiary"), ("name", "B"), ("lanes", "4")), [new Vector2(100, 100), new Vector2(200, 100)]),
            new(Tags(("railway", "tram"), ("gauge", "1435")), [new Vector2(-200, 1), new Vector2(200, 1)])
        };
        var (level, _) = Build(Slope(), ways, [], [new Vector2(50, 0), new Vector2(51, 0), new Vector2(100, 100), new Vector2(0, 50)]);

        var crosswalk = Assert.Single(level.Splines.Single(s => s.Name == "A").Road!.Details);
        Assert.Equal((RoadDetailKind.Crosswalk, 250f), (crosswalk.Kind, MathF.Round(crosswalk.Along)));
        Assert.All(level.Splines.Where(s => s.Name == "B"), s => Assert.Single(s.Road!.Details));
        // The street comes first, so that the rails lie in it.
        var track = level.Splines.Single(s => s.Road!.HasRails);
        Assert.Equal((level.Splines[^1], 1.435f), (track, track.Road!.RailGauge));
        Assert.Empty(track.Road.Details);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamsRunDownhillInABedOfTheirOwn(bool drawnUpstream)
    {
        List<Vector2> points = [new(-900, 0), new(-300, 40), new(300, -40), new(900, 0)];
        if (drawnUpstream) points.Reverse();
        var (level, world) = Build(Slope(at => at.X is > 100 and < 200 ? 4f : 0f), [new MapWay(Tags(("waterway", "stream")), points)], []);

        var course = Assert.Single(level.Splines);
        Assert.Equal(-900f, course.Points[0].Position.X);
        for (var i = 1; i < course.Points.Count; i++) Assert.True(course.Points[i].Position.Y <= course.Points[i - 1].Position.Y + 1e-3f);
        foreach (var point in course.Points.Skip(1).SkipLast(1))
            Assert.True(world.QueryWater(point.Position.X, point.Position.Z) is { InWater: true, Depth: > 0.1f });
    }

    [Fact]
    public void AStreamThatRunsOverAHillHasAGapThere()
    {
        var hill = Slope(at => 90f * MathF.Exp(-at.X * at.X / (200f * 200f)));
        var (level, world) = Build(hill, [new MapWay(Tags(("waterway", "stream")), [new Vector2(-1200, 0), new Vector2(1200, 0)])], []);

        Assert.Equal(2, level.WaterBodies.Count);
        foreach (var spline in level.Splines)
        foreach (var point in spline.Points)
            Assert.InRange(point.Position.Y - world.HeightWithoutSplines(point.Position.X, point.Position.Z), -30f, 30f);
    }

    [Theory]
    [InlineData(12f, 0.5f)] // a pond, smaller than the measured ground shows
    [InlineData(300f, 5f)]
    public void LakesHaveABedAndAShoreline(float radius, float depth)
    {
        List<Vector2> outline = [];
        for (var i = 0; i < 40; i++) outline.Add(new Vector2(MathF.Cos(i * MathF.Tau / 40f), MathF.Sin(i * MathF.Tau / 40f)) * radius + new Vector2(7f, 11f));
        // The map's own stream runs through it.
        var stream = new MapWay(Tags(("waterway", "stream")), [new Vector2(-900, 11), new Vector2(7, 11), new Vector2(900, 11)]);
        // The heights show the lake's surface.
        var surface = Slope(at => (at - new Vector2(7f, 11f)).Length <= radius ? at.X * 0.02f : 0f);
        var (level, world) = Build(surface, [stream], [new MapOutline(Tags(("natural", "water")), outline, [])]);

        Assert.True(world.QueryWater(7f, 11f) is { InWater: true } middle && middle.Depth > depth, $"{world.QueryWater(7f, 11f)}");
        Assert.Equal(3, level.WaterBodies.Count);
        var lake = level.WaterBodies.Single(b => b.Kind == WaterBodyKind.Lake);
        for (var i = 0; i < 40; i++)
        {
            var out1 = new Vector2(MathF.Cos((i + 0.5f) * MathF.Tau / 40f), MathF.Sin((i + 0.5f) * MathF.Tau / 40f));
            var (inside, outside) = (out1 * (radius - 2.5f) + new Vector2(7f, 11f), out1 * (radius + 9f) + new Vector2(7f, 11f));
            Assert.True(world.EvalHeight(inside.X, inside.Y) < lake.Elevation, $"dry at {inside}");
            // Except where the stream leaves it, the land beside it is above the water.
            if (MathF.Abs(out1.Y) > 0.5f) Assert.True(world.EvalHeight(outside.X, outside.Y) > lake.Elevation - 0.05f, $"wet at {outside}");
        }
    }

    [Fact]
    public void TownsLoseTheirRoofsAndTheCountryKeepsItsHills()
    {
        // A house or a hill of 8 m, one height wide, every 150 m.
        static float Bump(Vector2 at) => MathF.Abs(at.X % 150f) < 1f && MathF.Abs(at.Y % 150f) < 1f ? 8f : 0f;
        var (town, country) = (Slope(Bump, cover: 50), Slope(Bump));
        town.LowerBuiltUpAreas();
        country.LowerBuiltUpAreas();

        Assert.InRange(town.HeightNear(Vector2.Zero), 499f, 501f);
        Assert.InRange(country.HeightNear(Vector2.Zero), 507.9f, 508.1f);
        Assert.True(town.IsBuiltUp(Vector2.Zero));
        Assert.False(country.IsBuiltUp(Vector2.Zero));
    }

    [Fact]
    public void LinesThatComeBackBesideThemselvesAreCut()
    {
        // Out, around at the end, and back 3 m beside it.
        List<Vector2> line = [.. Enumerable.Range(0, 31).Select(i => new Vector2(i * 30f, 0f)), new(920, -10), new(935, 5), new(920, 15),
            .. Enumerable.Range(0, 31).Select(i => new Vector2(900f - i * 30f, 3f))];
        var pieces = Lines.Untangle(line, 6f, float.MaxValue);
        Assert.Equal(2, pieces.Count);
        Assert.Equal(line, [.. pieces[0], .. pieces[1].Skip(1)]);
        Assert.InRange(pieces[0][^1].X, 850f, 936f);

        // A ring stays whole, and so does a line that only bends.
        List<Vector2> ring = [.. Enumerable.Range(0, 25).Select(i => new Vector2(MathF.Cos(i % 24 * MathF.Tau / 24f), MathF.Sin(i % 24 * MathF.Tau / 24f)) * 20f)];
        Assert.Single(Lines.Untangle(ring, 8f, float.MaxValue));
        Assert.Single(Lines.Untangle(line[..34], 6f, float.MaxValue));
        Assert.All(Lines.Untangle(line, 6f, 400f), piece => Assert.InRange(piece.Count, 2, 15));
    }

    [Fact]
    public void FallingHeightsStayClose() =>
        Assert.Equal([10f, 8f, 8f, 5f, 1f], Lines.Falling([10f, 7f, 9f, 5f, 1f], [1f, 1f, 1f, 1f, 1f]));

    /// <summary>A bridge goes over the street and the railway below it, in one piece with the road that it belongs to.</summary>
    [Fact]
    public void BridgesGoOverWhatTheyCross()
    {
        MapWay Way(string name, string value, Vector2[] points, params (string Name, string Value)[] tags) => new(Tags([(name, value), .. tags]), [.. points]);
        var bridge = (("bridge", "yes"), ("layer", "1"));
        var ways = new List<MapWay>
        {
            Way("highway", "primary", [new Vector2(-300, 0), new Vector2(-40, 0)], ("name", "Over")),
            Way("highway", "primary", [new Vector2(-40, 0), new Vector2(90, 0)], ("name", "Over"), bridge.Item1, bridge.Item2),
            Way("highway", "primary", [new Vector2(90, 0), new Vector2(300, 0)], ("name", "Over")),
            Way("highway", "residential", [new Vector2(0, -200), new Vector2(0, 200)], ("name", "Under")),
            Way("highway", "residential", [new Vector2(102, -200), new Vector2(102, 200)], ("name", "Beyond")),
            Way("railway", "rail", [new Vector2(50, -200), new Vector2(50, 200)])
        };
        var (level, world) = Build(Slope(), ways, []);

        Assert.Equal(3, level.Splines.Count);
        var over = RoadPath.Create(level.Splines.Single(s => s.Name == "Over"))!;
        var under = RoadPath.Create(level.Splines.Single(s => s.Name == "Under"))!;
        var deck = Assert.Single(over.Profile.Bridges);
        // It reaches over the street that the map has beside it.
        Assert.Equal(260f, deck.From, 2f);
        Assert.InRange(deck.To, 408f, 420f);
        Assert.Empty(under.Profile.Bridges);
        Assert.True(HeightOf(over, Vector2.Zero) - HeightOf(under, Vector2.Zero) > 5.2f);
        Assert.True(HeightOf(over, new Vector2(50, 0)) - world.HeightWithoutSplines(50f, 0f) > 6.5f);
        // The ramps aren't steep.
        for (var i = 1; i < over.Rows.Length; i++)
            Assert.True(MathF.Abs(over.Rows[i].Height - over.Rows[i - 1].Height) <= 0.13f * (over.Rows[i].Distance - over.Rows[i - 1].Distance) + 0.01f, $"Steep at {over.Rows[i].Centre}.");

        static float HeightOf(RoadPath path, Vector2 at) => path.TryLocate(at, out var along, out _) ? path.At(along).Position.Y : float.NaN;
    }
}
