using System.Globalization;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Import;

/// <summary>Knows which parts of the roads are bridges, and what they go over.</summary>
internal sealed class BridgeFinder
{
    /// <summary>A part of a line that's a bridge, in metres along the line.</summary>
    public readonly record struct Run(float From, float To);

    /// <summary>Where a bridge goes over something: between two points of a line, that far from the first to the second.</summary>
    /// <param name="Under">The same for the road below, or nothing when it's a railway, which stays on the ground.</param>
    /// <param name="Down">How much of the way to the clearance the road below makes, from 0 to 1.</param>
    public readonly record struct Crossing(int Line, int Segment, float T, (int Line, int Segment, float T)? Under, Vector2 At, float Clearance, float Down);

    private const float CellSize = 64f;

    // Points that were left out move a line by about this much.
    private const float Tolerance = 1f;

    // A road that goes on for this long can get all the way up or down.
    private const float Enough = 100f;

    // Shorter ones are where a line only touches a bridge.
    private const float Shortest = 3f;

    // Counts the room for the deck.
    private const float OverRoads = 4.5f + RoadProfile.DeckDepth;
    private const float OverPaths = 2.5f + RoadProfile.DeckDepth;
    private const float OverRails = 6f + RoadProfile.DeckDepth;

    private readonly Dictionary<(int, int), List<(Vector2 From, Vector2 To, int Layer)>> _bridges = [];
    private readonly List<List<Vector2>> _rails = [];

    public BridgeFinder(List<MapWay> ways)
    {
        foreach (var way in ways)
        {
            var isBridge = way["bridge"] is not (null or "no");
            if (way["railway"] is "rail" or "light_rail" or "subway")
            {
                if (!isBridge && way["tunnel"] is null or "no") _rails.Add(way.Points);
            }
            else if (isBridge && (way["highway"] ?? way["railway"]) is not null)
            {
                var layer = int.TryParse(way["layer"], CultureInfo.InvariantCulture, out var tagged) ? Math.Max(1, tagged) : 1;
                for (var i = 1; i < way.Points.Count; i++)
                    foreach (var cell in CellsOf(way.Points[i - 1], way.Points[i], Tolerance))
                        (CollectionsMarshal.GetValueRefOrAddDefault(_bridges, cell, out _) ??= []).Add((way.Points[i - 1], way.Points[i], layer));
            }
        }
    }

    /// <summary>The parts of a line that are bridges.</summary>
    public List<Run> RunsOf(List<Vector2> line)
    {
        var runs = new List<Run>();
        var along = 0f;
        for (var i = 1; i < line.Count; i++)
        {
            var (from, step) = (line[i - 1], line[i] - line[i - 1]);
            var length = step.Length;
            if (length > 0f && CellsOf(from, line[i], 0f).Any(_bridges.ContainsKey))
            {
                var parts = (int)MathF.Ceiling(length);
                for (var part = 0; part < parts; part++)
                {
                    if (LayerAt(from + step * (part + 0.5f) / parts, step / length) == 0) continue;
                    var (start, end) = (along + length * part / parts, along + length * (part + 1) / parts);
                    // One bridge after another is one, as is one with a gap from points that were left out.
                    if (runs.Count > 0 && start - runs[^1].To < Shortest) runs[^1] = runs[^1] with { To = end };
                    else runs.Add(new Run(start, end));
                }
            }
            along += length;
        }
        runs.RemoveAll(run => run.To - run.From < Shortest);
        return runs;
    }

    /// <summary>
    ///     Everything that bridges go over. Makes <paramref name="runs" /> longer where the map's bridge is too short for what's
    ///     under it, up to the next road that it meets.
    /// </summary>
    /// <param name="lines">All roads and paths, with the width of the paved ones and 0 for the others, which have no bridges.</param>
    public List<Crossing> CrossingsOf(IReadOnlyList<(List<Vector2> Points, float Width)> lines, List<Run>[] runs)
    {
        // What's crossed this far from a bridge is taken for a part of it.
        const float near = 25f;
        var alongs = new Dictionary<int, float[]>();
        var decks = new Dictionary<(int, int), List<(int Line, int Segment)>>();
        for (var line = 0; line < lines.Count; line++)
        {
            if (runs[line].Count == 0) continue;
            var points = lines[line].Points;
            var along = alongs[line] = new float[points.Count];
            for (var i = 1; i < points.Count; i++)
            {
                along[i] = along[i - 1] + (points[i] - points[i - 1]).Length;
                if (runs[line].Exists(run => run.From - near < along[i] && run.To + near > along[i - 1]))
                    foreach (var cell in CellsOf(points[i - 1], points[i], 0f))
                        (CollectionsMarshal.GetValueRefOrAddDefault(decks, cell, out _) ??= []).Add((line, i - 1));
            }
        }
        var used = new Dictionary<Vector2, int>();
        foreach (var (points, width) in lines)
            foreach (var point in points)
                if (width > 0f) CollectionsMarshal.GetValueRefOrAddDefault(used, point, out _)++;

        var crossings = new HashSet<Crossing>();
        for (var line = 0; line < lines.Count; line++)
            Cross(lines[line].Points, line, lines[line].Width > 0f ? OverRoads : OverPaths, MathF.Max(1f, lines[line].Width * 0.5f));
        foreach (var rail in _rails) Cross(rail, -1, OverRails, 2.5f);
        foreach (var own in runs)
            for (var i = own.Count - 1; i > 0; i--)
            {
                if (own[i].From - own[i - 1].To > Shortest) continue;
                own[i - 1] = new Run(MathF.Min(own[i - 1].From, own[i].From), MathF.Max(own[i - 1].To, own[i].To));
                own.RemoveAt(i);
            }
        return [.. crossings];

        void Cross(List<Vector2> points, int own, float clearance, float halfWidth)
        {
            for (var i = 1; i < points.Count; i++)
            {
                var (from, step) = (points[i - 1], points[i] - points[i - 1]);
                if (step.LengthSquared < 1e-6f) continue;
                foreach (var cell in CellsOf(from, points[i], 0f))
                {
                    if (!decks.TryGetValue(cell, out var here)) continue;
                    foreach (var (line, segment) in here)
                    {
                        var (a, b) = (lines[line].Points[segment], lines[line].Points[segment + 1]);
                        var turn = Vector2.PerpDot(b - a, step);
                        // Lines that share a point meet there.
                        if (line == own && Math.Abs(segment - i + 1) < 2 || MathF.Abs(turn) < 1e-4f || a == from || b == from || a == points[i] || b == points[i]) continue;
                        var (t, s) = (Vector2.PerpDot(from - a, step) / turn, Vector2.PerpDot(from - a, b - a) / turn);
                        if (t is < 0f or > 1f || s is < 0f or > 1f) continue;
                        var at = a + (b - a) * t;
                        var (layer, below) = (LayerAt(at, Vector2.Normalize(b - a)), own < 0 ? 0 : LayerAt(at, Vector2.Normalize(step)));
                        var sine = MathF.Abs(turn) / ((b - a).Length * step.Length);
                        // Of two roads that are bridges side by side, such as a street and its tram, neither is above. Beside a bridge
                        // the map doesn't say which is, unless only one of them has a bridge there.
                        var both = own >= 0 && alongs.TryGetValue(own, out var along) && IsNearBridge(own, along[i - 1] + (s * step).Length);
                        if (layer > 0 ? layer <= below || below == 0 && both && sine < 0.5f : below > 0 || both) continue;
                        if (!Reach(line, segment, alongs[line][segment] + (b - a).Length * t, halfWidth / MathF.Max(sine, 0.3f))) continue;
                        var room = Room(lines[line].Points, segment, at);
                        var under = own < 0 || below > 0 ? 0f : Room(points, i - 1, at);
                        // Lower where the roads would get too steep.
                        crossings.Add(new Crossing(line, segment, t, own < 0 ? null : (own, i - 1, s), at, clearance * MathF.Min(1f, (room + under) / 40f),
                            MathF.Max(0.25f, 0.9f - room / Enough) * under / Enough));
                    }
                }
            }
        }

        bool IsNearBridge(int line, float along) => runs[line].Exists(run => along > run.From - near && along < run.To + near);

        // How far a road goes on both ways before it meets another one, which leaves it that much room to rise or to go down.
        float Room(List<Vector2> points, int segment, Vector2 at)
        {
            var (back, on) = ((points[segment] - at).Length, (points[segment + 1] - at).Length);
            for (var i = segment; i > 0 && used.GetValueOrDefault(points[i]) < 2 && back < Enough; i--) back += (points[i] - points[i - 1]).Length;
            for (var i = segment + 1; i < points.Count - 1 && used.GetValueOrDefault(points[i]) < 2 && on < Enough; i++) on += (points[i + 1] - points[i]).Length;
            return MathF.Min(Enough, MathF.Min(back, on));
        }

        // Makes the bridge that's there reach over a crossing, with its sidewalks and the slope up to the end of the bridge.
        bool Reach(int line, int segment, float middle, float half)
        {
            const float beside = 7f;
            var (points, along) = (lines[line].Points, alongs[line]);
            var index = runs[line].FindIndex(run => middle > run.From - near && middle < run.To + near);
            if (index < 0) return false;
            var run = runs[line][index];
            var (first, last) = (MathF.Max(0f, middle - half - beside), MathF.Min(along[^1], middle + half + beside));
            // It doesn't grow over a place where another road joins.
            for (var i = segment; i >= 0 && along[i] >= first; i--)
                if (used.GetValueOrDefault(points[i]) > 1) first = MathF.Min(middle, along[i] + 1f);
            for (var i = segment + 1; i < points.Count && along[i] <= last; i++)
                if (used.GetValueOrDefault(points[i]) > 1) last = MathF.Max(middle, along[i] - 1f);
            runs[line][index] = new Run(MathF.Min(run.From, first), MathF.Max(run.To, last));
            return true;
        }
    }

    /// <summary>The roads with their bridges.</summary>
    /// <param name="roads">The paved ones, with their lines and the parts of these that are bridges.</param>
    public static LevelSpline[] Apply(IReadOnlyList<(LevelSpline Spline, List<Vector2> Points, List<Run> Runs)> roads)
    {
        // A bridge that starts on another road's, or goes on as one, has no end there.
        var shared = new Dictionary<Vector2, int>();
        foreach (var (_, points, runs) in roads)
            foreach (var point in PointsOnBridges(points, runs))
                CollectionsMarshal.GetValueRefOrAddDefault(shared, point, out _)++;

        var finished = new LevelSpline[roads.Count];
        for (var i = 0; i < finished.Length; i++)
        {
            var (spline, points, runs) = roads[i];
            finished[i] = spline;
            if (runs.Count == 0 || spline.Road is not { } road || RoadPath.Create(spline) is not { } path) continue;
            var length = LengthOf(points);
            var bridges = new List<RoadBridge>(runs.Count);
            foreach (var run in runs)
            {
                const float past = 50f;
                var from = run.From < Tolerance ? !spline.Closed && shared.GetValueOrDefault(points[0]) > 1 ? -past : 0f : Along(run.From);
                var to = run.To > length - Tolerance ? !spline.Closed && shared.GetValueOrDefault(points[^1]) > 1 ? path.Length + past : path.Length : Along(run.To);
                if (to > from) bridges.Add(new RoadBridge(MathF.Round(from, 2), MathF.Round(to, 2)));
            }
            finished[i] = spline with { Road = road with { Bridges = bridges } };

            // The road is a curve through the line's points.
            float Along(float along) => path.TryLocate(At(points, along), out var found, out _) ? found : along * path.Length / length;
        }
        return finished;

        static IEnumerable<Vector2> PointsOnBridges(List<Vector2> points, List<Run> runs)
        {
            var along = 0f;
            for (var i = 0; i < points.Count && runs.Count > 0; i++)
            {
                if (i > 0) along += (points[i] - points[i - 1]).Length;
                if (runs.Exists(run => along > run.From - Tolerance && along < run.To + Tolerance)) yield return points[i];
            }
        }
    }

    private static float LengthOf(List<Vector2> line)
    {
        var length = 0f;
        for (var i = 1; i < line.Count; i++) length += (line[i] - line[i - 1]).Length;
        return length;
    }

    private static Vector2 At(List<Vector2> line, float along)
    {
        for (var i = 1; i < line.Count; i++)
        {
            var length = (line[i] - line[i - 1]).Length;
            if (along <= length) return Vector2.Lerp(line[i - 1], line[i], along / MathF.Max(length, 1e-6f));
            along -= length;
        }
        return line[^1];
    }

    // The layer of the bridge that runs along a line at a place, or 0.
    private int LayerAt(Vector2 at, Vector2 direction)
    {
        var layer = 0;
        if (!_bridges.TryGetValue(CellOf(at), out var here)) return 0;
        foreach (var (from, to, own) in here)
        {
            var step = to - from;
            if (own <= layer || step.LengthSquared < 1e-6f) continue;
            var t = Math.Clamp(Vector2.Dot(at - from, step) / step.LengthSquared, 0f, 1f);
            if ((from + step * t - at).LengthSquared < Tolerance * Tolerance && MathF.Abs(Vector2.Dot(Vector2.Normalize(step), direction)) > 0.9f) layer = own;
        }
        return layer;
    }

    private static (int X, int Z) CellOf(Vector2 at) => ((int)MathF.Floor(at.X / CellSize), (int)MathF.Floor(at.Y / CellSize));

    private static IEnumerable<(int X, int Z)> CellsOf(Vector2 a, Vector2 b, float reach)
    {
        var (min, max) = (CellOf(Vector2.ComponentMin(a, b) - new Vector2(reach)), CellOf(Vector2.ComponentMax(a, b) + new Vector2(reach)));
        for (var z = min.Z; z <= max.Z; z++)
        for (var x = min.X; x <= max.X; x++)
            yield return (x, z);
    }
}
