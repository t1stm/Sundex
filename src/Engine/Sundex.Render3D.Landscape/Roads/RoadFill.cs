using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>What's paved at a junction besides its roads, so that no way through it leads over the grass between them.</summary>
internal sealed class RoadFill
{
    /// <summary>All that's within a distance of a line.</summary>
    internal readonly record struct Stroke(Vector2 A, Vector2 B, float Radius)
    {
        public float DistanceTo(Vector2 at)
        {
            var (along, offset) = (B - A, at - A);
            var length = along.LengthSquared;
            return (offset - along * (length > 1e-8f ? Math.Clamp(Vector2.Dot(offset, along) / length, 0f, 1f) : 0f)).Length - Radius;
        }
    }

    // Beside the lane, so that a wheel on its edge isn't on the curb.
    private const float Beside = 0.25f;
    private const float Cell = 0.5f;
    // What's left of an island is paved too where it's narrower than twice this, or smaller than that many square metres.
    private const float Thin = 0.7f;
    private const float Small = 10f;

    private readonly Stroke[] _strokes;

    private RoadFill(List<Stroke> strokes, float depth)
    {
        (_strokes, Depth) = ([.. strokes], depth);
        (Min, Max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var stroke in _strokes)
        {
            var radius = new Vector2(stroke.Radius);
            Min = Vector2.ComponentMin(Min, Vector2.ComponentMin(stroke.A, stroke.B) - radius);
            Max = Vector2.ComponentMax(Max, Vector2.ComponentMax(stroke.A, stroke.B) + radius);
        }
    }

    public Vector2 Min { get; }
    public Vector2 Max { get; }

    /// <summary>How far it is from the roads at most.</summary>
    public float Depth { get; }

    /// <summary>How far away its edge is, below 0 on it. No nearer than <paramref name="limit" /> when it's further than that.</summary>
    public float DistanceTo(Vector2 at, float limit)
    {
        if ((Vector2.Clamp(at, Min, Max) - at).LengthSquared > limit * limit) return limit;
        var nearest = limit;
        foreach (ref readonly var stroke in _strokes.AsSpan()) nearest = MathF.Min(nearest, stroke.DistanceTo(at));
        return nearest;
    }

    public bool IsSame(RoadFill other) => _strokes.AsSpan().SequenceEqual(other._strokes);

    /// <summary>What has to be paved at a junction, or null when its roads cover all ways through it.</summary>
    public static RoadFill? Of(RoadJunction junction)
    {
        var roads = new List<RoadLinks>(junction.Parts.Length);
        foreach (var part in junction.Parts)
            if (!roads.Contains(part.Road)) roads.Add(part.Road);
        RoadLayout[]? layouts = null;
        var last = 0;

        var strokes = new List<Stroke>();
        var depth = 0f;
        foreach (var way in junction.Connections)
        {
            var length = (way.B - way.A).Length + (way.C - way.B).Length + (way.D - way.C).Length;
            var steps = Math.Clamp((int)MathF.Ceiling(length / 0.75f), 4, 96);
            var wasOff = false;
            for (var i = 0; i <= steps; i++)
            {
                var (at, half) = PlaceAt(i);
                var ahead = way.At(MathF.Min(1f, (i + 0.5f) / steps)) - way.At(MathF.Max(0f, (i - 0.5f) / steps));
                var side = ahead.LengthSquared > 1e-8f ? Vector2.Normalize(new Vector2(-ahead.Y, ahead.X)) * (half * 0.8f) : Vector2.Zero;
                var outside = MathF.Max(OutsideAt(at), MathF.Max(OutsideAt(at - side), OutsideAt(at + side)));
                var isOff = outside > 0.05f;
                depth = MathF.Max(depth, outside + half * 0.2f + Beside);
                // From the last place on the road to the first one that's on it again.
                if (i > 0 && (isOff || wasOff))
                {
                    var (before, halfBefore) = PlaceAt(i - 1);
                    strokes.Add(new Stroke(before, at, MathF.Max(half, halfBefore) + Beside));
                }
                wasOff = isOff;
            }

            (Vector2 At, float Half) PlaceAt(int step) => (way.At(step / (float)steps), float.Lerp(way.From.Width, way.To.Width, step / (float)steps) * 0.5f);
        }
        if (strokes.Count == 0) return null;
        PaveRests(new RoadFill(strokes, depth), strokes, OutsideAt);
        return new RoadFill(strokes, depth);

        float OutsideAt(Vector2 at)
        {
            for (var i = 0; i < roads.Count; i++)
            {
                // The next place is most often on the same road.
                var road = roads[(last + i) % roads.Count];
                if (road.Path.NearestRow(at, road.Path.HalfWidth + road.Widest + 1f, out _) is not (>= 0 and var row)) continue;
                var place = road.Path.Locate(at, row - 2, row + 3);
                var (left, right) = road.EdgesAt(place.Along);
                if (place.Beyond > 0f || place.Side < left || place.Side > right) continue;
                last = (last + i) % roads.Count;
                return MathF.Max(left - place.Side, place.Side - right);
            }
            // Between them, where their corners are round.
            layouts ??= RoadLayout.Among(roads);
            var nearest = 30f;
            foreach (var layout in layouts)
                if (layout.Path.NearestRow(at, 30f, out _) is >= 0 and var row)
                    nearest = MathF.Min(nearest, layout.At(at, layout.Path.Locate(at, row - 2, row + 3)).Outside);
            return nearest;
        }
    }

    // Slivers of an island beside the way that was cut through it, and small pieces that are all around paved now.
    private static void PaveRests(RoadFill ways, List<Stroke> strokes, Func<Vector2, float> outsideAt)
    {
        const float around = 5f;
        const float radius = Cell * 1.2f;
        var from = ways.Min - new Vector2(around);
        var (width, height) = ((int)((ways.Max.X - from.X + around) / Cell) + 1, (int)((ways.Max.Y - from.Y + around) / Cell) + 1);
        var outside = new float[width * height];
        for (var i = 0; i < outside.Length; i++)
        {
            var at = At(i);
            var away = ways.DistanceTo(at, around);
            outside[i] = away >= around ? float.NaN : MathF.Min(away, away <= 0f ? 0f : outsideAt(at));
        }

        var seen = new bool[outside.Length];
        var piece = new List<int>();
        for (var first = 0; first < outside.Length; first++)
        {
            if (seen[first] || !(outside[first] > 0f)) continue;
            piece.Clear();
            piece.Add(first);
            seen[first] = true;
            var isOpen = false;
            for (var n = 0; n < piece.Count; n++)
            {
                var (x, y) = (piece[n] % width, piece[n] / width);
                foreach (var (dx, dy) in (ReadOnlySpan<(int, int)>)[(1, 0), (-1, 0), (0, 1), (0, -1)])
                {
                    if (x + dx < 0 || y + dy < 0 || x + dx >= width || y + dy >= height || float.IsNaN(outside[(y + dy) * width + x + dx]))
                    {
                        isOpen = true;
                        continue;
                    }
                    var next = (y + dy) * width + x + dx;
                    if (seen[next] || !(outside[next] > 0f)) continue;
                    seen[next] = true;
                    piece.Add(next);
                }
            }
            var isSmall = !isOpen && piece.Count * Cell * Cell < Small;
            foreach (var i in piece)
                if (isSmall || ways.DistanceTo(At(i), around) < 2.5f && !IsNearWide(i)) strokes.Add(new Stroke(At(i), At(i), radius));
        }

        Vector2 At(int i) => from + new Vector2(i % width, i / width) * Cell;

        // Whether it's part of a piece that's wide enough to stay.
        bool IsNearWide(int i)
        {
            const int reach = (int)(Thin / Cell) + 1;
            for (var dy = -reach; dy <= reach; dy++)
            for (var dx = -reach; dx <= reach; dx++)
            {
                var (x, y) = (i % width + dx, i / width + dy);
                if (x >= 0 && y >= 0 && x < width && y < height && outside[y * width + x] > Thin && (dx * dx + dy * dy) * Cell * Cell <= (Thin + Cell) * (Thin + Cell)) return true;
            }
            return false;
        }
    }
}
