using System.Runtime.CompilerServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>
///     The shape of a paved road: where it runs, how wide it is and how high its surface lies. Its mesh, its collision, the
///     ground dug out under it and what stands on it all ask here, so they agree.
/// </summary>
public sealed class RoadPath
{
    private const float RowSpacing = 1f;
    public const float Camber = 0.02f;

    /// <summary>The road's middle at one place along it. The offsets stop where the inside of a bend would fold over.</summary>
    internal readonly record struct Row(Vector2 Centre, float Height, Vector2 Along, float Distance, float MaxLeft, float MaxRight)
    {
        public Vector2 Right => new(-Along.Y, Along.X);
    }

    internal const int RowsPerBlock = 32;

    private readonly Row[] _rows;
    private readonly (Vector2 Min, Vector2 Max)[] _blocks; // around the middle of every 32 pieces
    private readonly RoadDetail[] _potholes;

    private RoadPath(LevelSpline spline, RoadProfile profile, Row[] rows, float[] pointDistances)
    {
        PointDistances = pointDistances;
        Profile = profile;
        SplineId = spline.Id;
        Closed = spline.Closed;
        HalfWidth = MathF.Max(0.5f, spline.Width * 0.5f);
        LaneEdges = new float[profile.Lanes.Count + 1];
        LaneEdges[0] = -HalfWidth;
        var scale = 2f * HalfWidth / MathF.Max(0.01f, RoadLanes.WidthOf(profile.Lanes));
        for (var i = 0; i < profile.Lanes.Count; i++) LaneEdges[i + 1] = LaneEdges[i] + profile.Lanes[i].Width * scale;
        LaneEdges[^1] = HalfWidth;
        _rows = rows;
        _blocks = new (Vector2, Vector2)[(rows.Length - 2) / RowsPerBlock + 1];
        for (var block = 0; block < _blocks.Length; block++)
        {
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            for (var i = block * RowsPerBlock; i <= Math.Min(rows.Length - 1, (block + 1) * RowsPerBlock); i++)
                (min, max) = (Vector2.ComponentMin(min, rows[i].Centre), Vector2.ComponentMax(max, rows[i].Centre));
            _blocks[block] = (min, max);
        }
        var potholes = new List<RoadDetail>();
        foreach (var detail in profile.Details)
            if (detail is { Kind: RoadDetailKind.Pothole, Depth: > 0f, Size: > 0.01f })
                potholes.Add(detail);
        _potholes = [.. potholes];
    }

    public RoadProfile Profile { get; }
    internal Guid SplineId { get; }
    public bool Closed { get; }
    public float HalfWidth { get; }

    /// <summary>How far right of the road's middle each lane starts, and where the last one ends.</summary>
    internal float[] LaneEdges { get; }

    /// <summary>How far along the road each of the spline's points is; the first again at the end of a closed one.</summary>
    public IReadOnlyList<float> PointDistances { get; }

    public float Length => _rows[^1].Distance;

    /// <summary>How far along the road a place on its spline is: the segment plus how far along it, from 0 to 1.</summary>
    // ponytail: takes a segment's curve for evenly spread, which is off by a little between points.
    private float AlongAt(float at)
    {
        var segment = Math.Clamp((int)at, 0, PointDistances.Count - 2);
        return float.Lerp(PointDistances[segment], PointDistances[segment + 1], Math.Clamp(at - segment, 0f, 1f));
    }

    /// <summary>
    ///     Whether one of two splines is a bridge over the other where they are at those heights. Both places are the segment
    ///     plus how far along it, from 0 to 1.
    /// </summary>
    public static bool AreApart(LevelSpline a, float at, float height, LevelSpline b, float otherAt, float otherHeight) =>
        (a.Road?.Bridges.Count ?? 0) + (b.Road?.Bridges.Count ?? 0) > 0 && MathF.Abs(height - otherHeight) > RoadLinks.ApartBy &&
        (IsNearBridge(a, at) || IsNearBridge(b, otherAt));

    private static bool IsNearBridge(LevelSpline spline, float at) =>
        spline.Road is { Bridges.Count: > 0 } && Create(spline) is { } path && path.IsNearBridge(path.AlongAt(at));

    internal static bool IsBridge(LevelSpline spline, float at) =>
        spline.Road is { Bridges.Count: > 0 } && Create(spline) is { } path && path.IsBridge(path.AlongAt(at));

    /// <summary>Whether the road is a bridge there or on the ramp to one, which may be beside a lower road.</summary>
    internal bool IsNearBridge(float along) => Profile.InsideBridge(along) > -20f;

    /// <summary>Whether the road is off the ground there.</summary>
    public bool IsBridge(float along) => Profile.Bridges.Count > 0 && Profile.InsideBridge(along) >= 0f;
    internal ReadOnlySpan<Row> Rows => _rows;
    internal ReadOnlySpan<RoadDetail> Potholes => _potholes;

    // Splines are immutable, so a path stays right for as long as its spline is around.
    private static readonly ConditionalWeakTable<LevelSpline, RoadPath> Paths = new();

    /// <summary>The shape of <paramref name="spline" />'s road, or null when it isn't one or is too short.</summary>
    public static RoadPath? Create(LevelSpline spline)
    {
        if (Paths.TryGetValue(spline, out var known)) return known;
        if (Build(spline) is not { } path) return null;
        // Another thread may have been first, and roads are told apart by their paths.
        return Paths.GetValue(spline, _ => path);
    }

    private static RoadPath? Build(LevelSpline spline)
    {
        if (spline.Road is not { } profile || spline.Points.Count < 2) return null;
        var longest = 0f;
        for (var i = 1; i < spline.Points.Count; i++)
            longest = MathF.Max(longest, (spline.Points[i].Position - spline.Points[i - 1].Position).Length);
        if (spline.Closed) longest = MathF.Max(longest, (spline.Points[0].Position - spline.Points[^1].Position).Length);
        var segments = LevelSplineMath.SegmentCount(spline);
        var steps = Math.Clamp((int)(longest * 2f), 24, 1024);
        var line = LevelSplineMath.SamplePolyline(spline, steps);

        // Distances over the ground, so that a steep road's markings and textures don't depend on its slope's shape.
        var distances = new float[line.Count];
        for (var i = 1; i < line.Count; i++)
            distances[i] = distances[i - 1] + (line[i].Position.Xz - line[i - 1].Position.Xz).Length;
        var total = distances[^1];
        if (total < 0.5f) return null;

        var count = Math.Max(1, (int)MathF.Round(total / RowSpacing));
        var rows = new Row[count + 1];
        var cursor = 1;
        for (var i = 0; i <= count; i++)
        {
            var distance = total * i / count;
            while (cursor < line.Count - 1 && distances[cursor] < distance) cursor++;
            var (a, b) = (line[cursor - 1], line[cursor]);
            var t = Math.Clamp((distance - distances[cursor - 1]) / MathF.Max(1e-5f, distances[cursor] - distances[cursor - 1]), 0f, 1f);
            var along = Vector2.Lerp(a.Tangent.Xz, b.Tangent.Xz, t);
            along = along.LengthSquared > 1e-8f ? Vector2.Normalize(along)
                : Vector2.Normalize(b.Position.Xz - a.Position.Xz + new Vector2(1e-6f, 0f));
            var segmentT = float.Lerp(a.SegmentIndex == b.SegmentIndex ? a.SegmentT : 0f, b.SegmentT, t);
            rows[i] = new Row(Vector2.Lerp(a.Position.Xz, b.Position.Xz, t),
                LevelSplineMath.EvaluateGradedHeight(spline, b.SegmentIndex, segmentT), along, distance, float.MaxValue, float.MaxValue);
        }

        for (var i = 0; i <= count; i++)
        {
            var before = rows[i > 0 ? i - 1 : spline.Closed ? count - 1 : 0];
            var after = rows[i < count ? i + 1 : spline.Closed ? 1 : count];
            var turn = before.Along.X * after.Along.Y - before.Along.Y * after.Along.X;
            var step = i > 0 && i < count || spline.Closed ? 2f * total / count : total / count;
            // A turn towards (-Y, X) is to the right.
            var reach = 0.92f * step / MathF.Max(MathF.Abs(turn), 1e-5f);
            rows[i] = turn > 0f ? rows[i] with { MaxRight = reach } : rows[i] with { MaxLeft = reach };
        }
        var pointDistances = new float[segments + 1];
        for (var i = 0; i <= segments; i++) pointDistances[i] = distances[i * steps];
        return new RoadPath(spline, profile, rows, pointDistances);
    }

    /// <summary>How far to the right (or left) the road reaches, with its sidewalk or its shoulder.</summary>
    public float CoverAt(bool right, float along) => HalfWidth + RoadSide.Of(Profile, right, along).Cover;

    /// <summary>The road's middle <paramref name="along" /> metres from its start, and which way it runs there.</summary>
    public (Vector3 Position, Vector2 Along) At(float along)
    {
        var (row, t) = Find(along);
        var (a, b) = (_rows[row], _rows[row + 1]);
        var centre = Vector2.Lerp(a.Centre, b.Centre, t);
        return (new Vector3(centre.X, float.Lerp(a.Height, b.Height, t), centre.Y), Vector2.Normalize(Vector2.Lerp(a.Along, b.Along, t)));
    }

    /// <summary>
    ///     The point <paramref name="side" /> metres right of the road's middle, on its surface. Across, the road is made of the
    ///     same straight pieces as its mesh.
    /// </summary>
    public Vector3 Point(float along, float side)
    {
        var (row, t) = Find(along);
        var at = Vector2.Lerp(Offset(_rows[row], side), Offset(_rows[row + 1], side), t);
        return new Vector3(at.X, float.Lerp(_rows[row].Height, _rows[row + 1].Height, t) + Rise(along, side), at.Y);
    }

    internal static Vector2 Offset(in Row row, float side) => row.Centre + row.Right * Math.Clamp(side, -row.MaxLeft, row.MaxRight);

    /// <summary>How far the surface lies above the graded ground there, potholes and sidewalks included.</summary>
    public float Rise(float along, float side)
    {
        var across = MathF.Abs(side);
        if (across <= HalfWidth) return RoadProfile.Lift + Camber * (HalfWidth - across) - PotholeDepth(along, side);
        return RoadProfile.Lift + RoadSide.Of(Profile, side > 0f, along).Rise(across - HalfWidth);
    }

    /// <summary>How high the ground lies against the road's grade there: dug out under the road, and level with its edge.</summary>
    public float GroundRise(float along, float side, bool beyondEnd)
    {
        if (beyondEnd) return 0f;
        var rise = RoadSide.Of(Profile, side > 0f, along).Ground(MathF.Abs(side) - HalfWidth);
        // It comes up to an open end as well.
        return rise < 0f && !Closed && MathF.Min(along, Length - along) <= RoadSide.SampleReach ? 0f : rise;
    }

    /// <summary>Finds the place along and across the road that's above or below a point. False when the road isn't there.</summary>
    public bool TryLocate(Vector2 point, out float along, out float side) => TryLocate(point, 0, _rows.Length - 1, out along, out side);

    internal bool TryLocate(Vector2 point, int firstRow, int lastRow, out float along, out float side)
    {
        along = side = 0f;
        // No further than one of the rows, so that most blocks can be skipped.
        var best = float.MaxValue;
        for (var i = firstRow; i <= lastRow; i += RowsPerBlock) best = MathF.Min(best, (point - _rows[i].Centre).LengthSquared);
        best = best * 1.001f + 1e-4f;
        var found = -1;
        for (var i = firstRow; i < lastRow; i++)
        {
            if (i % RowsPerBlock == 0)
            {
                var (min, max) = _blocks[i / RowsPerBlock];
                if ((Vector2.Clamp(point, min, max) - point).LengthSquared >= best)
                {
                    i += RowsPerBlock - 1;
                    continue;
                }
            }
            var a = _rows[i].Centre;
            var step = _rows[i + 1].Centre - a;
            var t = Math.Clamp(Vector2.Dot(point - a, step) / MathF.Max(step.LengthSquared, 1e-10f), 0f, 1f);
            var distance = (point - a - step * t).LengthSquared;
            if (distance >= best) continue;
            best = distance;
            found = i;
        }
        if (found < 0) return false;

        // The rows fan out in a bend, so solve for the one that would go through the point, which may be in the next piece.
        var place = 0.5f;
        for (var i = 0; i < 6; i++)
        {
            var (from, to) = (_rows[found], _rows[found + 1]);
            var centre = Vector2.Lerp(from.Centre, to.Centre, place);
            var direction = Vector2.Normalize(Vector2.Lerp(from.Along, to.Along, place));
            var across = Vector2.Dot(point - centre, new Vector2(-direction.Y, direction.X));
            var step = Vector2.Dot(Offset(to, across) - Offset(from, across), direction);
            var by = Vector2.Dot(point - centre, direction) / MathF.Max(step, 0.05f);
            place += by;
            if (MathF.Abs(by) < 1e-4f) break;
            if (place < 0f && found > firstRow) (found, place) = (found - 1, 1f);
            else if (place > 1f && found < lastRow - 1) (found, place) = (found + 1, 0f);
        }
        const float slack = 0.02f;
        if (place is < -slack or > 1f + slack) return false;
        place = Math.Clamp(place, 0f, 1f);
        var (near, far) = (_rows[found], _rows[found + 1]);
        along = float.Lerp(near.Distance, far.Distance, place);
        var forward = Vector2.Normalize(Vector2.Lerp(near.Along, far.Along, place));
        side = Vector2.Dot(point - Vector2.Lerp(near.Centre, far.Centre, place), new Vector2(-forward.Y, forward.X));
        return MathF.Abs(side) <= CoverAt(side > 0f, along);
    }

    /// <summary>A place on a road, or beside it, or <paramref name="Beyond" /> metres past one of its ends.</summary>
    /// <param name="Height">Of the road's middle there.</param>
    /// <param name="Direction">Which way the road runs there.</param>
    internal readonly record struct Place(float Along, float Side, float Beyond, float Height, Vector2 Direction, float Grade);

    /// <summary>The place at given distances, where those from the ends of an open road may go past them.</summary>
    internal Place PlaceAt(float along, float side)
    {
        var (row, t) = Find(along);
        var (a, b) = (_rows[row], _rows[row + 1]);
        return new Place(Math.Clamp(along, 0f, Length), side, Closed ? 0f : MathF.Max(0f, MathF.Max(-along, along - Length)), float.Lerp(a.Height, b.Height, t),
            Vector2.Normalize(Vector2.Lerp(a.Along, b.Along, t)), (b.Height - a.Height) / (b.Distance - a.Distance));
    }

    /// <summary>Where a <see cref="Place" /> is.</summary>
    internal Vector2 PointAt(float along, float side)
    {
        var (row, t) = Find(along);
        var at = Vector2.Lerp(Offset(_rows[row], side), Offset(_rows[row + 1], side), t);
        return along < 0f ? at + _rows[0].Along * along : along > Length ? at + _rows[^1].Along * (along - Length) : at;
    }

    /// <summary>One of the road's ends, and the way out of it.</summary>
    internal (Vector2 At, Vector2 Outward) EndAt(bool start) => start ? (_rows[0].Centre, -_rows[0].Along) : (_rows[^1].Centre, _rows[^1].Along);

    /// <summary>The spline's own point at one of the road's ends, which roads that go on as one another share.</summary>
    internal Vector2 PointAtEnd(bool start)
    {
        ref readonly var row = ref _rows[start ? 0 : ^1];
        return row.Centre - row.Right * Profile.Offset;
    }

    /// <summary>A distance along a closed road, brought back between its ends.</summary>
    internal float Wrap(float along) => !Closed ? along : along < 0f ? along + Length : along > Length ? along - Length : along;

    internal (Vector2 Min, Vector2 Max) BlockAt(int row) => _blocks[Math.Min(row / RowsPerBlock, _blocks.Length - 1)];

    /// <summary>Whether the road's middle may come within <paramref name="distance" /> of a box.</summary>
    internal bool MayBeNear((Vector2 Min, Vector2 Max) box, float distance)
    {
        foreach (var (min, max) in _blocks)
            if (min.X - distance <= box.Max.X && box.Min.X - distance <= max.X && min.Y - distance <= box.Max.Y && box.Min.Y - distance <= max.Y)
                return true;
        return false;
    }

    /// <summary>The row whose piece comes nearest to a point, or -1 when none is within <paramref name="limit" />.</summary>
    internal int NearestRow(Vector2 point, float limit, out float distance)
    {
        var best = limit * limit;
        var found = -1;
        for (var block = 0; block < _blocks.Length; block++)
        {
            var (min, max) = _blocks[block];
            if ((Vector2.Clamp(point, min, max) - point).LengthSquared >= best) continue;
            for (var i = block * RowsPerBlock; i < Math.Min(_rows.Length - 1, (block + 1) * RowsPerBlock); i++)
            {
                var squared = SquaredDistance(i, point);
                if (squared < best) (best, found) = (squared, i);
            }
        }
        distance = MathF.Sqrt(best);
        return found;
    }

    private float SquaredDistance(int row, Vector2 point)
    {
        var a = _rows[row].Centre;
        var step = _rows[row + 1].Centre - a;
        var t = Math.Clamp(Vector2.Dot(point - a, step) / MathF.Max(step.LengthSquared, 1e-10f), 0f, 1f);
        return (point - a - step * t).LengthSquared;
    }

    /// <summary>The place nearest to a point between two rows, which may go past the start of a closed road.</summary>
    internal Place Locate(Vector2 point, int firstRow, int lastRow)
    {
        var pieces = _rows.Length - 1;
        if (!Closed) (firstRow, lastRow) = (Math.Clamp(firstRow, 0, pieces - 1), Math.Clamp(lastRow, 1, pieces));
        lastRow = Math.Clamp(lastRow, firstRow + 1, firstRow + pieces);
        // No further than one of the rows, so that most blocks can be skipped.
        var (best, found) = (float.MaxValue, firstRow);
        for (var i = firstRow; i < lastRow; i += RowsPerBlock) best = MathF.Min(best, (point - _rows[Row(i)].Centre).LengthSquared);
        best = best * 1.001f + 1e-4f;
        for (var i = firstRow; i < lastRow; i++)
        {
            var at = Row(i);
            if (i == firstRow || at % RowsPerBlock == 0)
            {
                var (min, max) = _blocks[at / RowsPerBlock];
                if ((Vector2.Clamp(point, min, max) - point).LengthSquared >= best * 1.001f)
                {
                    // To the next block, or to the start of a closed road.
                    i += Math.Min(RowsPerBlock - at % RowsPerBlock, pieces - at) - 1;
                    continue;
                }
            }
            var squared = SquaredDistance(at, point);
            if (squared < best) (best, found) = (squared, i);
        }

        // The rows fan out in a bend, so solve for the one that goes through the point.
        var place = 0.5f;
        var side = 0f;
        for (var i = 0; i < 6; i++)
        {
            var (from, to) = (_rows[Row(found)], _rows[Row(found) + 1]);
            var centre = Vector2.Lerp(from.Centre, to.Centre, place);
            var direction = Vector2.Normalize(Vector2.Lerp(from.Along, to.Along, place));
            side = Vector2.Dot(point - centre, new Vector2(-direction.Y, direction.X));
            var by = Vector2.Dot(point - centre, direction) / MathF.Max(Vector2.Dot(Offset(to, side) - Offset(from, side), direction), 0.05f);
            place += by;
            if (MathF.Abs(by) < 1e-4f) break;
            if (place < 0f && (Closed || found > 0)) (found, place) = (found - 1, 1f);
            else if (place > 1f && (Closed || found < pieces - 1)) (found, place) = (found + 1, 0f);
            else place = Math.Clamp(place, 0f, 1f);
        }
        if (!Closed)
            foreach (var start in (ReadOnlySpan<bool>)[true, false])
                if (found == (start ? 0 : pieces - 1) && EndAt(start) is var (end, outward) && Vector2.Dot(point - end, outward) is > 0f and var past)
                {
                    var right = start ? -outward : outward;
                    side = Vector2.Dot(point - end, new Vector2(-right.Y, right.X));
                    return PlaceAt(start ? -past : Length + past, side);
                }
        var row = Row(found);
        return PlaceAt(float.Lerp(_rows[row].Distance, _rows[row + 1].Distance, Math.Clamp(place, 0f, 1f)), side);

        int Row(int i) => Closed ? (i % pieces + pieces) % pieces : i;
    }

    private (int Row, float T) Find(float along)
    {
        var place = Math.Clamp(along / Length, 0f, 1f) * (_rows.Length - 1);
        var row = Math.Min((int)place, _rows.Length - 2);
        return (row, place - row);
    }

    /// <summary>The last row that isn't past a distance along the road.</summary>
    internal int RowAt(float along) => Find(along).Row;

    internal float PotholeDepth(float along, float side)
    {
        var depth = 0f;
        foreach (ref readonly var hole in _potholes.AsSpan())
            if (MathF.Abs(along - hole.Along) < hole.Reach && MathF.Abs(side - hole.Side) < hole.Reach)
                depth = MathF.Max(depth, PotholeDepth(hole, along, side));
        return depth;
    }

    // As potholeDepth in road_forward.slang, which draws the broken edge exactly where the mesh drops.
    private static float PotholeDepth(in RoadDetail hole, float along, float side)
    {
        var (sin, cos) = MathF.SinCos(MathHelper.DegreesToRadians(hole.Rotation));
        var offset = new Vector2(side - hole.Side, along - hole.Along);
        var local = new Vector2(offset.X * cos + offset.Y * sin, (offset.Y * cos - offset.X * sin) / MathF.Max(0.1f, hole.Stretch)) / hole.Size;
        var seed = SeedOf(hole.Id);
        var angle = MathF.Atan2(local.Y, local.X);
        var rim = 1f + 0.12f * MathF.Sin(2f * angle + seed * 6.283f) + 0.08f * MathF.Sin(3f * angle + seed * 17.1f)
                  + 0.06f * MathF.Sin(5f * angle + seed * 31.7f);
        return hole.Depth * RoadProfile.Smooth((1f - local.Length / rim) / 0.45f);
    }

    /// <summary>A number in [0, 1) that stays with a detail, so that no two look the same.</summary>
    internal static float SeedOf(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return (bytes[0] | bytes[1] << 8) / 65536f;
    }
}
