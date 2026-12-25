using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Import;

/// <summary>Geometry of lines and outlines in world XZ.</summary>
internal static class Lines
{
    /// <summary>The line with points no further apart than <paramref name="longest" /> and none closer than <paramref name="shortest" />, except its ends.</summary>
    public static List<Vector2> Space(List<Vector2> line, float shortest, float longest)
    {
        var spaced = new List<Vector2> { line[0] };
        for (var i = 1; i < line.Count; i++)
        {
            var step = line[i] - spaced[^1];
            var length = step.Length;
            if (length < shortest)
            {
                // The end stays where it is, since other lines may start there.
                if (i < line.Count - 1) continue;
                if (spaced.Count > 1) spaced[^1] = line[i];
                else if (length > 0f) spaced.Add(line[i]);
                continue;
            }
            var parts = (int)MathF.Ceiling(length / longest);
            var from = spaced[^1];
            for (var part = 1; part < parts; part++) spaced.Add(from + step * part / parts);
            spaced.Add(line[i]);
        }
        return spaced;
    }

    /// <summary>
    ///     Joins lines that go on from one another where they were split. Of those that <paramref name="canJoin" /> allows, the
    ///     straightest go together, and none that turn sharply. A line may be turned around when <paramref name="canTurn" />.
    /// </summary>
    public static List<(T Kind, List<Vector2> Points)> Join<T>(List<(T Kind, List<Vector2> Points)> lines, Func<T, T, bool> canJoin, Func<T, bool> canTurn)
    {
        const float straightest = 0.5f; // the cosine of the sharpest turn
        var ends = new Dictionary<Vector2, List<(int Line, bool AtEnd)>>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Points.Count < 2 || lines[i].Points[0] == lines[i].Points[^1]) continue;
            Add(lines[i].Points[0], (i, false));
            Add(lines[i].Points[^1], (i, true));
        }

        var next = new Dictionary<(int Line, bool AtEnd), (int Line, bool AtEnd)>();
        var candidates = new List<(float Straightness, (int, bool) A, (int, bool) B)>();
        foreach (var here in ends.Values)
        {
            candidates.Clear();
            for (var a = 0; a < here.Count; a++)
            for (var b = a + 1; b < here.Count; b++)
            {
                var (kind, other) = (lines[here[a].Line].Kind, lines[here[b].Line].Kind);
                if (here[a].Line == here[b].Line || !canJoin(kind, other)) continue;
                if (here[a].AtEnd == here[b].AtEnd && !(canTurn(kind) && canTurn(other))) continue;
                var straightness = -Vector2.Dot(Away(here[a]), Away(here[b]));
                if (straightness > straightest) candidates.Add((straightness, here[a], here[b]));
            }
            candidates.Sort((a, b) => b.Straightness.CompareTo(a.Straightness));
            foreach (var (_, a, b) in candidates)
                if (!next.ContainsKey(a) && !next.ContainsKey(b)) (next[a], next[b]) = (b, a);
        }

        var joined = new List<(T, List<Vector2>)>();
        var done = new bool[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            if (done[i]) continue;
            // Back to the first of the lines that go together, which is any of them when they go round.
            var first = (Line: i, AtEnd: false);
            while (next.TryGetValue(first, out var before) && before.Line != i) first = (before.Line, !before.AtEnd);
            var points = new List<Vector2>();
            var at = first;
            while (!done[at.Line])
            {
                done[at.Line] = true;
                var part = CollectionsMarshal.AsSpan(lines[at.Line].Points);
                for (var k = points.Count == 0 ? 0 : 1; k < part.Length; k++) points.Add(at.AtEnd ? part[^(k + 1)] : part[k]);
                if (!next.TryGetValue((at.Line, !at.AtEnd), out at)) break;
            }
            // Turned around only when some of its lines were, unless none may be.
            if (first.AtEnd && !canTurn(lines[i].Kind)) points.Reverse();
            joined.Add((lines[first.Line].Kind, points));
        }
        return joined;

        void Add(Vector2 at, (int, bool) end)
        {
            if (!ends.TryGetValue(at, out var here)) ends[at] = here = [];
            here.Add(end);
        }

        // The direction in which a line leaves its end.
        Vector2 Away((int Line, bool AtEnd) end)
        {
            var points = lines[end.Line].Points;
            return ((end.AtEnd ? points[^2] : points[1]) - (end.AtEnd ? points[^1] : points[0])).Normalized();
        }
    }

    /// <summary>
    ///     Cuts a line where it comes back to within <paramref name="reach" /> of itself, as the two tracks of a tram line do that
    ///     turns around at its end, and where it gets longer than <paramref name="longest" />. Always at a point, the straightest
    ///     one there is.
    /// </summary>
    public static List<List<Vector2>> Untangle(List<Vector2> line, float reach, float longest)
    {
        var pieces = new List<List<Vector2>>();
        var cells = new Dictionary<(int, int), List<int>>();
        var along = new float[line.Count];
        for (var i = 1; i < line.Count; i++) along[i] = along[i - 1] + (line[i] - line[i - 1]).Length;
        var isClosed = line[0] == line[^1];
        var first = 0;
        for (var i = 1; i < line.Count; i++)
        {
            var from = along[i] - along[first] > longest ? IndexAt(along[i] - longest * 0.3f) : Return(i);
            if (from >= 0 && i - first > 1)
            {
                var cut = i - 1;
                for (var k = Math.Max(first + 1, from); k < i; k++)
                    if (Turn(k) > Turn(cut) + 1e-4f) cut = k;
                pieces.Add(line[first..(cut + 1)]);
                first = cut;
                cells.Clear();
                for (var k = first + 1; k < i; k++) Remember(k);
            }
            Remember(i);
        }
        pieces.Add(line[first..]);
        return pieces;

        int IndexAt(float distance)
        {
            var index = first + 1;
            while (along[index] < distance) index++;
            return index;
        }

        // A point of this piece that the line has come back to, or -1.
        int Return(int i)
        {
            var (cx, cz) = Cell(line[i]);
            for (var z = cz - 1; z <= cz + 1; z++)
            for (var x = cx - 1; x <= cx + 1; x++)
                foreach (var k in cells.GetValueOrDefault((x, z), []))
                {
                    // The piece after that point, or the one before it.
                    if (along[i] - along[k] < reach * 6f || isClosed && first == 0 && i > line.Count / 2 && along[^1] - along[i] + along[k] < reach * 6f) continue;
                    if (Distance(line[i], line[k], line[k + 1]) < reach || k > first && Distance(line[i], line[k - 1], line[k]) < reach) return k;
                }
            return -1;
        }

        static float Distance(Vector2 at, Vector2 a, Vector2 b)
        {
            var step = b - a;
            return (a + step * Math.Clamp(Vector2.Dot(at - a, step) / MathF.Max(step.LengthSquared, 1e-6f), 0f, 1f) - at).Length;
        }

        // The cosine of how much the line turns at a point.
        float Turn(int k) => Vector2.Dot((line[k] - line[k - 1]).Normalized(), (line[k + 1] - line[k]).Normalized());

        void Remember(int k) => (CollectionsMarshal.GetValueRefOrAddDefault(cells, Cell(line[k]), out _) ??= []).Add(k);

        // Points are at most this far apart, so that both ends of a piece near a point are in a cell beside its own.
        static (int X, int Z) Cell(Vector2 at) => ((int)MathF.Floor(at.X / 48f), (int)MathF.Floor(at.Y / 48f));
    }

    public static float Area(List<Vector2> outline)
    {
        var sum = 0f;
        // Relative to one of its points, which keeps the products small.
        for (var i = 2; i < outline.Count; i++) sum += Vector2.PerpDot(outline[i - 1] - outline[0], outline[i] - outline[0]);
        return sum * 0.5f;
    }

    /// <summary>The outline with a cut to each of the holes in it, so that it goes around them too.</summary>
    public static List<Vector2> CutOut(List<Vector2> outline, List<List<Vector2>> holes)
    {
        if (holes.Count == 0) return outline;
        var cut = new List<Vector2>(outline);
        foreach (var hole in holes)
        {
            if (hole.Count < 3) continue;
            // ponytail: goes to the closest corner, which could be past another hole.
            var (from, to, nearest) = (0, 0, float.MaxValue);
            for (var i = 0; i < cut.Count; i++)
            for (var k = 0; k < hole.Count; k++)
                if ((cut[i] - hole[k]).LengthSquared < nearest) (from, to, nearest) = (i, k, (cut[i] - hole[k]).LengthSquared);
            var around = new List<Vector2>(hole.Count + 2);
            var step = Area(hole) > 0f == Area(outline) > 0f ? hole.Count - 1 : 1;
            for (var k = 0; k <= hole.Count; k++) around.Add(hole[(to + k * step) % hole.Count]);
            around.Add(cut[from]);
            cut.InsertRange(from + 1, around);
        }
        return cut;
    }

    public static float Around(List<Vector2> outline)
    {
        var sum = (outline[0] - outline[^1]).Length;
        for (var i = 1; i < outline.Count; i++) sum += (outline[i] - outline[i - 1]).Length;
        return sum;
    }

    public static (Vector2 Min, Vector2 Max) Bounds(List<Vector2> points)
    {
        var (min, max) = (points[0], points[0]);
        foreach (var point in points) (min, max) = (Vector2.ComponentMin(min, point), Vector2.ComponentMax(max, point));
        return (min, max);
    }

    public static bool Contains(List<Vector2> outline, Vector2 at)
    {
        var inside = false;
        for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
        {
            var (a, b) = (outline[i], outline[j]);
            if (a.Y > at.Y != b.Y > at.Y && at.X < (b.X - a.X) * (at.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    public static float DistanceTo(List<Vector2> outline, Vector2 at) => Distance(outline, at, isClosed: true);

    /// <summary>How far a place is from a line that doesn't go back to its start.</summary>
    public static float DistanceToLine(List<Vector2> line, Vector2 at) => Distance(line, at, isClosed: false);

    private static float Distance(List<Vector2> points, Vector2 at, bool isClosed)
    {
        var nearest = float.MaxValue;
        for (int i = isClosed ? 0 : 1, j = isClosed ? points.Count - 1 : 0; i < points.Count; j = i++)
        {
            var (a, along) = (points[j], points[i] - points[j]);
            var t = Math.Clamp(Vector2.Dot(at - a, along) / MathF.Max(along.LengthSquared, 1e-6f), 0f, 1f);
            nearest = MathF.Min(nearest, (a + along * t - at).LengthSquared);
        }
        return MathF.Sqrt(nearest);
    }

    /// <summary>The outline without the points that are within <paramref name="tolerance" /> of the line between the others.</summary>
    public static List<Vector2> Simplify(List<Vector2> outline, float tolerance)
    {
        // Split at the two points that are furthest apart from the first.
        var far = 0;
        for (var i = 1; i < outline.Count; i++)
            if ((outline[i] - outline[0]).LengthSquared > (outline[far] - outline[0]).LengthSquared) far = i;
        List<Vector2> ring = [.. outline, outline[0]];
        var keep = new bool[ring.Count];
        keep[0] = keep[far] = true;
        var parts = new Stack<(int From, int To)>([(0, far), (far, ring.Count - 1)]);
        while (parts.TryPop(out var part))
        {
            var (worst, distance) = (-1, tolerance * tolerance);
            var along = ring[part.To] - ring[part.From];
            for (var i = part.From + 1; i < part.To; i++)
            {
                var t = Math.Clamp(Vector2.Dot(ring[i] - ring[part.From], along) / MathF.Max(along.LengthSquared, 1e-6f), 0f, 1f);
                var off = (ring[part.From] + along * t - ring[i]).LengthSquared;
                if (off > distance) (worst, distance) = (i, off);
            }
            if (worst < 0) continue;
            keep[worst] = true;
            parts.Push((part.From, worst));
            parts.Push((worst, part.To));
        }
        var simple = new List<Vector2>();
        for (var i = 0; i < outline.Count; i++)
            if (keep[i]) simple.Add(outline[i]);
        return simple.Count >= 3 ? simple : outline;
    }

    /// <summary>The outline moved outwards by <paramref name="distance" />, or inwards when it's negative.</summary>
    public static List<Vector2> Grow(List<Vector2> outline, float distance)
    {
        var side = Area(outline) > 0f ? 1f : -1f;
        var grown = new List<Vector2>(outline.Count);
        for (var i = 0; i < outline.Count; i++)
        {
            var before = (outline[i] - outline[i == 0 ? ^1 : i - 1]).Normalized();
            var after = (outline[(i + 1) % outline.Count] - outline[i]).Normalized();
            var outwards = new Vector2(before.Y + after.Y, -before.X - after.X) * side;
            // Further out at a corner, up to a limit.
            var length = MathF.Max(outwards.LengthSquared * 0.5f, 0.8f);
            grown.Add(outline[i] + outwards * (distance / length));
        }
        return grown;
    }

    /// <summary>
    ///     The heights closest to <paramref name="heights" /> that never rise from one to the next. Those with a high weight
    ///     move the least.
    /// </summary>
    public static float[] Falling(ReadOnlySpan<float> heights, ReadOnlySpan<float> weights)
    {
        var steps = new List<(float Height, float Weight, int Count)>();
        for (var i = 0; i < heights.Length; i++)
        {
            var step = (Height: heights[i], Weight: weights[i], Count: 1);
            while (steps.Count > 0 && steps[^1].Height < step.Height)
            {
                var last = steps[^1];
                steps.RemoveAt(steps.Count - 1);
                var weight = last.Weight + step.Weight;
                step = ((last.Height * last.Weight + step.Height * step.Weight) / weight, weight, last.Count + step.Count);
            }
            steps.Add(step);
        }
        var falling = new float[heights.Length];
        var at = 0;
        foreach (var step in steps)
            for (var i = 0; i < step.Count; i++) falling[at++] = step.Height;
        return falling;
    }
}
