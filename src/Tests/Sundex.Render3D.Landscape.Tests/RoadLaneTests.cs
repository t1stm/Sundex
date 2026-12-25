using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Import;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Checks the lanes of roads, how they go on from road to road, and the ways through junctions.</summary>
public class RoadLaneTests
{
    private const RoadLaneDirection Forward = RoadLaneDirection.Forward;
    private const RoadLaneDirection Backward = RoadLaneDirection.Backward;

    private static RoadLane Car(RoadLaneDirection direction, RoadTurns turns = RoadTurns.None) => new(RoadLaneKind.Car, direction, Turns: turns);

    private static LevelSpline Road(string name, RoadLane[] lanes, params Vector2[] points) => new()
    {
        Name = name, Width = RoadLanes.WidthOf(lanes), BlendWidth = 4f, Road = RoadProfile.Country with { Lanes = lanes },
        Points = Array.ConvertAll(points, p => new LevelSplinePoint(new Vector3(p.X, 24f, p.Y)))
    };

    private static (Level Level, World World) Build(params LevelSpline[] roads)
    {
        var level = new Level { Generator = LevelGenerator.Flat, Bounds = new LevelBounds(new Vector2i(-6, -6), new Vector2i(6, 6)) };
        var world = new World(level);
        foreach (var road in roads)
        {
            level.Splines.Add(road);
            SplineLayers.Change(level, road, road, SplineStampPlace.Top, []);
        }
        world.Roads.Sync(level);
        return (level, world);
    }

    private static Road Of(World world, LevelSpline spline) => world.Roads.Roads.Single(r => r.Spline.Id == spline.Id);

    private static RoadLane[] TwoAndTwo => RoadLanes.Even(4);
    private static RoadLane[] OneWay(int count) => RoadLanes.Even(count, oneWay: true);

    [Fact]
    public void Lanes_SurviveBeingWritten()
    {
        foreach (var lane in (ReadOnlySpan<RoadLane>)
                 [
                     Car(Backward), new(RoadLaneKind.Bus, Forward, 3.5f, RoadTurns.Left | RoadTurns.Through, RoadLine.Solid), new(RoadLaneKind.Bike, RoadLaneDirection.Both, 1.35f, RoadTurns.UTurn),
                     new(RoadLaneKind.Median, Forward, 0.8f, Line: RoadLine.None), new(RoadLaneKind.Parking, Backward, 2.2f, RoadTurns.Right, RoadLine.Double)
                 ])
            Assert.Equal(lane, RoadLanes.Read(RoadLanes.Write(lane), "Road"));
        Assert.Throws<InvalidDataException>(() => RoadLanes.Read("forward 3 sideways", "Road"));
        Assert.Throws<InvalidDataException>(() => RoadLanes.Read("7", "Road") is { Width: > 0f } ? RoadLanes.Read("forward nan", "Road") : default);
        RoadLane[] lanes = [Car(Backward) with { Line = RoadLine.Double }, Car(Backward), Car(Forward, RoadTurns.Right)];
        Assert.Equal(lanes, RoadLanes.Turned(RoadLanes.Turned(lanes)));
    }

    [Fact]
    public void LinesBetweenLanes_FollowFromThem()
    {
        Assert.Equal(RoadLine.Dashed, RoadLanes.LineAfter(RoadLanes.Even(2), 0));
        Assert.Equal(RoadLine.Double, RoadLanes.LineAfter(TwoAndTwo, 1));
        Assert.Equal(RoadLine.Dashed, RoadLanes.LineAfter(TwoAndTwo, 0));
        Assert.Equal(RoadLine.Solid, RoadLanes.LineAfter([Car(Backward), Car(Backward), Car(Forward)], 1));
        Assert.Equal(RoadLine.Dashed, RoadLanes.LineAfter(OneWay(3), 1));
        Assert.Equal(RoadLine.Solid, RoadLanes.LineAfter([Car(Forward), new(RoadLaneKind.Bus, Forward)], 0));
        Assert.Equal(RoadLine.None, RoadLanes.LineAfter(OneWay(2), 1));
    }

    /// <summary>Where the number of lanes changes, those that go on meet, and one that's new begins at nothing.</summary>
    [Fact]
    public void LanesGoOn_WhereTheirNumberChanges()
    {
        var (two, three) = (Road("Two", RoadLanes.Even(2), new(-100, 0), new(0, 0)), Road("Three", [Car(Backward), Car(Backward), Car(Forward)], new(0, 0), new(100, 0)));
        var (_, world) = Build(two, three);
        var (a, b) = (Of(world, two).Layout.EdgesAt(100f), Of(world, three).Layout.EdgesAt(0f));
        Assert.Equal(a.Left, b.Left, 0.01f);
        Assert.Equal(a.Right, b.Right, 0.01f);
        // The road that only goes on stays as it is, and the third lane grows out of it.
        Assert.Equal(6.5f, b.Right - b.Left, 0.01f);
        Assert.Equal(9.75f, Of(world, three).Layout.EdgesAt(60f) is var there ? there.Right - there.Left : 0f, 0.01f);
        // A road drawn the other way is no different.
        var turned = Road("Three", RoadLanes.Turned(three.Road!.Lanes), new(100, 0), new(0, 0));
        (_, world) = Build(two, turned);
        var c = Of(world, turned).Layout.EdgesAt(100f);
        Assert.Equal((-b.Right, -b.Left), c);
    }

    private static readonly RoadLane Emergency = new(RoadLaneKind.Emergency, Forward, 2.5f);

    /// <summary>
    ///     Before an exit a motorway gets another lane. The lanes for going on run straight past it, the new one grows out at
    ///     their side and leads into the ramp, and the lane for emergencies goes around it.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ExitLanes_LeaveTheOthersInPlace(bool withEmergency, bool isTurned)
    {
        RoadLane[] two = withEmergency ? [.. OneWay(2), Emergency] : OneWay(2), three = withEmergency ? [.. OneWay(3), Emergency] : OneWay(3);
        var before = Road("Before", two, new(-300, 0), new(-150, 0), new(0, 0));
        var exit = Road("Exit", three, new(0, 0), new(80, 0));
        if (isTurned) exit = Road("Exit", RoadLanes.Turned(three), new(80, 0), new(0, 0));
        var after = Road("After", two, new(80, 0), new(200, 0), new(400, 0));
        var ramp = Road("Ramp", OneWay(1), new(80, 0), new(140, 6), new(200, 30));
        List<LevelSpline> roads = [before, exit, after, ramp];
        RoadAlignment.LineUp(roads);
        var side = isTurned ? -1f : 1f;
        Assert.Equal(withEmergency ? 1.25f : 0f, roads[0].Road!.Offset, 0.001f);
        Assert.Equal((withEmergency ? 1.25f : 0f) + 1.625f, roads[1].Road!.Offset * side, 0.001f);
        Assert.Equal(roads[0].Road!.Offset, roads[2].Road!.Offset, 0.001f);
        Assert.Equal(0f, roads[3].Road!.Offset);

        var (level, world) = Build([.. roads]);
        // The left edge and the line between the two lanes, all the way.
        foreach (var (spline, from, to) in ((LevelSpline, float, float)[])[(roads[0], 0f, 300f), (roads[1], 0f, 80f), (roads[2], 0f, 320f)])
        {
            var road = Of(world, spline);
            var turned = isTurned && spline == roads[1];
            var last = road.Path.LaneEdges.Length - 1;
            for (var along = from; along <= to; along += 5f)
            foreach (var edge in (ReadOnlySpan<int>)[0, 1, 2])
                Assert.Equal(-3.25f + 3.25f * edge, road.Path.PointAt(along, EdgeAt(road, turned ? last - edge : edge, along)).Y, 0.02f);
        }
        // The new lane begins at nothing and is as wide as the others before the exit, where the ramp takes it.
        var there = Of(world, roads[1]);
        Assert.Equal(0f, WidthOf(0f), 0.02f);
        Assert.Equal(3.25f, WidthOf(75f), 0.02f);
        var (left, _) = Of(world, roads[3]).Layout.EdgesAt(0f);
        Assert.Equal(3.25f, Of(world, roads[3]).Path.PointAt(0f, left).Y, 0.1f);

        // And it's all there after saving.
        var folder = Directory.CreateTempSubdirectory("sundex-lanes").FullName;
        LevelFile.Save(level, folder);
        Assert.Equal(level.Splines.Select(s => s.Road!.Offset), LevelFile.Load(folder).Splines.Select(s => s.Road!.Offset));
        Directory.Delete(folder, true);

        float WidthOf(float x)
        {
            var (first, along) = isTurned ? (there.Path.LaneEdges.Length - 4, 80f - x) : (2, x);
            return EdgeAt(there, first + 1, along) - EdgeAt(there, first, along);
        }
    }

    private static float EdgeAt(Road road, int edge, float along)
    {
        var (start, finish) = (road.Layout.Start, road.Layout.Finish);
        var end = along < road.Path.Length * 0.5f ? start : finish;
        var own = road.Path.LaneEdges[edge];
        return end.Edges is { } to ? float.Lerp(own, to[edge], RoadProfile.Smooth(1f - MathF.Min(along, road.Path.Length - along) / end.Taper)) : own;
    }

    /// <summary>A road can be led to any lane of the one that it ends on.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Ramps_TakeTheLaneThatWasChosen(int lane)
    {
        var main = Road("Main", OneWay(3), new(-150, 0), new(150, 0));
        var ramp = Road("Ramp", OneWay(1), new(-100, 40), new(-40, 14), new(0, 2));
        ramp = ramp with { Road = ramp.Road! with { FinishOn = new LanePlace(main.Id, lane) } };
        var (level, world) = Build(main, ramp);
        var road = Of(world, ramp);
        var (left, right) = road.Layout.EdgesAt(road.Path.Length);
        var (at, cos) = (road.Path.PointAt(road.Path.Length, 0f), road.Path.PlaceAt(road.Path.Length, 0f).Direction.X);
        Assert.Equal(-4.875f + 3.25f * lane, at.Y + left * cos, 0.45f);
        Assert.Equal(-1.625f + 3.25f * lane, at.Y + right * cos, 0.45f);
        var folder = Directory.CreateTempSubdirectory("sundex-lanes").FullName;
        LevelFile.Save(level, folder);
        Assert.Equal(new LanePlace(main.Id, lane), LevelFile.Load(folder).Splines[1].Road!.FinishOn);
        Directory.Delete(folder, true);
    }

    /// <summary>An end put down near a lane of another road goes onto it and runs along it. One put down elsewhere lets go.</summary>
    [Theory]
    [InlineData(5f, 2)]
    [InlineData(-1f, 1)]
    [InlineData(-4f, 0)]
    public void Ends_SnapToTheLaneUnderThem(float at, int lane)
    {
        var main = Road("Main", [.. OneWay(3), Emergency], new(-150, 0), new(150, 0));
        var ramp = Road("Ramp", OneWay(1), new(0, at), new(60, at + 12), new(120, at + 40));
        var (_, world) = Build(main);
        var there = RoadAlignment.Attach(world.Roads, ramp, atStart: true);
        Assert.Equal(new LanePlace(main.Id, lane), there.Road!.StartOn);
        Assert.Equal(-6.125f + 1.625f + 3.25f * lane, there.Points[0].Position.Z, 0.02f);
        Assert.Equal(0f, there.Points[0].TangentOut.Z, 0.001f);
        Assert.True(there.Points[0].TangentOut.X > 10f);
        Assert.Equal(main.Id, RoadAlignment.Along(world.Roads, there, atStart: true)!.Spline.Id);

        LevelSplinePoint[] moved = [there.Points[0] with { Position = new Vector3(0f, 24f, 30f) }, .. there.Points.Skip(1)];
        var away = RoadAlignment.Attach(world.Roads, there with { Points = moved }, atStart: true);
        Assert.Null(away.Road!.StartOn);
        Assert.Equal(new LevelSplinePoint(moved[0].Position), away.Points[0]);

        // Near the end of a road that goes on as this one, all of it.
        var next = RoadAlignment.Attach(world.Roads, Road("Next", OneWay(3), new(151, 1), new(250, 0)), atStart: true);
        Assert.Null(next.Road!.StartOn);
        Assert.Equal(new Vector2(150f, 0f), next.Points[0].Position.Xz);
        // Across a road there's no lane to take.
        Assert.Null(RoadAlignment.Attach(world.Roads, Road("Side", OneWay(1), new(0, 2), new(0, 90)), atStart: true).Road!.StartOn);
    }

    /// <summary>Ramps that maps draw from the middle of a motorway start on its outer lane, on whichever side they leave it.</summary>
    [Theory]
    [InlineData(1f, 4.875f)]
    [InlineData(-1f, 1.625f)]
    public void ImportedRamps_StartOnTheirLane(float side, float middle)
    {
        List<LevelSpline> roads =
        [
            Road("Before", OneWay(3), new(-200, 0), new(0, 0)), Road("After", OneWay(2), new(0, 0), new(200, 0)),
            Road("Ramp", OneWay(1), new(0, 0), new(40, 5 * side), new(100, 20 * side))
        ];
        RoadAlignment.LineUp(roads);
        RoadAlignment.AttachRamps(roads);
        Assert.Equal(middle, roads[2].Points[0].Position.Z * side, 0.1f);
        Assert.Equal(20f * side, roads[2].Points[^1].Position.Z, 0.01f);
        var (_, world) = Build([.. roads]);
        // The two start side by side, and neither goes over into the other's lanes.
        var (main, ramp) = (Of(world, roads[1]), Of(world, roads[2]));
        foreach (var along in (ReadOnlySpan<float>)[0f, 10f, 20f, 40f])
        {
            var (inner, outer) = (Edge(ramp, along, -side), Edge(main, along, side));
            Assert.True((inner - outer) * side > -0.6f, $"{inner} and {outer} at {along}");
        }

        static float Edge(Road road, float along, float side)
        {
            var (left, right) = road.Layout.EdgesAt(along);
            return road.Path.PointAt(along, side > 0f ? right : left).Y;
        }
    }

    /// <summary>A lane that's added, widened or removed moves nothing between it and the other side of the road.</summary>
    [Fact]
    public void ChangedLanes_LeaveTheOthersInPlace()
    {
        var road = Road("Main", OneWay(2), new(0, 0), new(100, 0));
        road = road with { Road = road.Road! with { Details = [RoadDetail.Create(RoadDetailKind.Pothole, 20f, -1f)] } };
        var three = LaneTool.WithLanes(road, LaneTool.Doubled(road.Road.Lanes, 1), 2);
        Assert.Equal((9.75f, 1.625f), (three.Width, three.Road!.Offset));
        Assert.Equal(-1f, three.Road.Details[0].Side + three.Road.Offset, 0.001f);
        Assert.Equal(20f, three.Road.Details[0].Along, 0.01f);
        var wider = LaneTool.WithLanes(three, [three.Road.Lanes[0] with { Width = 4.25f }, .. three.Road.Lanes.Skip(1)], 0);
        Assert.Equal(1.125f, wider.Road!.Offset, 0.001f);
        Assert.Equal(0f, LaneTool.WithLanes(three, LaneTool.Without(three.Road.Lanes, 2), 2).Road!.Offset, 0.001f);

        // Both ways, on the right of each, and away again.
        var street = LaneTool.WithEmergencyLanes(Road("Street", TwoAndTwo, new(0, 0), new(100, 0)), true, out var moved);
        Assert.Equal((RoadLaneKind.Emergency, Backward, RoadLaneKind.Emergency, Forward),
            (street.Road!.Lanes[0].Kind, street.Road.Lanes[0].Direction, street.Road.Lanes[^1].Kind, street.Road.Lanes[^1].Direction));
        Assert.Equal((0f, 1, 4), (street.Road.Offset, moved(0), moved(3)));
        var plain = LaneTool.WithEmergencyLanes(street, false, out moved);
        Assert.Equal(TwoAndTwo, plain.Road!.Lanes);
        Assert.Equal((-1, 0, 3, -1), (moved(0), moved(1), moved(4), moved(5)));
        // Roads that end on its lanes stay on them.
        var ramp = Road("Ramp", OneWay(2), new(0, 0), new(100, 0));
        ramp = ramp with { Road = ramp.Road! with { FinishOn = new LanePlace(street.Id, 3) } };
        Assert.Equal(new LanePlace(street.Id, 2), LaneTool.FollowLanes(ramp, street.Id, moved).Road!.FinishOn);
        Assert.Equal(new LanePlace(street.Id, 1), LaneTool.FollowLanes(ramp, street.Id, i => 5 - i).Road!.FinishOn);
        Assert.Null(LaneTool.FollowLanes(ramp, street.Id, _ => -1).Road!.FinishOn);
        Assert.Same(ramp, LaneTool.FollowLanes(ramp, Guid.NewGuid(), _ => -1));
    }

    /// <summary>A motorway is all the pieces under its name, one after the other, and not its ramps.</summary>
    [Fact]
    public void WholeRoads_AreFollowedFromPieceToPiece()
    {
        LevelSpline[] roads =
        [
            Road("Struma", OneWay(2), new(0, 0), new(100, 0)), Road("Struma", OneWay(3), new(100, 0), new(200, 0)), Road("Struma", OneWay(2), new(200, 0), new(300, 0)),
            Road("Ramp", OneWay(1), new(200, 0), new(300, 40)), Road("Other", OneWay(2), new(300, 0), new(400, 0)), Road("Struma", OneWay(2), new(300, 20), new(0, 20))
        ];
        foreach (var from in roads[..3]) Assert.Equal(roads[..3].Select(r => r.Id).Order(), LaneTool.WholeRoad(roads, from).Select(r => r.Id).Order());
    }

    /// <summary>Where a road parts into two carriageways, each takes the lanes that run its way.</summary>
    [Fact]
    public void Carriageways_TakeTheLanesOfTheRoadThatParts()
    {
        var main = Road("Main", [Car(Backward), Car(Backward), Car(Backward), Car(Forward), Car(Forward)], new(-100, 0), new(0, 0));
        var there = Road("There", OneWay(2), new(0, 0), new(30, 8), new(120, 10));
        var back = Road("Back", OneWay(1), new(120, -10), new(30, -8), new(0, 0));
        var (_, world) = Build(main, there, back);
        var (left, right) = Of(world, there).Layout.EdgesAt(0f);
        Assert.Equal(1.625f, left, 0.1f);
        Assert.Equal(8.125f, right, 0.1f);
        var (backLeft, backRight) = Of(world, back).Layout.EdgesAt(Of(world, back).Path.Length);
        // Seen the other way.
        Assert.Equal(-1.625f, backLeft, 0.1f);
        Assert.Equal(8.125f, backRight, 0.1f);

        var joint = Assert.Single(Of(world, main).Junctions);
        Assert.True(joint.IsJoint);
        Assert.Equal(2, joint.Connections.Count(c => c.To.Ref.Road == there.Id));
        // All three lanes the other way are reached, two of them by changing over.
        Assert.Equal(3, joint.Connections.Count(c => c.From.Ref.Road == back.Id && c.To.Ref.Road == main.Id));
        Assert.Equal(2, joint.Connections.Count(c => c.ByChange));

        // Carriageways that leave each other at a wide angle are still the two halves of one road.
        there = there with { Points = Array.ConvertAll<Vector2, LevelSplinePoint>([new(0, 0), new(22, 12), new(120, 16)], p => new LevelSplinePoint(new Vector3(p.X, 24f, p.Y))) };
        back = back with { Points = Array.ConvertAll<Vector2, LevelSplinePoint>([new(120, -16), new(22, -12), new(0, 0)], p => new LevelSplinePoint(new Vector3(p.X, 24f, p.Y))) };
        (_, world) = Build(main, there, back);
        joint = Assert.Single(Of(world, main).Junctions);
        Assert.True(joint.IsJoint);
        Assert.DoesNotContain(joint.Connections, c => c.From.Ref.Road == back.Id && c.To.Ref.Road == there.Id);
    }

    /// <summary>A ramp takes the outer lane of the road that it runs into.</summary>
    [Fact]
    public void Ramps_TakeTheOuterLane()
    {
        var main = Road("Main", OneWay(3), new(-150, 0), new(150, 0));
        var ramp = Road("Ramp", OneWay(1), new(-100, 40), new(-40, 14), new(0, 2));
        var (_, world) = Build(main, ramp);
        var road = Of(world, ramp);
        var (left, right) = road.Layout.EdgesAt(road.Path.Length);
        var (at, way) = (road.Path.PointAt(road.Path.Length, 0f), road.Path.PlaceAt(road.Path.Length, 0f).Direction);
        var cos = way.X;
        Assert.InRange(at.Y + left * cos, 1.2f, 2.1f);
        Assert.InRange(at.Y + right * cos, 4.4f, 5.4f);
    }

    /// <summary>At a crossing every lane leads somewhere sensible, and no two of a road cross.</summary>
    [Fact]
    public void WaysThroughACrossing_FollowTheLanes()
    {
        var main = Road("Main", [Car(Backward), Car(Backward), Car(Forward, RoadTurns.Left), Car(Forward), Car(Forward, RoadTurns.Right | RoadTurns.Through)], new(-120, 0), new(0, 0));
        var on = Road("On", TwoAndTwo, new(0, 0), new(120, 0));
        var side = Road("Side", RoadLanes.Even(2), new(0, -100), new(0, 0), new(0, 100));
        var (_, world) = Build(main, on, side);
        var junction = Assert.Single(Of(world, side).Junctions);
        Assert.False(junction.IsJoint);
        Assert.Equal(4, junction.Arms.Length);
        var ways = junction.Connections.Where(c => c.From.Ref.Road == main.Id && !c.ByChange).ToList();
        Assert.Equal([(2, RoadTurns.Left), (3, RoadTurns.Through), (4, RoadTurns.Through), (4, RoadTurns.Right)], ways.Select(w => (w.From.Ref.Lane, w.Turn)).OrderBy(w => w.Lane).ThenBy(w => w.Turn));
        // Left is towards -Z when driving along +X, on the right side of that road.
        var left = ways.Single(w => w.Turn == RoadTurns.Left);
        Assert.Equal((side.Id, 0, false), (left.To.Ref.Road, left.To.Ref.Lane, left.To.Ref.Forward));
        Assert.True(left.D.Y < -4f && left.D.X > 0f);
        Assert.Equal([2, 3], ways.Where(w => w.Turn == RoadTurns.Through).Select(w => w.To.Ref.Lane).Order());
        // Every lane that leads away is reached.
        foreach (var arm in junction.Arms)
        foreach (var port in arm.Out)
            Assert.Contains(junction.Connections, c => c.To.Ref == port.Ref);
        foreach (var arm in junction.Arms)
        {
            var own = junction.Connections.Where(c => arm.In.Any(p => p.Ref == c.From.Ref) && !c.ByChange).ToArray();
            for (var a = 0; a < own.Length; a++)
            for (var b = a + 1; b < own.Length; b++)
                if (own[a].From.Ref != own[b].From.Ref && own[a].To.Ref != own[b].To.Ref) Assert.False(Cross(own[a], own[b]), $"{own[a].From.Ref.Lane} to {own[a].Turn} crosses {own[b].From.Ref.Lane} to {own[b].Turn}.");
        }

        static bool Cross(in LaneConnection a, in LaneConnection b)
        {
            const int steps = 16;
            for (var i = 0; i < steps; i++)
            for (var n = 0; n < steps; n++)
            {
                var (p, q) = (a.At((float)i / steps), a.At((i + 1f) / steps));
                var (r, s) = (b.At((float)n / steps), b.At((n + 1f) / steps));
                if (Vector2.PerpDot(q - p, r - p) * Vector2.PerpDot(q - p, s - p) < 0f && Vector2.PerpDot(s - r, p - r) * Vector2.PerpDot(s - r, q - r) < 0f) return true;
            }
            return false;
        }
    }

    [Fact]
    public void WhatWasChosenForAJunction_CountsAndIsPainted()
    {
        var main = Road("Main", TwoAndTwo, new(-120, 0), new(120, 0));
        var side = Road("Side", RoadLanes.Even(2), new(0, 0), new(0, 100));
        var (level, world) = Build(main, side);
        var road = Of(world, main);
        var plain = Assert.Single(road.Junctions);
        Assert.DoesNotContain(road.Paint, p => p.Kind is PaintKind.Bar or PaintKind.Guide or PaintKind.Arrow);
        // Only the side road gives way.
        Assert.DoesNotContain(road.Paint, p => p.Kind == PaintKind.Teeth);
        Assert.Contains(Of(world, side).Paint, p => p.Kind == PaintKind.Teeth);
        Assert.Contains(plain.Connections, c => c.From.Ref == new LaneRef(main.Id, 3, true) && c.Turn == RoadTurns.Right);

        level.Junctions.Add(new LevelJunction
        {
            Position = plain.Position + new Vector2(2f, 1f), Control = JunctionControl.Signals, GuideLines = true, Arrows = true,
            Bans = [new TurnBan(main.Id, true, side.Id, true)], Routes = [new LaneRoute(new LaneRef(side.Id, 0, false), [new LaneRef(main.Id, 1, false)])]
        });
        world.Roads.Sync(level);
        Assert.Same(road, Of(world, main));
        var chosen = Assert.Single(road.Junctions);
        Assert.Same(level.Junctions[0], chosen.Settings);
        Assert.DoesNotContain(chosen.Connections, c => c.From.Ref.Road == main.Id && c.From.Ref.Forward && c.To.Ref.Road == side.Id);
        var way = Assert.Single(chosen.Connections, c => c.From.Ref.Road == side.Id && !c.ByChange);
        Assert.Equal((new LaneRef(main.Id, 1, false), true), (way.To.Ref, way.IsChosen));
        Assert.Equal(2, road.Paint.Count(p => p.Kind == PaintKind.Bar));
        Assert.Contains(road.Paint, p => p.Kind == PaintKind.Guide);
        Assert.Contains(road.Paint, p => p is { Kind: PaintKind.Arrow, Flags: (uint)RoadTurns.Through });

        var folder = Directory.CreateTempSubdirectory("sundex-junction").FullName;
        try
        {
            LevelFile.Save(level, folder);
            var loaded = Assert.Single(LevelFile.Load(folder).Junctions);
            var saved = level.Junctions[0];
            Assert.Equal(saved.Bans, loaded.Bans);
            Assert.Equal(saved.Routes[0].From, loaded.Routes[0].From);
            Assert.Equal(saved.Routes[0].To, loaded.Routes[0].To);
            Assert.Equal(saved with { Bans = [], Routes = [] }, loaded with { Bans = [], Routes = [] });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
        level.Junctions.Clear();
        world.Roads.Sync(level);
        Assert.Null(Assert.Single(road.Junctions).Settings);
    }

    /// <summary>What a way leads over beside the roads is paved, for the wheels, the eye and the ground, whether it was chosen or not.</summary>
    [Fact]
    public void WaysBesideTheRoads_ArePaved()
    {
        var wide = Road("Wide", OneWay(6), new(2, -5.8f), new(24.4f, 16.5f), new(70, 62));
        wide = wide with { Road = wide.Road! with { Offset = 5.25f } };
        var slip = Road("Slip", OneWay(1), new(-37.9f, -6.1f), new(-27, -9.9f), new(-18.1f, -8.4f), new(-13.1f, -6.5f), new(-0.2f, 0.2f));
        var (level, world) = Build(wide, slip);
        var junction = Assert.Single(Of(world, slip).Junctions);
        var before = Of(world, slip).Layout;
        Assert.NotEmpty(junction.Connections);
        AssertPaved(world, junction.Connections);

        // To the lane that's furthest away.
        var from = Assert.Single(junction.Arms, a => a.SplineId == slip.Id).In[0];
        var lanes = Assert.Single(junction.Arms, a => a.SplineId == wide.Id).Out;
        var far = lanes.MaxBy(p => (p.At - from.At).LengthSquared);
        level.Junctions.Add(new LevelJunction { Position = junction.Position, Routes = [new LaneRoute(from.Ref, [far.Ref])] });
        world.Roads.Sync(level);
        junction = Assert.Single(Of(world, slip).Junctions);
        Assert.Contains(junction.Connections, c => c.IsChosen && c.To.Ref == far.Ref);
        Assert.False(before.IsSame(Of(world, slip).Layout));
        AssertPaved(world, junction.Connections);

        level.Junctions.Clear();
        world.Roads.Sync(level);
        Assert.True(before.IsSame(Of(world, slip).Layout));

        // Something chosen at the same time as the roads go.
        level.Junctions.Add(new LevelJunction { Position = junction.Position, StopLines = false });
        level.Splines.RemoveAt(0);
        world.Roads.Sync(level);
        Assert.Single(world.Roads.Roads);
    }

    private static void AssertPaved(World world, IEnumerable<LaneConnection> ways)
    {
        var roadway = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        foreach (var road in world.Roads.Roads)
        {
            var vertices = road.Mesh.Vertices;
            var indices = road.Mesh.Indices;
            for (var i = 0; i < indices.Length; i += 3)
                if ((RoadPart)vertices[indices[i]].Part is RoadPart.Roadway or RoadPart.YieldingRoadway)
                    roadway.Add((vertices[indices[i]].Position, vertices[indices[i + 1]].Position, vertices[indices[i + 2]].Position));
        }
        foreach (var way in ways)
            for (var i = 1; i < 30; i++)
            {
                var ahead = Vector2.Normalize(way.At((i + 0.5f) / 30f) - way.At((i - 0.5f) / 30f));
                foreach (var side in (ReadOnlySpan<float>)[-0.4f, 0f, 0.4f])
                {
                    var at = way.At(i / 30f) + new Vector2(-ahead.Y, ahead.X) * side * MathF.Min(way.From.Width, way.To.Width);
                    Assert.True(roadway.Exists(t => IsIn(at, t.A.Xz, t.B.Xz, t.C.Xz)), $"nothing's paved at {at}");
                    Assert.True(world.HeightAt(at.X, at.Y) > world.EvalHeight(at.X, at.Y) + 0.02f, $"the ground is over the road at {at}");
                }
            }

        static bool IsIn(Vector2 at, Vector2 a, Vector2 b, Vector2 c)
        {
            var (u, v, w) = (Cross(a, b), Cross(b, c), Cross(c, a));
            return MathF.Min(u, MathF.Min(v, w)) >= -1e-3f || MathF.Max(u, MathF.Max(v, w)) <= 1e-3f;

            float Cross(Vector2 from, Vector2 to) => (to.X - from.X) * (at.Y - from.Y) - (to.Y - from.Y) * (at.X - from.X);
        }
    }

    /// <summary>Changing lanes in the editor widens the road, and what was chosen for its junctions follows the lanes it's about.</summary>
    [Fact]
    public void EditedLanes_KeepTheirWaysThroughJunctions()
    {
        var road = Road("Road", RoadLanes.Even(2), new(0, 0), new(100, 0)) with { Width = 7f };
        Assert.Equal(3.5f, LaneTool.Fitted(road)[0].Width, 1e-4f);
        Assert.Same(road, LaneTool.WithLanes(road, LaneTool.Fitted(road)));
        var wider = LaneTool.WithLanes(road, LaneTool.Doubled(LaneTool.Fitted(road), 1));
        Assert.Equal(10.5f, wider.Width, 1e-4f);
        Assert.Equal([Backward, Forward, Forward], wider.Road!.Lanes.Select(l => l.Direction));
        Assert.Same(road, LaneTool.WithLanes(road, []));
        var bike = LaneTool.As(Car(Forward, RoadTurns.Left) with { Width = 3.5f }, RoadLaneKind.Bike);
        Assert.Equal((1.5f, RoadTurns.Left), (bike.Width, bike.Turns));
        Assert.Equal((2.2f, RoadTurns.None), (LaneTool.As(bike, RoadLaneKind.Parking) is var p ? p.Width : 0f, LaneTool.As(bike, RoadLaneKind.Parking).Turns));
        RoadLane[] marked = [Car(Backward) with { Line = RoadLine.Double }, Car(Forward), new(RoadLaneKind.Bus, Forward)];
        Assert.Equal([RoadLine.Double, RoadLine.Auto, RoadLine.Auto], LaneTool.Swapped(marked, 0, 1).Select(l => l.Line));
        Assert.Equal(marked, LaneTool.Swapped(LaneTool.Swapped(marked, 0, 2), 0, 2));

        var other = Guid.NewGuid();
        LaneRef from = new(road.Id, 1, true), to = new(other, 0, true);
        var junction = new LevelJunction { Routes = [new LaneRoute(from, [to]), new LaneRoute(to, [from]), new LaneRoute(new LaneRef(road.Id, 0, false), [])], Bans = [new TurnBan(road.Id, true, other, true)] };
        Assert.Same(junction, LaneTool.Follow(junction, other, RoadLanes.Even(1, oneWay: true), i => i));
        var moved = LaneTool.Follow(junction, road.Id, wider.Road.Lanes, i => i + 1);
        Assert.Equal(new LaneRef(road.Id, 2, true), moved.Routes[0].From);
        Assert.Equal(new LaneRef(road.Id, 2, true), Assert.Single(moved.Routes[1].To));
        // A lane that's turned round or gone takes its ways with it, rather than closing those that led there.
        Assert.Empty(LaneTool.Follow(junction, road.Id, [Car(Backward), Car(Backward)], i => i).Routes.Where(r => r.From == to || r.From == from));
        Assert.Empty(LaneTool.Follow(junction, road.Id, [], _ => -1) is var gone ? gone.Routes : []);
        Assert.Empty(gone.Bans);
        Assert.Single(junction.Bans);
        Assert.Equal(other, LaneTool.Renamed(junction, road.Id, other).Routes[0].From.Road);
    }

    /// <summary>A road that's split keeps its shape and what's on it, and its junctions go on as they were.</summary>
    [Fact]
    public void SplitRoads_KeepTheirShape()
    {
        var road = Road("Road", TwoAndTwo, new(-90, 0), new(-30, 20), new(40, -10), new(100, 30));
        var path = RoadPath.Create(road)!;
        var cut = path.PointDistances[2];
        road = road with
        {
            Road = road.Road! with
            {
                Details = [RoadDetail.Create(RoadDetailKind.Pothole, 20f, 1f), RoadDetail.Create(RoadDetailKind.Pothole, cut + 15f, 1f)],
                Stretches = [new RoadStretch(cut - 5f, cut + 5f, 0f, null)], Bridges = [new RoadBridge(5f, 10f)]
            }
        };
        Assert.Null(LaneTool.Split(road, 0));
        Assert.Null(LaneTool.Split(road, 3));
        Assert.Null(LaneTool.Split(road with { Closed = true }, 2));
        var (first, second) = LaneTool.Split(road, 2)!.Value;
        Assert.Equal(road.Id, first.Id);
        var (a, b) = (RoadPath.Create(first)!, RoadPath.Create(second)!);
        Assert.Equal(path.Length, a.Length + b.Length, 0.05f);
        for (var along = 0f; along < path.Length; along += 3f)
            Assert.True((path.At(along).Position - (along < a.Length ? a.At(along) : b.At(along - a.Length)).Position).Length < 0.05f, $"moved at {along}");
        Assert.Equal(20f, Assert.Single(first.Road!.Details).Along, 0.01f);
        Assert.Equal(15f, Assert.Single(second.Road!.Details).Along, 0.01f);
        Assert.Equal((-5f, 5f), (MathF.Round(second.Road.Stretches[0].From, 2), MathF.Round(second.Road.Stretches[0].To, 2)));
        Assert.Empty(second.Road.Bridges);
        Assert.Single(first.Road.Bridges);
        var (_, world) = Build(first, second);
        Assert.True(Assert.Single(Of(world, first).Junctions).IsJoint);
    }

    /// <summary>Ways, turns and crosswalks chosen in the editor are those that the junction then has.</summary>
    [Fact]
    public void WhatTheEditorChooses_ComesBackFromTheJunction()
    {
        var main = Road("Main", TwoAndTwo, new(-120, 0), new(120, 0));
        var side = Road("Side", RoadLanes.Even(2), new(0, -100), new(0, 100));
        var (level, world) = Build(main, side);
        var plain = Find();
        var west = plain.Arms.Single(a => a.SplineId == main.Id && a.Forward);
        Assert.Equal("W", LaneTool.DirectionOf(west));
        Assert.Equal("S", LaneTool.DirectionOf(plain.Arms.Single(a => a.SplineId == side.Id && !a.Forward)));
        const RoadTurns all = RoadTurns.Left | RoadTurns.Through | RoadTurns.Right;
        Assert.Equal((all, all), LaneTool.TurnsOf(plain, west));

        // The left lane may turn right as well, which it wouldn't by itself.
        var from = west.In[0].Ref;
        var to = plain.Connections.Single(c => c.From.Ref == west.In[1].Ref && c.Turn == RoadTurns.Right).To;
        var before = plain.Connections.Count(c => c.From.Ref == from && !c.ByChange);
        Choose(LaneTool.Toggle(plain, from, to.Ref));
        Assert.Contains(Find().Connections, c => c.From.Ref == from && c.To.Ref == to.Ref && c is { IsChosen: true, Turn: RoadTurns.Right });
        Assert.Equal(before + 1, Find().Connections.Count(c => c.From.Ref == from));
        Choose(LaneTool.Toggle(Find(), from, to.Ref));
        Assert.Equal(before, Find().Connections.Count(c => c.From.Ref == from));
        // Even back where it came from.
        var back = west.Out[0].Ref;
        Choose(LaneTool.Toggle(Find(), from, back));
        Assert.Contains(Find().Connections, c => c.From.Ref == from && c.To.Ref == back && c.Turn == RoadTurns.UTurn);

        Choose(LaneTool.ToggleTurn(plain, west, RoadTurns.Left));
        Assert.Equal((all, all & ~RoadTurns.Left), LaneTool.TurnsOf(Find(), Find().Arms.Single(a => a.SplineId == main.Id && a.Forward)));
        Assert.DoesNotContain(Find().Connections, c => c.From.Ref == from && c.Turn == RoadTurns.Left);
        var again = LaneTool.ToggleTurn(Find(), Find().Arms.Single(a => a.SplineId == main.Id && a.Forward), RoadTurns.Left);
        Assert.True(again.IsPlain);

        Assert.Null(LaneTool.CrosswalkOf(west, main.Road!));
        var crosswalk = LaneTool.NewCrosswalk(west)!.Value;
        Assert.True(crosswalk.Along + crosswalk.Size < west.Along);
        var crossed = main with { Road = main.Road! with { Details = [crosswalk] } };
        level.Splines[0] = crossed;
        SplineLayers.Change(level, crossed, crossed, SplineStampPlace.Keep, []);
        world.Roads.Sync(level);
        Assert.Equal(crosswalk.Id, LaneTool.CrosswalkOf(Find().Arms.Single(a => a.SplineId == main.Id && a.Forward), crossed.Road!)?.Id);
        Assert.Null(LaneTool.CrosswalkOf(Find().Arms.Single(a => a.SplineId == main.Id && !a.Forward), crossed.Road!));

        Assert.Equal(plain, LaneTool.Pick([plain], new Vector2(1f, 2f)));
        Assert.Null(LaneTool.Pick([plain], new Vector2(40f, 2f)));

        RoadJunction Find()
        {
            var found = new List<RoadJunction>();
            world.Roads.JunctionsNear(Vector2.Zero, 30f, found);
            return Assert.Single(found);
        }

        void Choose(LevelJunction junction)
        {
            level.Junctions.Clear();
            level.Junctions.Add(junction);
            world.Roads.Sync(level);
        }
    }

    /// <summary>Lanes of roads that don't meet are led to each other by a road between them, which others beside them widen.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LanesThatDontMeet_AreConnectedByARoad(bool isTurned)
    {
        var main = Road("Main", [.. OneWay(3)], new(-150, 0), new(0, 0));
        var next = Road("Next", [.. OneWay(2)], new(0, -1.625f), new(150, -1.625f));
        var exit = isTurned ? Road("Exit", RoadLanes.Turned(OneWay(2)), new(160, 60), new(50, 14)) : Road("Exit", OneWay(2), new(50, 14), new(160, 60));
        var (level, world) = Build(main, next, exit);

        var from = End(main, 2, leadsIn: true);
        Assert.False(from.IsLoose);
        Assert.Equal((3, 1f), (from.Number, MathF.Round(from.Way.X, 2)));
        var (left, right) = isTurned ? (1, 0) : (0, 1);
        var to = End(exit, left, leadsIn: false);
        Assert.True(to is { IsLoose: true, IsLed: false, Number: 1 });
        Assert.True(Vector2.Dot(to.Way, new Vector2(110, 46).Normalized()) > 0.99f);
        // The start of the exit's lanes can be reached. Its far end isn't a way out for the main road.
        var target = Target(from, to);
        Assert.True(target is { IsLed: false, Link: null });
        Assert.DoesNotContain(LaneConnector.TargetsOf(from, Ends(), level.Splines), t => t.End.LeadsIn);
        // Nor does anyone turn around for it.
        var back = End(next, 0, leadsIn: true);
        Assert.DoesNotContain(LaneConnector.TargetsOf(back, Ends(), level.Splines), t => t.End.Port.Ref.Road == exit.Id);

        Assert.Single(LaneConnector.Between(main, from, exit, to, all: false).Road!.Lanes);
        var link = LaneConnector.Between(main, from, exit, to, all: false);
        Assert.Equal((new LanePlace(main.Id, 2), new LanePlace(exit.Id, left)), (link.Road!.StartOn, link.Road.FinishOn));
        Assert.Equal(from.Way, link.Points[0].TangentOut.Xz.Normalized());
        level.Splines.Add(link);
        SplineLayers.Change(level, link, link, SplineStampPlace.Top, []);
        world.Roads.Sync(level);
        var built = LaneConnector.LinkOf(level.Splines, from, to)!.Value;
        Assert.Equal(new LaneRef(link.Id, 0, true), built.Lane);
        Assert.True(Target(End(main, 2, true), End(exit, left, false)).IsLed);
        // It parts from the main road in one junction, and nobody has to give way there.
        var fork = Assert.Single(Ends().Where(e => e.Port.Ref.Road == link.Id && !e.LeadsIn).Select(e => e.Junction).Distinct())!;
        Assert.Equal((3, 0), (fork.Arms.Length, fork.Arms.Count(a => a.SplineId == link.Id && a.In.Length > 0)));

        // The middle lane beside it, to the exit's lane that's left, isn't one to widen it by. The right one of both is.
        var second = LaneConnector.LinkOf(level.Splines, End(main, 1, true), End(exit, right, false));
        Assert.Null(second);
        var wide = LaneConnector.Between(main, End(main, 1, true), exit, to, all: true);
        Assert.Equal(2, wide.Road!.Lanes.Count);
        Assert.Equal((new LanePlace(main.Id, 1), new LanePlace(exit.Id, 0)), (wide.Road.StartOn, wide.Road.FinishOn));

        // The same with one lane, widened and made narrower again.
        var one = LaneConnector.Between(main, End(main, 1, true), exit, to, all: false);
        level.Splines.RemoveAll(s => s.Id == link.Id);
        level.Splines.Add(one);
        SplineLayers.Change(level, one, one, SplineStampPlace.Top, []);
        world.Roads.Sync(level);
        var beside = LaneConnector.LinkOf(level.Splines, End(main, 2, true), End(exit, right, false))!.Value;
        Assert.False(beside.HasLane);
        var widened = LaneConnector.Widened(beside, End(main, 2, true), End(exit, right, false), out _);
        Assert.Equal((2, new LanePlace(main.Id, 1), new LanePlace(exit.Id, 0)), (widened.Road!.Lanes.Count, widened.Road.StartOn, widened.Road.FinishOn));
        var used = beside with { Road = widened, Count = 2, Place = 1 };
        var narrowed = LaneConnector.Narrowed(used, End(main, 2, true), End(exit, right, false), out var moved)!;
        Assert.Equal((1, one.Road!.StartOn, one.Road.FinishOn, -1), (narrowed.Road!.Lanes.Count, narrowed.Road.StartOn, narrowed.Road.FinishOn, moved(1)));

        List<LaneEnd> Ends()
        {
            var (junctions, loose, ends) = (new List<RoadJunction>(), new List<JunctionArm>(), new List<LaneEnd>());
            Assert.True(world.Roads.JunctionsNear(Vector2.Zero, 400f, junctions, looseEnds: loose));
            LaneConnector.EndsOf(junctions, loose, ends);
            return ends;
        }

        LaneEnd End(LevelSpline road, int lane, bool leadsIn) => Ends().Where(e => e.Port.Ref.Road == road.Id && e.Port.Ref.Lane == lane && e.LeadsIn == leadsIn).MinBy(e => e.Port.At.Length);

        LaneTarget Target(LaneEnd picked, LaneEnd end) => LaneConnector.TargetsOf(picked, Ends(), level.Splines).Single(t => t.End.IsSame(end));
    }

    /// <summary>An end of a road close to that of another one goes onto it, with the picked lanes next to each other.</summary>
    [Theory]
    [InlineData(0, 0, 0f)]
    [InlineData(0, 1, 3.25f)]
    [InlineData(0, 2, 6.5f)]
    public void EndsCloseToEachOther_AreJoined(int lane, int onto, float side)
    {
        var (wide, narrow) = (Road("Wide", OneWay(3), new(-100, 0), new(0, 0)), Road("Narrow", OneWay(1), new(6, 7), new(100, 12)));
        var (_, world) = Build(wide, narrow);
        var loose = new List<JunctionArm>();
        world.Roads.JunctionsNear(Vector2.Zero, 400f, [], looseEnds: loose);
        Assert.Equal(4, loose.Count);
        var ends = new List<LaneEnd>();
        LaneConnector.EndsOf([], loose, ends);
        var from = ends.Single(e => e.LeadsIn && e.Port.Ref == new LaneRef(wide.Id, onto, true));
        var to = ends.Single(e => !e.LeadsIn && e.Port.Ref == new LaneRef(narrow.Id, lane, true));
        Assert.True(LaneConnector.Touch(from, to));
        var (moved, other) = LaneConnector.Joined(narrow, to, wide, from);
        Assert.Equal(wide, other);
        Assert.Equal(new LanePlace(wide.Id, onto), moved.Road!.StartOn);
        Assert.Equal(0f, moved.Points[0].Position.X, 0.01f);
        Assert.Equal(side - 3.25f, moved.Points[0].Position.Z, 0.01f);
        // Or the wide one goes to the narrow one.
        (moved, other) = LaneConnector.Joined(wide, from, narrow, to);
        Assert.Equal(new LanePlace(wide.Id, onto), other.Road!.StartOn);
        Assert.Null(moved.Road!.FinishOn);
        Assert.True((moved.Points[^1].Position.Xz - new Vector2(6, 7)).Length is var by && MathF.Abs(by - MathF.Abs(side - 3.25f)) < 0.1f, $"{moved.Points[^1].Position}");
    }

    [Fact]
    public void MapTags_BecomeLanes()
    {
        MapWay Way(Vector2 from, Vector2 to, params (string Name, string Value)[] tags) => new(tags.Append(("highway", "trunk")).ToDictionary(t => t.Item1, t => t.Item2), [from, to]);
        RoadLane[] Read(MapWay way, params MapWay[] others) => new LaneReader([way, .. others]).Read(way, way["oneway"] == "yes", 2, 3.25f);

        var (a, b, c) = (new Vector2(0, 0), new Vector2(100, 0), new Vector2(200, 0));
        var wide = Way(b, c, ("lanes", "5"), ("lanes:forward", "2"), ("lanes:backward", "3"), ("turn:lanes:backward", "left|through|through;right"));
        Assert.Equal([Car(Backward, RoadTurns.Through | RoadTurns.Right), Car(Backward, RoadTurns.Through), Car(Backward, RoadTurns.Left), Car(Forward), Car(Forward)], Read(wide));
        // The lane that changes its direction goes with the road beyond.
        Assert.Equal([Car(Backward), Car(Backward), Car(Forward)], Read(Way(a, b, ("lanes", "3"), ("lanes:forward", "1"), ("lanes:backward", "1"), ("lanes:reversible", "1")), wide));
        Assert.Equal([Car(Backward), Car(Forward), Car(Forward)], Read(Way(a, b, ("lanes", "3"))));
        Assert.Equal(RoadLanes.Even(2), Read(Way(a, b)));
        Assert.Equal([Car(RoadLaneDirection.Both)], Read(Way(a, b, ("lanes", "1"))));
        Assert.Equal([Car(Backward), Car(RoadLaneDirection.Both, RoadTurns.Left), Car(Forward)], Read(Way(a, b, ("lanes", "3"), ("lanes:both_ways", "1"), ("lanes:forward", "1"), ("lanes:backward", "1"))));
        Assert.Equal([Car(Forward), Car(Forward), new RoadLane(RoadLaneKind.Bus, Forward)], Read(Way(a, b, ("oneway", "yes"), ("lanes", "3"), ("bus:lanes", "||designated"))));
        Assert.Equal([RoadLaneKind.Parking, RoadLaneKind.Bike, RoadLaneKind.Car, RoadLaneKind.Car, RoadLaneKind.Bike, RoadLaneKind.Parking],
            Read(Way(a, b, ("cycleway", "lane"), ("parking:both", "lane"))).Select(l => l.Kind));
        // What makes no sense doesn't break anything.
        Assert.InRange(Read(Way(a, b, ("lanes", "2"), ("lanes:forward", "7"), ("lanes:backward", "9"))).Length, 1, RoadLanes.Most);
        Assert.Equal(1, Read(Way(a, b, ("lanes", "0"))).Length);
    }

    /// <summary>Signals before a crossing and a forbidden turn go to the junction they're for.</summary>
    [Fact]
    public void MapSignsAndBans_GoToTheirJunction()
    {
        var main = Road("Main", TwoAndTwo, new(-120, 0), new(120, 0));
        var side = Road("Side", RoadLanes.Even(2), new(0, 0), new(0, 100));
        var far = Road("Far", RoadLanes.Even(2), new(80, 0), new(80, 100));
        var (level, world) = Build(main, side, far);
        JunctionMaker.AddTo(level, world, [new MapSign(JunctionControl.Signals, new Vector2(-18f, 0f))],
            [new MapBan([new Vector2(-120, 0), Vector2.Zero], Vector2.Zero, [Vector2.Zero, new Vector2(0, 100)], IsOnly: false),
                new MapBan([new Vector2(0, 100), Vector2.Zero], Vector2.Zero, [Vector2.Zero, new Vector2(120, 0)], IsOnly: true)]);
        var settings = Assert.Single(level.Junctions);
        Assert.Equal(JunctionControl.Signals, settings.Control);
        Assert.Equal([new TurnBan(main.Id, true, side.Id, true), new TurnBan(side.Id, false, main.Id, false)], settings.Bans.OrderBy(b => b.From != main.Id));
    }

    /// <summary>Signals on one carriageway are for the crossing ahead, not for a driveway nearer to them on the other one.</summary>
    [Fact]
    public void MapSigns_AreForTheRoadTheyStandOn()
    {
        var one = new RoadLane[] { new() };
        var (east, west) = (Road("East", one, new(-120, 5), new(120, 5)), Road("West", one, new(120, -5), new(-120, -5)));
        var side = Road("Side", RoadLanes.Even(2), new(0, -100), new(0, 100));
        var driveway = Road("Driveway", RoadLanes.Even(2), new(-60, -5), new(-60, -60));
        var (level, world) = Build(east, west, side, driveway);
        JunctionMaker.AddTo(level, world, [new MapSign(JunctionControl.Stop, new Vector2(-12f, 5f))], []);
        var settings = Assert.Single(level.Junctions);
        Assert.InRange(settings.Position.X, -10f, 10f);

        (level, world) = Build(east, west, side, driveway);
        JunctionMaker.AddTo(level, world, [new MapSign(JunctionControl.Stop, new Vector2(-60f, 5f))], []);
        Assert.Empty(level.Junctions);
    }

    /// <summary>Ends of roads around an empty place are led together to make a junction, with ways from every lane that turn as they should.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoadsThatEndAroundAnEmptyPlace_MakeAJunction(bool isTurned)
    {
        // Two ends of a road with a lane more for those who come to the junction, and a narrow road from both sides.
        RoadLane[] north = [Car(Backward), Car(Backward), Car(Forward), Car(Forward), Car(Forward)], south = [Car(Backward), Car(Backward), Car(Backward), Car(Forward), Car(Forward)];
        var roads = new[]
        {
            Road("South", RoadLanes.Even(4), new(1, 200), new(1, 74)),
            isTurned ? Road("South widened", RoadLanes.Turned(north), new(0, 22), new(0, 66)) : Road("South widened", north, new(0, 66), new(0, 22)),
            isTurned ? Road("North widened", RoadLanes.Turned(south), new(-1, -70), new(-1, -21)) : Road("North widened", south, new(-1, -21), new(-1, -70)),
            Road("West", RoadLanes.Even(2), new(-120, 50), new(-60, 22), new(-20, 6)),
            Road("East", RoadLanes.Even(2), new(18, -5), new(90, -28))
        };
        var (level, world) = Build(roads);
        var meetings = Around(new Vector2(0, 20), 150f);
        // Those that face each other across a gap are joined as well.
        Assert.Equal([4, 2], meetings.Select(m => m.Ends.Length));
        Assert.InRange(meetings[0].At.Length, 0f, 4f);
        foreach (var meeting in meetings) Make(meeting);
        Assert.Empty(Around(new Vector2(0, 20), 150f));
        // What there was of them stays where it was.
        Assert.True(Of(world, roads[1]).Path.TryLocate(new Vector2(0, 36), out _, out var side));
        Assert.InRange(side, -0.1f, 0.1f);

        var junction = Assert.Single(Of(world, roads[3]).Junctions);
        Assert.Equal(4, junction.Arms.Length);
        Assert.False(junction.IsJoint);
        AssertPaved(world, junction.Connections);
        // Every lane leads somewhere, and every one is reached.
        foreach (var arm in junction.Arms)
        {
            Assert.All(arm.In, port => Assert.Contains(junction.Connections, c => c.From.Ref == port.Ref));
            Assert.All(arm.Out, port => Assert.Contains(junction.Connections, c => c.To.Ref == port.Ref));
        }
        var wide = junction.Arms.Single(a => a.SplineId == roads[1].Id);
        Assert.Equal([RoadTurns.Left, RoadTurns.Through, RoadTurns.Through | RoadTurns.Right], Array.ConvertAll(wide.In, port => TurnsFrom(junction, port.Ref)));

        List<RoadMeeting> Around(Vector2 at, float reach)
        {
            var ends = new List<JunctionArm>();
            world.Roads.JunctionsNear(at, reach, [], looseEnds: ends);
            return RoadMeeting.Find(ends, world.Roads);
        }

        void Make(RoadMeeting meeting)
        {
            foreach (var end in meeting.Ends)
            {
                var road = level.FindSpline(end.SplineId)!;
                SplineLayers.Change(level, road, RoadMeeting.Led(road, !end.Forward, meeting.At, meeting.Height), SplineStampPlace.Keep, []);
            }
            world.Roads.Sync(level);
        }

        static RoadTurns TurnsFrom(RoadJunction junction, LaneRef lane) => junction.Connections.Where(c => c.From.Ref == lane && !c.ByChange).Aggregate(RoadTurns.None, (all, c) => all | c.Turn);
    }

    /// <summary>A road is cut anywhere without changing its shape, and gets a lane for turning on the side it's for.</summary>
    [Fact]
    public void TurnLanes_AreAddedToAPieceOfRoad()
    {
        foreach (var even in (ReadOnlySpan<bool>)[true, false])
        {
            var road = Road("Curved", RoadLanes.Even(4), new(0, 0), new(60, 10), new(90, 60), new(160, 70)) with { Even = even };
            var path = RoadPath.Create(road)!;
            foreach (var along in (ReadOnlySpan<float>)[20f, 80f, 150f])
            {
                var cut = LaneTool.WithPointAt(road, along, out var point);
                Assert.Equal(road.Points.Count + 1, cut.Points.Count);
                var after = RoadPath.Create(cut)!;
                Assert.Equal(along, after.PointDistances[point], 0.3f);
                for (var at = 0f; at <= path.Length; at += 5f) Assert.InRange((path.At(at).Position - after.At(at).Position).Length, 0f, 0.15f);
            }
        }

        var plain = Road("Plain", [Car(Backward) with { Line = RoadLine.Double }, Car(Forward)], new(0, 0), new(100, 0));
        Check(true, RoadTurns.Left, [Car(Backward) with { Line = RoadLine.Double }, Car(Forward, RoadTurns.Left), Car(Forward)], [0, 2]);
        Check(true, RoadTurns.Right, [Car(Backward) with { Line = RoadLine.Double }, Car(Forward), Car(Forward, RoadTurns.Right)], [0, 1]);
        Check(false, RoadTurns.Left, [Car(Backward), Car(Backward, RoadTurns.Left) with { Line = RoadLine.Double }, Car(Forward)], [0, 2]);
        Check(false, RoadTurns.Right, [Car(Backward, RoadTurns.Right), Car(Backward) with { Line = RoadLine.Double }, Car(Forward)], [1, 2]);

        void Check(bool forward, RoadTurns turn, RoadLane[] lanes, int[] places)
        {
            var after = LaneTool.WithTurnLane(plain, forward, turn, out var moved);
            Assert.Equal(lanes, after.Road!.Lanes);
            Assert.Equal(places, new[] { moved(0), moved(1) });
            // Those that were there stay in place for one on the outside.
            Assert.Equal(turn == RoadTurns.Left ? 0f : forward ? 1.625f : -1.625f, after.Road.Offset, 0.01f);
        }
    }

    /// <summary>A road that goes on to another one with all its lanes is made longer rather than linked with a new one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoadsThatGoOn_AreMadeLonger(bool isTurned)
    {
        // Two carriageways to the east of a road for both ways, one of which doesn't reach it. A side road makes the junction there a long one.
        var wide = Road("Wide", [Car(Backward), Car(Backward), Car(Backward), Car(Forward), Car(Forward)], new(-52, 0), new(0, 0));
        var away = Road("Away", OneWay(2), new(-1.8f, 4.9f), new(150, 12));
        var side = Road("Side", OneWay(1), new(-45, 60), new(-20, 7));
        var comes = isTurned ? Road("Comes", RoadLanes.Turned(OneWay(2)), new(17, -6), new(150, -10)) : Road("Comes", OneWay(2), new(150, -10), new(17, -6));
        var (level, world) = Build(wide, away, side, comes);
        var ends = Ends();
        var from = ends.Single(e => e.LeadsIn && e.IsLoose && e.Port.Ref.Road == comes.Id && e.Number == 1);
        var to = ends.Where(e => !e.LeadsIn && e.Port.Ref == new LaneRef(wide.Id, 2, false)).MinBy(e => -e.Mark.X);
        Assert.True(LaneConnector.GoesOn(comes, from, wide, to, prefersFirst: false, out var end));
        var (moved, other) = LaneConnector.Joined(comes, from, wide, end);
        Assert.Same(wide, other);
        Assert.Equal(3, moved.Points.Count);
        // To the end of the road rather than to where the junction starts.
        Assert.InRange(moved.Points[isTurned ? 0 : ^1].Position.X, -1f, 1f);
        SplineLayers.Change(level, comes, moved, SplineStampPlace.Keep, []);
        world.Roads.Sync(level);
        Assert.Equal(4, level.Splines.Count);
        Assert.DoesNotContain(Ends(), e => e.IsLoose && e.Port.Ref.Road == comes.Id && e.Mark.X < 100f);
        var junction = Assert.Single(Of(world, moved).Junctions);
        Assert.Contains(junction.Connections, c => c.From.Ref == from.Port.Ref && c.To.Ref == to.Port.Ref);
        AssertPaved(world, junction.Connections);
        // Neither carriageway crosses the other one's way, so nobody waits on the road that they part from.
        Assert.DoesNotContain(junction.Arms, a => a.Yields && a.SplineId == wide.Id);

        // Not all lanes of this one have somewhere to go.
        var exit = Road("Exit", OneWay(3), new(40, 60), new(150, 90));
        (level, world) = Build(wide, exit);
        ends = Ends();
        from = ends.Single(e => e.LeadsIn && e.Port.Ref.Road == wide.Id && e.Number == 2 && e.Port.Ref.Forward);
        to = ends.Single(e => !e.LeadsIn && e.Port.Ref == new LaneRef(exit.Id, 0, true));
        Assert.Null(LaneConnector.GoesOn(wide, from, exit, to, prefersFirst: false, out _));

        List<LaneEnd> Ends()
        {
            var (junctions, loose, all) = (new List<RoadJunction>(), new List<JunctionArm>(), new List<LaneEnd>());
            world.Roads.JunctionsNear(Vector2.Zero, 200f, junctions, looseEnds: loose);
            LaneConnector.EndsOf(junctions, loose, all);
            return all;
        }
    }
}
