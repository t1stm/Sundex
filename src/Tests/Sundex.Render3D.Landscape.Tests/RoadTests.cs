using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Checks the shape of paved roads without a GPU: their mesh, the ground under them, collision and level files.</summary>
public class RoadTests
{
    private static readonly RoadDetail Hole = RoadDetail.Create(RoadDetailKind.Pothole, 30f, 1.2f) with { Depth = 0.1f, Size = 0.6f };

    private static LevelSpline Street(params RoadDetail[] details) => new()
    {
        Name = "Street", Width = 7f, BlendWidth = 4f,
        Points =
        [
            new LevelSplinePoint(new Vector3(-40f, 20f, -30f)), new LevelSplinePoint(new Vector3(0f, 21f, 0f)),
            new LevelSplinePoint(new Vector3(30f, 21f, 35f)), new LevelSplinePoint(new Vector3(70f, 24f, 30f))
        ],
        Road = RoadProfile.Street with
        {
            Details = details,
            Stretches = [new RoadStretch(60f, 80f, 0f, null), new RoadStretch(20f, 28f, null, 4f)]
        }
    };

    private static (World World, Level Level) Stamped(LevelSpline spline)
    {
        var level = new Level { Generator = LevelGenerator.Flat, Bounds = new LevelBounds(new Vector2i(-4, -4), new Vector2i(4, 4)) };
        level.Splines.Add(spline);
        var world = new World(level);
        SplineLayers.Change(level, spline, spline, SplineStampPlace.Top, []);
        world.Roads.Sync(level);
        return (world, level);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Locate_FindsTheNearestPlace_AlongAWindingRoad(bool closed)
    {
        // Long enough for many blocks of rows, and winding, so that the nearest one isn't always the obvious one.
        var points = new List<LevelSplinePoint>();
        for (var i = 0; i < 24; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 24f);
            var radius = i % 2 == 0 ? 150f : 95f;
            points.Add(new LevelSplinePoint(new Vector3(cos * radius, 0f, sin * radius)));
        }
        var path = RoadPath.Create(Street() with { Points = points, Closed = closed, Road = RoadProfile.Street })!;

        var random = new Random(7);
        for (var n = 0; n < 500; n++)
        {
            var point = new Vector2(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) * 400f;
            var nearest = float.MaxValue;
            for (var along = 0f; along <= path.Length; along += 0.25f)
                nearest = MathF.Min(nearest, (path.Point(along, 0f).Xz - point).Length);

            var place = path.Locate(point, 0, int.MaxValue / 2);
            var at = path.Point(Math.Clamp(place.Along, 0f, path.Length), 0f).Xz;

            Assert.True((at - point).Length <= nearest + 0.25f, $"{point}: found a place {(at - point).Length} m away, but one is {nearest} m away");
        }
    }

    [Fact]
    public void HeightNow_LeavesOutSplines_UntilTheirGroundIsComposed()
    {
        var (world, level) = Stamped(Street());
        var middle = new Vector2(0f, 0f);

        Assert.Equal(world.HeightWithoutSplines(middle.X, middle.Y), world.HeightNow(middle.X, middle.Y, float.MaxValue));
        Assert.Null(level.TryGetLoadedChunk(Vector2i.Zero));

        var exact = world.HeightAt(middle.X, middle.Y);
        for (var z = -1; z <= 1; z++)
        for (var x = -1; x <= 1; x++) level.TryGetChunk(new Vector2i(x, z));

        Assert.Equal(exact, world.HeightNow(middle.X, middle.Y, float.MinValue), 0.01f);
    }

    [Fact]
    public void Mesh_HasNoGapsInTheRoadway_AndFacesOutwards()
    {
        var path = RoadPath.Create(Street(Hole, RoadDetail.Create(RoadDetailKind.Crosswalk, 50f, 0f)))!;
        var mesh = new RoadMesh(RoadLayout.Alone(path));

        // Every edge inside the roadway belongs to two triangles, whatever vertices they use for it.
        var edges = new Dictionary<(Vector3i, Vector3i), int>();
        for (var i = 0; i < mesh.Indices.Length; i += 3)
        {
            var (a, b, c) = (mesh.Vertices[mesh.Indices[i]], mesh.Vertices[mesh.Indices[i + 1]], mesh.Vertices[mesh.Indices[i + 2]]);
            var normal = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            if (normal.Length > 1e-5f)
                // A curb that fades out ends in a flat sliver that still faces the road.
                Assert.True(Vector3.Dot(Vector3.Normalize(normal), Vector3.Normalize(a.Normal + b.Normal + c.Normal)) > -0.1f, $"A triangle at {a.Position} faces inwards.");
            if (MathF.Max(MathF.Abs(a.Side), MathF.Max(MathF.Abs(b.Side), MathF.Abs(c.Side))) > path.HalfWidth + 1e-3f ||
                a.Part + b.Part + c.Part > 0f) continue;
            foreach (var (from, to) in (ReadOnlySpan<(RoadVertex, RoadVertex)>)[(a, b), (b, c), (c, a)])
            {
                if (OnRim(from, to)) continue;
                var (x, y) = (Key(from.Position), Key(to.Position));
                var key = Compare(x, y) < 0 ? (x, y) : (y, x);
                edges[key] = edges.GetValueOrDefault(key) + 1;
            }
        }
        Assert.True(edges.Count > 1000);
        Assert.All(edges, e => Assert.Equal(2, e.Value));

        bool OnRim(in RoadVertex a, in RoadVertex b) =>
            MathF.Abs(a.Side) > path.HalfWidth - 1e-3f && MathF.Abs(b.Side) > path.HalfWidth - 1e-3f ||
            a.Along < 1e-3f && b.Along < 1e-3f || a.Along > path.Length - 1e-3f && b.Along > path.Length - 1e-3f;
        static Vector3i Key(Vector3 p) => new((int)MathF.Round(p.X * 500f), (int)MathF.Round(p.Y * 500f), (int)MathF.Round(p.Z * 500f));
        static int Compare(Vector3i a, Vector3i b) => (a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z));
    }

    [Fact]
    public void TheGround_StaysUnderTheRoad_AndMeetsItsSides()
    {
        var (world, _) = Stamped(Street(Hole));
        var path = world.Roads.Roads[0].Path;
        for (var along = 0f; along <= path.Length; along += 0.7f)
        {
            for (var side = -path.CoverAt(false, along) + 0.02f; side < path.CoverAt(true, along); side += 0.35f)
            {
                var surface = path.Point(along, side);
                var ground = Terrain(world, surface.X, surface.Z);
                // Gravel shoulders run out into the ground.
                if (MathF.Abs(side) <= path.HalfWidth || path.Profile.SidewalkAt(side > 0f, along) > 0.5f)
                    Assert.True(ground < surface.Y + 0.02f, $"Ground {ground - surface.Y:F3} m above the road at {along:F1} m, {side:F1} m across.");
                var off = world.HeightAt(surface.X, surface.Z) - MathF.Max(surface.Y, ground);
                Assert.True(MathF.Abs(off) < 0.04f, $"The height is {off:F3} m off at {along:F1} m, {side:F2} m across.");
            }
            if (path.Profile.SidewalkAt(true, along) < 1.9f || along < 2f || along > path.Length - 2f) continue;
            var edge = path.Point(along, path.CoverAt(true, along));
            // It lies a little lower where a sidewalk widens.
            Assert.InRange(Terrain(world, edge.X, edge.Z) - edge.Y, -0.18f, 0.02f);
        }
    }

    // The ground without the roads.
    private static float Terrain(World world, float x, float z)
    {
        var (ix, iz) = ((int)MathF.Floor(x), (int)MathF.Floor(z));
        var (fx, fz) = (x - ix, z - iz);
        var (a, b, c, d) = (world.EvalHeight(ix, iz), world.EvalHeight(ix + 1, iz), world.EvalHeight(ix, iz + 1), world.EvalHeight(ix + 1, iz + 1));
        return fx + fz < 1f ? a + (b - a) * fx + (c - a) * fz : d + (c - d) * (1f - fx) + (b - d) * (1f - fz);
    }

    [Fact]
    public void TheGround_StaysUnderASteepBend_AndUnderTheRoadItCrosses()
    {
        var steep = Street() with
        {
            Points =
            [
                new LevelSplinePoint(new Vector3(-60f, 4f, -20f)), new LevelSplinePoint(new Vector3(0f, 22f, 20f)),
                new LevelSplinePoint(new Vector3(50f, 5f, -40f))
            ],
            Road = RoadProfile.Street
        };
        var (world, level) = Stamped(steep);
        var crossing = Street() with
        {
            Id = Guid.NewGuid(), Points = [new LevelSplinePoint(new Vector3(-40f, 6f, 50f)), new LevelSplinePoint(new Vector3(-10f, 9f, -50f))], Road = RoadProfile.Street
        };
        level.Splines.Add(crossing);
        SplineLayers.Change(level, crossing, crossing, SplineStampPlace.Top, []);
        world.Roads.Sync(level);
        foreach (var road in world.Roads.Roads)
            for (var along = 0f; along <= road.Path.Length; along += 0.7f)
            for (var side = -road.Path.CoverAt(false, along) + 0.02f; side < road.Path.CoverAt(true, along); side += 0.35f)
            {
                var surface = road.Path.Point(along, side);
                var ground = Terrain(world, surface.X, surface.Z);
                Assert.True(ground < world.Roads.Raise(surface.X, surface.Z, float.MinValue) + 0.03f, $"Ground {ground - surface.Y:F3} m above {road.Spline.Name} at {along:F1} m, {side:F1} m across.");
            }
    }

    [Fact]
    public void Potholes_AreFelt()
    {
        var (world, level) = Stamped(Street(Hole));
        var path = world.Roads.Roads[0].Path;
        using var physics = new LevelPhysics(world, _ => throw new NotSupportedException());
        var hole = path.Point(Hole.Along, Hole.Side);
        physics.Update(0f, [hole]);

        var beside = path.Point(Hole.Along, -Hole.Side);
        Assert.InRange(Floor(beside) - Floor(hole), 0.09f, 0.11f);
        Assert.InRange(Floor(hole) - hole.Y, -0.01f, 0.01f);
        Assert.InRange(Floor(path.Point(40f, 4.5f)) - path.Point(40f, 4.5f).Y, -0.01f, 0.01f);

        // Without the pothole the road is whole again.
        level.Splines[0] = level.Splines[0] with { Road = level.Splines[0].Road! with { Details = [] } };
        world.Roads.Sync(level);
        physics.Update(0f, [hole]);
        Assert.InRange(Floor(beside) - Floor(hole), -0.01f, 0.01f);

        float Floor(Vector3 at)
        {
            Assert.True(physics.Physics.CastRay(new Vector3d(at.X, at.Y + 1f, at.Z), new Vector3(0f, -3f, 0f), out var hit));
            return (float)hit.Point.Y;
        }
    }

    [Fact]
    public void Roads_SurviveSavingAndLoading()
    {
        var street = Street(Hole with { Scattered = true, Rotation = 30f, Stretch = 1.5f });
        var (_, level) = Stamped(street with { Road = street.Road! with { Bridges = [new RoadBridge(-50f, 12.5f), new RoadBridge(90f, 110f)] } });
        var folder = Directory.CreateTempSubdirectory("sundex-road").FullName;
        try
        {
            LevelFile.Save(level, folder);
            var (saved, loaded) = (level.Splines[0].Road!, LevelFile.Load(folder).Splines[0].Road!);
            Assert.Equal(saved.Details, loaded.Details);
            Assert.Equal(saved.Stretches, loaded.Stretches);
            Assert.Equal(saved.Bridges, loaded.Bridges);
            Assert.Equal(saved.Lanes, loaded.Lanes);
            Assert.Equal(saved with { Lanes = [], Details = [], Stretches = [], Bridges = [] }, loaded with { Lanes = [], Details = [], Stretches = [], Bridges = [] });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>From far away roads are strips in square tiles, which together hold each road once and all of it.</summary>
    [Fact]
    public void FarRoads_AreWholeAcrossTheirTiles_WithTheWideOnesFirst()
    {
        LevelSpline Straight(string name, float width, float z) => new()
        {
            Name = name, Width = width, Road = RoadProfile.Country, Points = [new(new Vector3(-700f, 4f, z)), new(new Vector3(1500f, 4f, z + 30f))]
        };
        var (wide, narrow) = (Straight("Wide", 8f, 100f), Straight("Narrow", 4f, 300f));
        var (all, onlyWide) = (0f, 0f);
        for (var tile = -1; tile <= 1; tile++)
        {
            var mesh = FarRoads.Build([(wide, default), (narrow, default)], new Vector2(tile * 1024f, 0f), null);
            for (var i = 0; i < mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (mesh.Vertices[mesh.Indices[i]].Position, mesh.Vertices[mesh.Indices[i + 1]].Position, mesh.Vertices[mesh.Indices[i + 2]].Position);
                var area = Vector3.Cross(b - a, c - a).Length * 0.5f;
                all += area;
                if (i < mesh.WideIndices) onlyWide += area;
            }
        }
        var length = MathF.Sqrt(2200f * 2200f + 30f * 30f);
        Assert.InRange(onlyWide / (length * 8f), 0.995f, 1.005f);
        Assert.InRange(all / (length * 12f), 0.995f, 1.005f);
    }
}
