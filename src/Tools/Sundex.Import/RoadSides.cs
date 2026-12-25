using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Import;

/// <summary>What the map says about the sidewalk on one side of a road.</summary>
internal enum SidewalkTag : byte
{
    Unknown,
    None,
    Beside,

    /// <summary>It's a way of its own.</summary>
    Separate
}

/// <summary>Gives roads the sidewalks and crosswalks that the map has as ways and points of their own.</summary>
internal sealed class RoadSides
{
    private const float Step = 2f;

    // A sidewalk this far from the roadway is taken for the road's own, which then goes all the way to it.
    // ponytail: a strip of grass between the two is lost. Sidewalks further away aren't built.
    private const float Beside = 4.5f;

    // One that's further away, such as past a frontage road, shows that there's none beside the road itself.
    private const float Beyond = 15f;

    // Nobody walks between two roads that are closer than this.
    private const float Median = 6f;

    // Shorter pieces are where the map's sidewalk ends at a crossing, not a sidewalk that begins or ends.
    private const float Shortest = 16f;

    private readonly SegmentGrid _sidewalks = new();
    private readonly SegmentGrid _roads = new();
    private readonly List<LevelSpline> _splines = [];
    private readonly List<(SidewalkTag Left, SidewalkTag Right)> _tags = [];

    public RoadSides(List<MapWay> ways)
    {
        foreach (var way in ways)
            if (way["footway"] == "sidewalk" && way["tunnel"] is null or "no") _sidewalks.Add(way.Points, -1, 0f);
    }

    public static (SidewalkTag Left, SidewalkTag Right) TagsOf(MapWay way)
    {
        var both = Read(way["sidewalk:both"]);
        var (left, right) = way["sidewalk"] switch
        {
            "both" or "yes" => (SidewalkTag.Beside, SidewalkTag.Beside),
            "left" => (SidewalkTag.Beside, SidewalkTag.None),
            "right" => (SidewalkTag.None, SidewalkTag.Beside),
            "no" or "none" => (SidewalkTag.None, SidewalkTag.None),
            "separate" => (SidewalkTag.Separate, SidewalkTag.Separate),
            _ => (both, both)
        };
        return (Read(way["sidewalk:left"]) is var l and not SidewalkTag.Unknown ? l : left,
            Read(way["sidewalk:right"]) is var r and not SidewalkTag.Unknown ? r : right);

        static SidewalkTag Read(string? value) => value switch
        {
            "yes" => SidewalkTag.Beside,
            "no" or "none" => SidewalkTag.None,
            "separate" => SidewalkTag.Separate,
            _ => SidewalkTag.Unknown
        };
    }

    /// <summary>Adds a paved road. Its profile has the sidewalks that it gets where the map doesn't know better.</summary>
    public void Add(LevelSpline road, SidewalkTag left, SidewalkTag right)
    {
        var points = road.Points.Select(p => p.Position.Xz).ToList();
        if (road.Closed) points.Add(points[0]);
        _roads.Add(points, _splines.Count, road.Width * 0.5f);
        _splines.Add(road);
        _tags.Add((left, right));
    }

    /// <summary>The roads in the order they were added, with their sidewalks and with crosswalks at <paramref name="crossings" />.</summary>
    public LevelSpline[] Finish(List<Vector2> crossings)
    {
        var crosswalks = CrosswalksAt(crossings);
        var finished = new LevelSpline[_splines.Count];
        Parallel.For(0, finished.Length, i =>
        {
            var spline = _splines[i];
            finished[i] = spline;
            if (spline.Road is not { HasRails: false } road || RoadPath.Create(spline) is not { } path) return;
            var stretches = new List<RoadStretch>();
            var left = SidewalksOf(i, path, right: false, _tags[i].Left, road.LeftSidewalk, stretches);
            var right = SidewalksOf(i, path, right: true, _tags[i].Right, road.RightSidewalk, stretches);
            var details = crosswalks.TryGetValue(i, out var at) ? DetailsOf(path, at) : [];
            if (left == road.LeftSidewalk && right == road.RightSidewalk && stretches.Count == 0 && details.Count == 0) return;
            finished[i] = spline with
            {
                Road = road with
                {
                    LeftSidewalk = left, RightSidewalk = right, Stretches = stretches, Details = details,
                    // Edge lines are for roads without a curb.
                    EdgeLines = road.EdgeLines && left == 0f && right == 0f
                }
            };
        });
        return finished;
    }

    // The width along most of one side. What's different elsewhere goes to the stretches.
    private float SidewalksOf(int road, RoadPath path, bool right, SidewalkTag tag, float usual, List<RoadStretch> stretches)
    {
        if (tag is SidewalkTag.None or SidewalkTag.Beside || tag == SidewalkTag.Unknown && usual == 0f && _sidewalks.IsEmpty) return usual;
        var runs = new List<(float To, float Width)>();
        var count = Math.Max(1, (int)MathF.Round(path.Length / Step));
        for (var i = 0; i < count; i++)
        {
            var width = WidthAt((i + 0.5f) * path.Length / count);
            var to = (i + 1f) * path.Length / count;
            if (runs.Count > 0 && runs[^1].Width == width) runs[^1] = (to, width);
            else runs.Add((to, width));
        }
        // The shortest one first, which goes to the wider of its neighbours.
        while (runs.Count > 1)
        {
            var (shortest, length) = (0, float.MaxValue);
            for (var i = 0; i < runs.Count; i++)
                if (runs[i].To - (i > 0 ? runs[i - 1].To : 0f) is var own && own < length) (shortest, length) = (i, own);
            if (length >= Shortest) break;
            var into = shortest == 0 ? 1 : shortest == runs.Count - 1 || runs[shortest - 1].Width >= runs[shortest + 1].Width ? shortest - 1 : shortest + 1;
            var width = runs[into].Width;
            runs[shortest] = (runs[shortest].To, width);
            for (var i = runs.Count - 2; i >= 0; i--)
                if (runs[i].Width == runs[i + 1].Width) runs.RemoveAt(i);
        }

        var lengths = new Dictionary<float, float>();
        var from = 0f;
        foreach (var (to, width) in runs)
        {
            lengths[width] = lengths.GetValueOrDefault(width) + to - from;
            from = to;
        }
        var most = lengths.MaxBy(l => l.Value).Key;
        from = 0f;
        for (var i = 0; i < runs.Count; i++)
        {
            // Past the ends, so that the first and the last one don't taper off there.
            if (runs[i].Width != most)
                stretches.Add(new RoadStretch(i == 0 ? -2f : from, i == runs.Count - 1 ? path.Length + 2f : runs[i].To,
                    right ? null : runs[i].Width, right ? runs[i].Width : null));
            from = runs[i].To;
        }
        return most;

        float WidthAt(float along)
        {
            var (at, direction) = path.At(along);
            var outward = new Vector2(-direction.Y, direction.X) * (right ? 1f : -1f);
            // From a little inside the roadway, whose width is often a guess.
            var mapped = _sidewalks.Along(at.Xz, outward, path.HalfWidth - 1.5f, path.HalfWidth + Beyond, -1) - path.HalfWidth;
            if (mapped <= Beside) return MathF.Round(Math.Clamp((mapped - RoadProfile.CurbWidth) * 2f, 1.5f, 3f) * 2f) * 0.5f;
            if (tag == SidewalkTag.Separate || mapped < float.MaxValue) return 0f;
            return _roads.Along(at.Xz, outward, path.HalfWidth, path.HalfWidth + Median, road) < float.MaxValue ? 0f : usual;
        }
    }

    // The crossings on each road.
    private Dictionary<int, List<Vector2>> CrosswalksAt(List<Vector2> crossings)
    {
        var found = new Dictionary<int, List<Vector2>>();
        var near = new List<(int Road, float Distance, Vector2 Direction)>();
        foreach (var at in crossings)
        {
            near.Clear();
            _roads.Near(at, 2f, near);
            near.RemoveAll(n => _splines[n.Road].Road is not { HasRails: false });
            if (near.Count == 0) continue;
            var nearest = near.MinBy(n => n.Distance);
            // Where roads meet, the map often has a crossing in the middle of them.
            if (near.Exists(n => n.Distance < 1f && MathF.Abs(Vector2.Dot(n.Direction, nearest.Direction)) < 0.8f)) continue;
            // A road that's in two parts there has half of the crosswalk on each.
            foreach (var road in near.Where(n => n.Distance < nearest.Distance + 0.5f && MathF.Abs(Vector2.Dot(n.Direction, nearest.Direction)) > 0.8f)
                         .Select(n => n.Road).Distinct())
                (CollectionsMarshal.GetValueRefOrAddDefault(found, road, out _) ??= []).Add(at);
        }
        return found;
    }

    private static List<RoadDetail> DetailsOf(RoadPath path, List<Vector2> crossings)
    {
        var details = new List<RoadDetail>();
        foreach (var at in crossings)
            if (path.TryLocate(at, out var along, out _) && !details.Exists(d => MathF.Abs(d.Along - along) < 4f))
                details.Add(RoadDetail.Create(RoadDetailKind.Crosswalk, along, 0f));
        return details;
    }

    /// <summary>Pieces of lines by where they are.</summary>
    private sealed class SegmentGrid
    {
        private const float CellSize = 32f;
        private readonly Dictionary<(int, int), List<(Vector2 From, Vector2 To, int Id, float Half)>> _cells = [];

        public bool IsEmpty => _cells.Count == 0;

        public void Add(List<Vector2> line, int id, float half)
        {
            for (var i = 1; i < line.Count; i++)
            {
                var (from, to) = (line[i - 1], line[i]);
                var (min, max) = (Cell(Vector2.ComponentMin(from, to)), Cell(Vector2.ComponentMax(from, to)));
                for (var z = min.Z; z <= max.Z; z++)
                for (var x = min.X; x <= max.X; x++)
                    (CollectionsMarshal.GetValueRefOrAddDefault(_cells, (x, z), out _) ??= []).Add((from, to, id, half));
            }
        }

        /// <summary>
        ///     How far the first line that runs across <paramref name="direction" /> is from a place, up to its edge, or
        ///     <see cref="float.MaxValue" /> when there's none in between the two distances.
        /// </summary>
        public float Along(Vector2 at, Vector2 direction, float nearest, float furthest, int except)
        {
            var best = float.MaxValue;
            const float widest = 12f;
            var (a, b) = (at + direction * nearest, at + direction * (furthest + widest));
            var (min, max) = (Cell(Vector2.ComponentMin(a, b)), Cell(Vector2.ComponentMax(a, b)));
            for (var z = min.Z; z <= max.Z; z++)
            for (var x = min.X; x <= max.X; x++)
            {
                if (!_cells.TryGetValue((x, z), out var here)) continue;
                foreach (var (from, to, id, half) in here)
                {
                    if (id >= 0 && id == except) continue;
                    var step = to - from;
                    var across = Vector2.PerpDot(direction, step);
                    // At least 60 degrees from the direction.
                    if (MathF.Abs(across) < 0.866f * step.Length || step.LengthSquared < 1e-6f) continue;
                    var t = Vector2.PerpDot(from - at, direction) / across;
                    if (t is < 0f or > 1f) continue;
                    var distance = Vector2.PerpDot(from - at, step) / across;
                    if (distance >= nearest && distance - half <= furthest) best = MathF.Min(best, distance - half);
                }
            }
            return best;
        }

        public void Near(Vector2 at, float reach, List<(int Id, float Distance, Vector2 Direction)> found)
        {
            var (min, max) = (Cell(at - new Vector2(reach)), Cell(at + new Vector2(reach)));
            for (var z = min.Z; z <= max.Z; z++)
            for (var x = min.X; x <= max.X; x++)
            {
                if (!_cells.TryGetValue((x, z), out var here)) continue;
                foreach (var (from, to, id, _) in here)
                {
                    var step = to - from;
                    if (step.LengthSquared < 1e-6f) continue;
                    var t = Math.Clamp(Vector2.Dot(at - from, step) / step.LengthSquared, 0f, 1f);
                    var distance = (from + step * t - at).Length;
                    if (distance <= reach) found.Add((id, distance, step.Normalized()));
                }
            }
        }

        private static (int X, int Z) Cell(Vector2 at) => ((int)MathF.Floor(at.X / CellSize), (int)MathF.Floor(at.Y / CellSize));
    }
}
