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
    private const float SidewalkSlope = 0.01f;
    public const float Camber = 0.02f;
    private const float RampWidth = 1.2f;

    /// <summary>The road's middle at one place along it. The offsets stop where the inside of a bend would fold over.</summary>
    internal readonly record struct Row(Vector2 Centre, float Height, Vector2 Along, float Distance, float MaxLeft, float MaxRight)
    {
        public Vector2 Right => new(-Along.Y, Along.X);
    }

    private const int RowsPerBlock = 32;

    private readonly Row[] _rows;
    private readonly (Vector2 Min, Vector2 Max)[] _blocks; // around the middle of every 32 pieces
    private readonly RoadDetail[] _potholes;

    private RoadPath(LevelSpline spline, RoadProfile profile, Row[] rows, float[] pointDistances)
    {
        PointDistances = pointDistances;
        Profile = profile;
        Closed = spline.Closed;
        HalfWidth = MathF.Max(0.5f, spline.Width * 0.5f);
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
    public bool Closed { get; }
    public float HalfWidth { get; }

    /// <summary>How far along the road each of the spline's points is; the first again at the end of a closed one.</summary>
    public IReadOnlyList<float> PointDistances { get; }

    public float Length => _rows[^1].Distance;
    internal ReadOnlySpan<Row> Rows => _rows;
    internal ReadOnlySpan<RoadDetail> Potholes => _potholes;

    // Splines are immutable, so a path stays right for as long as its spline is around.
    private static readonly ConditionalWeakTable<LevelSpline, RoadPath> Paths = new();

    /// <summary>The shape of <paramref name="spline" />'s road, or null when it isn't one or is too short.</summary>
    public static RoadPath? Create(LevelSpline spline)
    {
        if (Paths.TryGetValue(spline, out var known)) return known;
        if (Build(spline) is not { } path) return null;
        Paths.AddOrUpdate(spline, path);
        return path;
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
    public float CoverAt(bool right, float along)
    {
        var sidewalk = Profile.SidewalkAt(right, along);
        return HalfWidth + (sidewalk > 0.01f
            ? MathF.Max(RoadProfile.CurbWidth + sidewalk, Profile.Shoulder * Math.Clamp(1f - sidewalk, 0f, 1f))
            : MathF.Max(0f, Profile.Shoulder));
    }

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
        var right = side > 0f;
        var across = MathF.Abs(side);
        if (across <= HalfWidth) return RoadProfile.Lift + Camber * (HalfWidth - across) - PotholeDepth(along, side);

        var sidewalk = Profile.SidewalkAt(right, along);
        if (sidewalk <= 0.01f)
            return RoadProfile.Lift - (RoadProfile.Lift + 0.07f) * Math.Clamp((across - HalfWidth) / MathF.Max(0.05f, Profile.Shoulder), 0f, 1f);
        var curb = Profile.CurbAt(right, along);
        var beyond = across - HalfWidth - RoadProfile.CurbWidth;
        if (beyond <= 0f) return RoadProfile.Lift + curb;
        var full = MathF.Max(0f, Profile.CurbHeight) * Math.Clamp(sidewalk / 0.5f, 0f, 1f);
        return RoadProfile.Lift + float.Lerp(curb, full, Math.Clamp(beyond / Ramp(sidewalk), 0f, 1f)) + SidewalkSlope * beyond;
    }

    /// <summary>How far from the curb a sidewalk that's lowered at a crosswalk is level with the rest again.</summary>
    internal static float Ramp(float sidewalk) => MathF.Max(0.01f, MathF.Min(RampWidth, sidewalk * 0.6f));

    /// <summary>
    ///     How high the ground lies against the road's grade there: dug out under the road, and level with its edge from the
    ///     last bit under it on.
    /// </summary>
    public float GroundRise(float along, float side, bool beyondEnd)
    {
        var right = side > 0f;
        var cover = CoverAt(right, along);
        var sidewalk = Profile.SidewalkAt(right, along);
        // Samples lie up to 1.42 m apart, so the ground has to be up that far inside to be up at the edge. A curb leaves less
        // room, as the ground has to be down again before the roadway.
        const float apart = 1.42f;
        var edge = sidewalk > 0.01f ? Math.Clamp(cover - HalfWidth - 0.42f, 0.3f, apart) : apart;
        var across = MathF.Abs(side);
        var end = Closed ? float.MaxValue : MathF.Min(along, Length - along);
        if (beyondEnd) return 0f;
        if (across < cover - edge) return end > apart ? -RoadProfile.BedDepth : 0f;
        if (sidewalk <= 0.01f) return 0f;
        var under = MathF.Min(across, cover);
        return MathF.Max(0f, MathF.Min(Rise(along, right ? cover : -cover), Rise(along, right ? under : -under)) - 0.03f);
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

    private (int Row, float T) Find(float along)
    {
        var place = Math.Clamp(along / Length, 0f, 1f) * (_rows.Length - 1);
        var row = Math.Min((int)place, _rows.Length - 2);
        return (row, place - row);
    }

    /// <summary>The last row that isn't past a distance along the road.</summary>
    internal int RowAt(float along) => Find(along).Row;

    private float PotholeDepth(float along, float side)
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
