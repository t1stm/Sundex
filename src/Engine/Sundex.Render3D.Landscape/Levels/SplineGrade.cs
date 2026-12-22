using System.Runtime.CompilerServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     The heights along a <see cref="LevelSpline" />: a monotone cubic through its points and its joins, so that it climbs
///     evenly past them and never overshoots one.
/// </summary>
internal sealed class SplineGrade
{
    private const int StepsPerSegment = 24;

    // Splines are immutable, so a grade stays right for as long as its spline is around.
    private static readonly ConditionalWeakTable<LevelSpline, SplineGrade> Grades = new();

    private readonly record struct Knot(float At, float Distance, float Height, float Slope);

    private readonly Knot[] _knots;
    private readonly float[] _distances;

    private SplineGrade(LevelSpline spline)
    {
        var segments = LevelSplineMath.SegmentCount(spline);
        _distances = new float[segments * StepsPerSegment + 1];
        var from = segments > 0 ? spline.Points[0].Position.Xz : Vector2.Zero;
        for (var i = 1; i < _distances.Length; i++)
        {
            var to = LevelSplineMath.EvaluatePosition(spline, (i - 1) / StepsPerSegment,
                (float)((i - 1) % StepsPerSegment + 1) / StepsPerSegment).Xz;
            _distances[i] = _distances[i - 1] + (to - from).Length;
            from = to;
        }

        // A join at a point stands in for it.
        var knots = new List<Knot>(segments + 1 + spline.Joins.Count);
        var next = 0;
        for (var i = 0; i <= segments; i++)
        {
            for (; next < spline.Joins.Count && spline.Joins[next].At < i - 1e-4f; next++) Add(spline.Joins[next].At, spline.Joins[next].Height);
            if (next < spline.Joins.Count && spline.Joins[next].At < i + 1e-4f) continue;
            if (spline.Points.Count > 0) Add(i, spline.Points[i % spline.Points.Count].Position.Y);
        }
        for (; next < spline.Joins.Count; next++) Add(spline.Joins[next].At, spline.Joins[next].Height);
        _knots = [.. knots];

        var last = _knots.Length - 1;
        for (var i = 0; i <= last && last > 0; i++)
        {
            var before = i > 0 ? i - 1 : spline.Closed ? last - 1 : 0;
            var after = i < last ? i : spline.Closed ? 0 : last - 1;
            _knots[i] = _knots[i] with { Slope = Slope(before, after) };
        }

        void Add(float at, float height) => knots.Add(new Knot(at, DistanceAt(at), height, 0f));
    }

    public static SplineGrade Of(LevelSpline spline) => Grades.GetValue(spline, static s => new SplineGrade(s));

    /// <summary>The height at <paramref name="at" />: the segment plus how far along it that is, from 0 to 1.</summary>
    public float HeightAt(float at)
    {
        if (_knots.Length == 0) return 0f;
        var (low, high) = (0, _knots.Length - 1);
        if (high == 0 || at <= _knots[0].At) return _knots[0].Height;
        if (at >= _knots[high].At) return _knots[high].Height;
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (_knots[middle].At <= at) low = middle;
            else high = middle;
        }
        ref readonly var a = ref _knots[low];
        ref readonly var b = ref _knots[high];
        var length = b.Distance - a.Distance;
        if (length < 1e-4f) return a.Height;
        var t = Math.Clamp((DistanceAt(at) - a.Distance) / length, 0f, 1f);
        var (t2, t3) = (t * t, t * t * t);
        return (2f * t3 - 3f * t2 + 1f) * a.Height + (t3 - 2f * t2 + t) * length * a.Slope +
               (3f * t2 - 2f * t3) * b.Height + (t3 - t2) * length * b.Slope;
    }

    private float DistanceAt(float at)
    {
        var step = Math.Clamp(at * StepsPerSegment, 0f, _distances.Length - 1);
        var i = Math.Min((int)step, Math.Max(0, _distances.Length - 2));
        return _distances.Length < 2 ? 0f : float.Lerp(_distances[i], _distances[i + 1], step - i);
    }

    // The slope at the knot between two pieces (Fritsch and Butland's), each named by its first knot.
    private float Slope(int before, int after)
    {
        var (lengthBefore, slopeBefore) = Piece(before);
        var (lengthAfter, slopeAfter) = Piece(after);
        if (slopeBefore * slopeAfter <= 0f) return 0f;
        var (w0, w1) = (2f * lengthAfter + lengthBefore, lengthAfter + 2f * lengthBefore);
        return (w0 + w1) / (w0 / slopeBefore + w1 / slopeAfter);
    }

    private (float Length, float Slope) Piece(int first)
    {
        var length = MathF.Max(1e-4f, _knots[first + 1].Distance - _knots[first].Distance);
        return (length, (_knots[first + 1].Height - _knots[first].Height) / length);
    }
}
