using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Water;

/// <summary>A stream that <see cref="WaterGenerator" /> laid out: the course to carve and the water that runs along it.</summary>
public readonly record struct GeneratedStream(LevelSpline Course, LevelWaterBody Water);

/// <summary>The lakes and streams that <see cref="WaterGenerator" /> found room for.</summary>
public sealed record GeneratedWater(IReadOnlyList<LevelWaterBody> Lakes, IReadOnlyList<GeneratedStream> Streams);

/// <summary>
///     Finds where water would gather and run on a level's terrain. Rain runs downhill into the hollows, which fill as far
///     as the ground that drains into them can keep them filled, and brim over into streams.
/// </summary>
public static class WaterGenerator
{
    private const float Cell = 3f; // metres
    private const int MaxSide = 700; // cells
    private const float MinLakeDepth = 0.7f;
    private const float MinPondArea = 250f; // of the smaller ponds in a hollow that has a larger one
    private const float Freeboard = 0.3f; // from a brimming lake to the lowest point around it
    private const float MinStreamLength = 45f;
    private const float PointSpacing = 11f; // of a stream's course

    private static readonly (int X, int Z, float Distance)[] Around =
    [
        (1, 0, 1f), (0, 1, 1f), (-1, 0, 1f), (0, -1, 1f),
        (1, 1, 1.4142135f), (-1, 1, 1.4142135f), (-1, -1, 1.4142135f), (1, -1, 1.4142135f)
    ];

    private sealed class Grid(Vector2 origin, int side)
    {
        public readonly int Side = side;
        public readonly float[] Height = new float[side * side];
        public readonly bool[] Taken = new bool[side * side]; // by roads, objects and water

        public Vector2 At(int cell) => origin + new Vector2(cell % Side, cell / Side) * Cell;

        public int CellAt(Vector2 at)
        {
            var x = (int)MathF.Round((at.X - origin.X) / Cell);
            var z = (int)MathF.Round((at.Y - origin.Y) / Cell);
            return x < 0 || z < 0 || x >= Side || z >= Side ? -1 : z * Side + x;
        }

        public int Next(int cell, int direction)
        {
            var x = cell % Side + Around[direction].X;
            var z = cell / Side + Around[direction].Z;
            return x < 0 || z < 0 || x >= Side || z >= Side ? -1 : z * Side + x;
        }
    }

    private sealed class Lake
    {
        public required List<int> Cells;
        public float Level;
        public readonly List<int> Overflow = []; // from the lake to where the ground falls away from it, if it brims over
        public int Outlet => Overflow.Count > 0 ? Overflow[^1] : -1;
        public float Inflow;
        public bool Kept;
    }

    private sealed class River
    {
        public readonly List<(List<LevelSplinePoint> Points, float Width, float Fall)> Reaches = [];
        public Lake? From;
        public Lake? Lake; // that it runs into
        public River? Joined; // that it runs into
        public bool Kept;
    }

    /// <summary>Lays out water within <paramref name="radius" /> metres of <paramref name="center" />. Changes nothing.</summary>
    /// <param name="wetness">From 0 for a dry country with few ponds to 1 for a wet one with brimming lakes and many streams.</param>
    public static GeneratedWater Generate(World world, Vector2 center, float radius, float wetness = 0.5f)
    {
        wetness = Math.Clamp(wetness, 0f, 1f);
        // Takes in the ground further out too, because water runs in from there.
        var around = new Vector2(radius * 1.5f + 150f);
        var (min, max) = (center - around, center + around);
        if (world.Level is { Bounds: { } bounds, IsVoidOutside: true })
        {
            min = Vector2.ComponentMax(min, bounds.MinWorld);
            max = Vector2.ComponentMin(max, bounds.MaxWorld);
        }
        var side = Math.Min((int)(MathF.Min(max.X - min.X, max.Y - min.Y) / Cell) + 1, MaxSide);
        if (side < 16) return new GeneratedWater([], []);
        var level = world.Level;
        var hasWater = level is { WaterBodies.Count: > 0 };
        var grid = new Grid((min + max - new Vector2((side - 1) * Cell)) * 0.5f, side);
        Parallel.For(0, side, z =>
        {
            for (var x = 0; x < side; x++)
            {
                var at = grid.At(z * side + x);
                grid.Height[z * side + x] = world.EvalHeight(at.X, at.Y);
                grid.Taken[z * side + x] = hasWater && world.QueryWater(at.X, at.Y).InWater;
            }
        });
        MarkTaken(level, grid);

        var lakes = FindLakes(grid, wetness);
        var rivers = FindStreams(grid, lakes, wetness);
        Keep(grid, lakes, rivers, center, radius);
        var bodies = new List<LevelWaterBody>();
        foreach (var lake in lakes)
            if (lake.Kept)
                bodies.Add(ToBody(grid, lake, bodies.Count + 1));
        var streams = new List<GeneratedStream>();
        foreach (var river in rivers)
            if (river.Kept)
                foreach (var (points, width, fall) in river.Reaches)
                    streams.Add(ToStream(points, width, fall, streams.Count + 1));
        return new GeneratedWater(bodies, streams);
    }

    // Keeps the water in the circle, and what its streams run out of and into.
    private static void Keep(Grid grid, List<Lake> lakes, List<River> rivers, Vector2 center, float radius)
    {
        foreach (var lake in lakes)
        {
            var near = 0;
            foreach (var cell in lake.Cells)
                if ((grid.At(cell) - center).LengthSquared < radius * radius)
                    near++;
            lake.Kept = near * 2 > lake.Cells.Count;
        }
        foreach (var river in rivers) river.Kept = (river.Reaches[0].Points[0].Position.Xz - center).LengthSquared < radius * radius;
        bool added;
        do
        {
            added = false;
            foreach (var river in rivers)
            {
                if (!river.Kept) continue;
                added |= river.From is { Kept: false } || river.Lake is { Kept: false } || river.Joined is { Kept: false };
                if (river.From is { } from) from.Kept = true;
                if (river.Lake is { } lake) lake.Kept = true;
                if (river.Joined is { } joined) joined.Kept = true;
            }
        } while (added);
    }

    private static void MarkTaken(Level? level, Grid grid)
    {
        if (level is null) return;
        foreach (var placed in level.Objects) Mark(placed.Position.Xz);
        foreach (var spawn in level.Spawns) Mark(spawn.Position);
        foreach (var spline in level.Splines)
        {
            if (spline.Points.Count < 2) continue;
            foreach (var sample in LevelSplineMath.SampleBySpacing(spline, Cell)) Mark(sample.Position.Xz);
        }

        void Mark(Vector2 at)
        {
            if (grid.CellAt(at) is >= 0 and var cell) grid.Taken[cell] = true;
        }
    }

    /// <summary>
    ///     Floods the ground from <paramref name="seeds" /> upwards. Every cell gets the neighbour its water runs to, and the
    ///     order they were reached in, which goes downhill when it's read backwards.
    /// </summary>
    private static (int[] Next, List<int> Order, float[] Filled) Flood(Grid grid, IEnumerable<(int Cell, float Level)> seeds)
    {
        var count = grid.Height.Length;
        var next = new int[count];
        var filled = new float[count];
        var order = new List<int>(count);
        var reached = new bool[count];
        var queue = new PriorityQueue<int, (float Level, int Sequence)>();
        var sequence = 0;
        foreach (var (cell, level) in seeds)
        {
            if (reached[cell]) continue;
            reached[cell] = true;
            next[cell] = -1;
            filled[cell] = level;
            queue.Enqueue(cell, (level, sequence++));
        }
        while (queue.TryDequeue(out var cell, out _))
        {
            order.Add(cell);
            for (var d = 0; d < Around.Length; d++)
            {
                var neighbour = grid.Next(cell, d);
                if (neighbour < 0 || reached[neighbour]) continue;
                reached[neighbour] = true;
                next[neighbour] = cell;
                filled[neighbour] = MathF.Max(filled[cell], grid.Height[neighbour]);
                queue.Enqueue(neighbour, (filled[neighbour], sequence++));
            }
        }
        // Where the ground falls, water takes the steepest way rather than the way the flood came.
        foreach (var cell in order)
        {
            if (next[cell] < 0) continue;
            var steepest = 0f;
            for (var d = 0; d < Around.Length; d++)
            {
                var neighbour = grid.Next(cell, d);
                if (neighbour < 0 || filled[neighbour] >= filled[cell]) continue;
                var slope = (filled[cell] - filled[neighbour]) / Around[d].Distance;
                if (slope <= steepest) continue;
                steepest = slope;
                next[cell] = neighbour;
            }
        }
        return (next, order, filled);
    }

    private static IEnumerable<(int, float)> Edges(Grid grid)
    {
        for (var i = 0; i < grid.Side; i++)
        {
            yield return (i, grid.Height[i]);
            yield return ((grid.Side - 1) * grid.Side + i, grid.Height[(grid.Side - 1) * grid.Side + i]);
            yield return (i * grid.Side, grid.Height[i * grid.Side]);
            yield return (i * grid.Side + grid.Side - 1, grid.Height[i * grid.Side + grid.Side - 1]);
        }
    }

    private static List<Lake> FindLakes(Grid grid, float wetness)
    {
        var (next, order, filled) = Flood(grid, Edges(grid));
        var drained = new float[grid.Height.Length];
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var cell = order[i];
            drained[cell] += Cell * Cell;
            if (next[cell] >= 0) drained[next[cell]] += drained[cell];
        }

        var lakes = new List<Lake>();
        var seen = new bool[grid.Height.Length];
        var hollow = new List<int>();
        // How much of the ground that drains into a lake it covers.
        var share = float.Lerp(0.04f, 0.36f, wetness);
        var smallest = float.Lerp(4000f, 500f, wetness);
        for (var start = 0; start < seen.Length; start++)
        {
            if (seen[start] || filled[start] - grid.Height[start] < 0.05f) continue;
            hollow.Clear();
            hollow.Add(start);
            seen[start] = true;
            var brim = filled[start];
            var catchment = 0f;
            for (var i = 0; i < hollow.Count; i++)
            {
                catchment = MathF.Max(catchment, drained[hollow[i]]);
                for (var d = 0; d < Around.Length; d++)
                {
                    var neighbour = grid.Next(hollow[i], d);
                    if (neighbour < 0 || seen[neighbour] || filled[neighbour] != brim || grid.Height[neighbour] >= brim) continue;
                    seen[neighbour] = true;
                    hollow.Add(neighbour);
                }
            }

            hollow.Sort((a, b) => grid.Height[a].CompareTo(grid.Height[b]));
            var bottom = grid.Height[hollow[0]];
            // A stream keeps the hollows on its way full.
            var full = catchment >= StreamCatchment(wetness) ? hollow.Count : (int)(catchment * share / (Cell * Cell));
            if (MathF.Min(full, hollow.Count) * Cell * Cell < (catchment >= StreamCatchment(wetness) ? MinPondArea : smallest)) continue;
            var level = full < hollow.Count ? MathF.Min(grid.Height[hollow[full]], brim - Freeboard) : brim - Freeboard;
            var brims = full >= hollow.Count;
            foreach (var cell in hollow)
            {
                if (!grid.Taken[cell] || grid.Height[cell] - 0.5f >= level) continue;
                level = grid.Height[cell] - 0.5f; // stay clear of what already stands here
                brims = false;
                break;
            }
            if (level - bottom < MinLakeDepth) continue;
            Split(grid, hollow, level, brims ? Overflow(grid, hollow, next, drained, level) : [], lakes);
        }
        lakes.Sort((a, b) => b.Cells.Count.CompareTo(a.Cells.Count));
        return lakes;
    }

    // The way from a hollow's edge to where the ground has fallen below its water, so that what leaves it can't run back.
    private static List<int> Overflow(Grid grid, List<int> hollow, int[] next, float[] drained, float level)
    {
        var edge = hollow[0];
        foreach (var cell in hollow)
            if (drained[cell] > drained[edge])
                edge = cell;
        var way = new List<int>();
        for (var cell = edge; cell >= 0; cell = next[cell])
        {
            way.Add(cell);
            if (grid.Height[cell] < level - 0.2f && cell != edge) return way;
        }
        return []; // it leaves the area before that
    }

    // Below its brim, a hollow can hold several ponds.
    private static void Split(Grid grid, List<int> hollow, float level, List<int> overflow, List<Lake> lakes)
    {
        var left = new HashSet<int>();
        foreach (var cell in hollow)
            if (grid.Height[cell] < level)
                left.Add(cell);
        var first = lakes.Count;
        foreach (var start in hollow)
        {
            if (!left.Remove(start)) continue;
            var cells = new List<int> { start };
            for (var i = 0; i < cells.Count; i++)
                for (var d = 0; d < Around.Length; d++)
                    if (grid.Next(cells[i], d) is >= 0 and var neighbour && left.Remove(neighbour))
                        cells.Add(neighbour);
            if (cells.Count * Cell * Cell >= MinPondArea && level - grid.Height[start] >= MinLakeDepth)
                lakes.Add(new Lake { Cells = cells, Level = level });
        }
        if (overflow.Count == 0 || lakes.Count == first) return;

        // The pond nearest to the edge is the one that brims over.
        var edge = grid.At(overflow[0]);
        var (nearest, from, best) = (lakes[first], -1, float.MaxValue);
        for (var i = first; i < lakes.Count; i++)
            foreach (var cell in lakes[i].Cells)
            {
                var distance = (grid.At(cell) - edge).LengthSquared;
                if (distance < best) (nearest, from, best) = (lakes[i], cell, distance);
            }
        var steps = Math.Max((int)MathF.Ceiling(MathF.Sqrt(best) / Cell), 1);
        for (var i = 0; i < steps; i++)
        {
            var cell = grid.CellAt(Vector2.Lerp(grid.At(from), edge, (float)i / steps));
            if (nearest.Overflow.Count == 0 || nearest.Overflow[^1] != cell) nearest.Overflow.Add(cell);
        }
        nearest.Overflow.AddRange(overflow);
    }

    private static List<River> FindStreams(Grid grid, List<Lake> lakes, float wetness)
    {
        var lakeAt = new Dictionary<int, Lake>();
        foreach (var lake in lakes)
            foreach (var cell in lake.Cells)
                lakeAt[cell] = lake;
        // Lead streams around what stands in the way, if there is a way around.
        for (var i = 0; i < grid.Height.Length; i++)
            if (grid.Taken[i])
                grid.Height[i] += 3f;
        var seeds = new List<(int, float)>(lakeAt.Count);
        foreach (var (cell, lake) in lakeAt) seeds.Add((cell, lake.Level));
        seeds.Sort();
        var (next, order, _) = Flood(grid, [.. Edges(grid), .. seeds]);

        // How much ground drains through each cell. A lake passes on what it gets once all of it has arrived.
        var drained = new float[grid.Height.Length];
        var waiting = new int[grid.Height.Length];
        var lakeWaiting = new Dictionary<Lake, int>();
        foreach (var lake in lakes) lakeWaiting[lake] = 0;
        foreach (var cell in order)
        {
            if (lakeAt.ContainsKey(cell) || next[cell] < 0) continue;
            if (lakeAt.TryGetValue(next[cell], out var into)) lakeWaiting[into]++;
            else waiting[next[cell]]++;
        }
        foreach (var lake in lakes)
            if (lake.Outlet >= 0 && !lakeAt.ContainsKey(lake.Outlet))
                waiting[lake.Outlet]++;
        var ready = new Queue<int>();
        foreach (var cell in order)
            if (!lakeAt.ContainsKey(cell) && waiting[cell] == 0)
                ready.Enqueue(cell);
        foreach (var lake in lakes)
            if (lakeWaiting[lake] == 0)
                Spill(lake);
        while (ready.TryDequeue(out var cell))
        {
            drained[cell] += Cell * Cell;
            if (next[cell] < 0) continue;
            if (lakeAt.TryGetValue(next[cell], out var into))
            {
                into.Inflow += drained[cell];
                if (--lakeWaiting[into] == 0) Spill(into);
                continue;
            }
            Pass(next[cell], drained[cell]);
        }

        // A stream starts where enough ground drains together, and its bed gets wider with every one that joins it.
        var enough = StreamCatchment(wetness);
        var sources = new List<int>();
        var fed = new bool[grid.Height.Length];
        foreach (var cell in order)
            if (drained[cell] >= enough && !lakeAt.ContainsKey(cell) && next[cell] >= 0 && drained[next[cell]] >= enough)
                fed[next[cell]] = true;
        foreach (var cell in order)
            if (drained[cell] >= enough && !lakeAt.ContainsKey(cell) && !fed[cell])
                sources.Add(cell);
        foreach (var lake in lakes)
            if (lake.Outlet >= 0 && drained[lake.Outlet] >= enough && !sources.Contains(lake.Outlet))
                sources.Add(lake.Outlet);
        sources.Sort((a, b) => Length(b).CompareTo(Length(a))); // main stems first, tributaries end in them

        var rivers = new List<River>();
        var surface = new Dictionary<int, (float Level, River River)>(); // of the water in the cells that streams run through
        var path = new List<int>();
        foreach (var source in sources)
        {
            path.Clear();
            var end = float.NaN;
            var from = lakes.Find(l => l.Outlet == source);
            var river = new River { From = from };
            if (from is not null) path.AddRange(from.Overflow.GetRange(1, Math.Max(from.Overflow.Count - 2, 0))); // the first is under the lake
            for (var cell = source; cell >= 0; cell = next[cell])
            {
                if (lakeAt.TryGetValue(cell, out var into))
                {
                    end = into.Level;
                    river.Lake = into;
                    break;
                }
                path.Add(cell);
                if (!surface.TryGetValue(cell, out var joined)) continue;
                (end, river.Joined) = joined;
                break;
            }
            // It would wash away a road that it can't get around.
            if (path.Count * Cell < MinStreamLength || path.Exists(c => grid.Taken[c])) continue;
            Trace(grid, path, drained, river, end, surface);
            rivers.Add(river);
        }
        return rivers;

        void Pass(int cell, float area)
        {
            drained[cell] += area;
            if (--waiting[cell] == 0) ready.Enqueue(cell);
        }

        void Spill(Lake lake)
        {
            if (lake.Outlet < 0 || lakeAt.ContainsKey(lake.Outlet)) return;
            Pass(lake.Outlet, lake.Inflow + lake.Cells.Count * Cell * Cell);
        }

        int Length(int cell)
        {
            var length = 0;
            for (; cell >= 0 && !lakeAt.ContainsKey(cell); cell = next[cell]) length++;
            return length;
        }
    }

    // How much ground it takes to feed a stream, in square metres.
    private static float StreamCatchment(float wetness) => float.Lerp(240_000f, 50_000f, wetness);

    private static float WidthOf(float drained) => 0.7f + 0.0052f * MathF.Sqrt(drained);

    // Turns a run of cells into splines, each as wide as what it carries.
    private static void Trace(Grid grid, List<int> path, float[] drained, River river, float end,
        Dictionary<int, (float Level, River River)> surface)
    {
        var from = river.From;
        var widths = new float[path.Count];
        var carried = from is null ? 0f : drained[from.Outlet];
        for (var i = 0; i < widths.Length; i++)
        {
            carried = MathF.Max(carried, drained[path[i]]);
            widths[i] = WidthOf(carried);
        }

        // Rounds off the grid's corners.
        var line = new Vector2[path.Count];
        for (var i = 0; i < line.Length; i++) line[i] = grid.At(path[i]);
        for (var pass = 0; pass < 6; pass++)
        {
            var before = line[0];
            for (var i = 1; i < line.Length - 1; i++)
            {
                var here = line[i];
                line[i] = here * 0.5f + (before + line[i + 1]) * 0.25f;
                before = here;
            }
        }
        // Slow water wanders from side to side, a few widths at a time.
        for (var i = 1; i < line.Length - 1; i++)
        {
            var width = widths[i];
            var a = Math.Max(i - 6, 0);
            var b = Math.Min(i + 6, line.Length - 1);
            var fall = (grid.Height[path[a]] - grid.Height[path[b]]) / ((b - a) * Cell);
            var ends = MathF.Min(1f, MathF.Min(i, line.Length - 1 - i) / 8f);
            var along = line[Math.Min(i + 1, line.Length - 1)] - line[i - 1];
            if (along.LengthSquared < 1e-6f) continue;
            along.Normalize();
            var bend = MathF.Sin(i * Cell / (width * 1.9f + 4f)) + 0.6f * MathF.Sin(i * Cell / (width * 3.1f + 5f) + 1.7f);
            line[i] += new Vector2(-along.Y, along.X) * (bend * ends * width * 0.75f * Math.Clamp(1f - fall * 7f, 0.1f, 1f));
        }

        // The water never runs uphill: it cuts through what stands in its way.
        var level = new float[path.Count];
        var low = from?.Level ?? float.MaxValue;
        for (var i = 0; i < level.Length; i++)
        {
            var ground = grid.Height[path[i]];
            if (from is null || i >= from.Overflow.Count - 2) low = MathF.Min(low, ground - 0.35f);
            level[i] = low;
        }
        if (!float.IsNaN(end))
        {
            var last = level.Length - 1;
            for (var i = last; i >= 0 && level[i] < end; i--) level[i] = end;
            // Comes down to what it runs into over its last few metres.
            var reach = Math.Min(8, last);
            var top = level[last - reach];
            for (var i = last - reach; i <= last; i++) level[i] = MathF.Min(level[i], float.Lerp(top, end, (i - last + reach) / (float)Math.Max(reach, 1)));
        }
        for (var i = 1; i < level.Length - 1; i++) level[i] = MathF.Min(level[i], (level[i - 1] + level[i + 1]) * 0.5f);
        for (var i = 1; i < level.Length; i++) level[i] = MathF.Min(level[i], level[i - 1]);
        for (var i = 0; i < path.Count; i++) surface.TryAdd(path[i], (level[i], river));

        var spacing = Math.Max(2, (int)(PointSpacing / Cell));
        var start = 0;
        while (start < path.Count - 1)
        {
            var width = widths[Math.Min(start + 4, path.Count - 1)];
            var stop = start + 1;
            while (stop < path.Count - 1 && widths[stop] < width * 2.2f) stop++;
            if (path.Count - 1 - stop < 5) stop = path.Count - 1;
            var points = new List<LevelSplinePoint>();
            // Overlaps the reach before it, so that no gap opens between them.
            for (var i = Math.Max(start - 1, 0); i < stop; i += spacing) points.Add(Point(i));
            points.Add(Point(stop));
            river.Reaches.Add((points, width, (level[start] - level[stop]) / MathF.Max((stop - start) * Cell, 1f)));
            start = stop;
        }

        LevelSplinePoint Point(int i) => new(new Vector3(line[i].X, level[i] - SurfaceOffset, line[i].Y));
    }

    private const float SurfaceOffset = -0.12f; // from a stream's banks down to its water

    private static GeneratedStream ToStream(List<LevelSplinePoint> points, float width, float fall, int number)
    {
        var course = new LevelSpline
        {
            Name = $"Stream {number}",
            Kind = SplineKind.River,
            Width = MathF.Round(width, 1),
            BlendWidth = MathF.Round(1.6f + width * 0.8f, 1),
            ChannelDepth = MathF.Round(0.30f + width * 0.13f, 2),
            MaterialId = SurfaceMaterialTable.BuiltInDirt,
            ClearVegetation = false,
            Points = points
        };
        var water = new LevelWaterBody
        {
            Name = $"Stream {number} Water",
            Kind = WaterBodyKind.River,
            SplineId = course.Id,
            Elevation = SurfaceOffset,
            Center = points[0].Position.Xz,
            WaveScale = 0.12f,
            Clarity = 2.2f,
            FlowSpeed = MathF.Round(Math.Clamp(0.45f + 7f * MathF.Sqrt(MathF.Max(fall, 0f)) * 0.6f, 0.4f, 2.6f), 2),
            FoamThreshold = 0.12f,
            Roughness = 0.05f
        };
        return new GeneratedStream(course, water);
    }

    private static LevelWaterBody ToBody(Grid grid, Lake lake, int number)
    {
        // Reaches under the banks, so that the ground itself draws the shore.
        var cells = new HashSet<int>(lake.Cells);
        var edge = lake.Cells;
        for (var ring = 0; ring < 4; ring++)
        {
            var added = new List<int>();
            foreach (var cell in edge)
                for (var d = 0; d < Around.Length; d++)
                    if (grid.Next(cell, d) is >= 0 and var neighbour && grid.Height[neighbour] >= lake.Level && cells.Add(neighbour))
                        added.Add(neighbour);
            edge = added;
        }
        var outline = Outline(grid, cells);
        var center = Vector2.Zero;
        foreach (var point in outline) center += point;
        center = new Vector2(MathF.Round(center.X / outline.Count), MathF.Round(center.Y / outline.Count));
        var polygon = new Vector2[outline.Count];
        for (var i = 0; i < polygon.Length; i++) polygon[i] = outline[i] - center;
        var area = lake.Cells.Count * Cell * Cell;
        return new LevelWaterBody
        {
            Name = area < 1500f ? $"Pond {number}" : $"Lake {number}",
            Kind = WaterBodyKind.Lake,
            Elevation = MathF.Round(lake.Level, 2),
            Center = center,
            Polygon = polygon,
            // The wind raises higher waves the further it blows over open water.
            WaveScale = MathF.Round(Math.Clamp(MathF.Sqrt(area) / 260f, 0.06f, 0.8f), 2),
            Clarity = area < 1500f ? 2.2f : 3.5f,
            FoamThreshold = area < 6000f ? 0f : 0.10f,
            Roughness = 0.04f
        };
    }

    // The outer edge of a set of cells, with the points that a straight line can do without left out.
    private static List<Vector2> Outline(Grid grid, HashSet<int> cells)
    {
        var edges = new Dictionary<(int X, int Z), List<(int X, int Z)>>();
        foreach (var cell in cells)
        {
            var (x, z) = (cell % grid.Side, cell / grid.Side);
            if (!Inside(x, z - 1)) Add((x, z), (x + 1, z));
            if (!Inside(x + 1, z)) Add((x + 1, z), (x + 1, z + 1));
            if (!Inside(x, z + 1)) Add((x + 1, z + 1), (x, z + 1));
            if (!Inside(x - 1, z)) Add((x, z + 1), (x, z));
        }
        var longest = new List<(int X, int Z)>();
        while (edges.Count > 0)
        {
            var loop = new List<(int X, int Z)>();
            var at = default((int X, int Z));
            foreach (var key in edges.Keys)
            {
                at = key;
                break;
            }
            while (edges.TryGetValue(at, out var ways))
            {
                loop.Add(at);
                var to = ways[^1];
                ways.RemoveAt(ways.Count - 1);
                if (ways.Count == 0) edges.Remove(at);
                at = to;
            }
            if (loop.Count > longest.Count) longest = loop;
        }

        var corner = grid.At(0) - new Vector2(Cell * 0.5f);
        var points = longest.ConvertAll(p => corner + new Vector2(p.X, p.Z) * Cell);
        var kept = new List<Vector2>();
        var half = points.Count / 2;
        kept.Add(points[0]);
        Simplify(points, 0, half, kept);
        kept.Add(points[half]);
        Simplify(points, half, points.Count - 1, kept);
        return kept;

        bool Inside(int x, int z) => x >= 0 && z >= 0 && x < grid.Side && z < grid.Side && cells.Contains(z * grid.Side + x);

        void Add((int, int) a, (int, int) b)
        {
            if (!edges.TryGetValue(a, out var ways)) edges[a] = ways = [];
            ways.Add(b);
        }
    }

    // Douglas-Peucker: adds the points between two others that lie further than half a cell off the line between them.
    private static void Simplify(List<Vector2> points, int first, int last, List<Vector2> kept)
    {
        var along = points[last] - points[first];
        var length = along.Length;
        var furthest = Cell * 0.75f;
        var at = -1;
        for (var i = first + 1; i < last; i++)
        {
            var offset = points[i] - points[first];
            var distance = length > 1e-3f ? MathF.Abs(along.X * offset.Y - along.Y * offset.X) / length : offset.Length;
            if (distance <= furthest) continue;
            furthest = distance;
            at = i;
        }
        if (at < 0) return;
        Simplify(points, first, at, kept);
        kept.Add(points[at]);
        Simplify(points, at, last, kept);
    }
}
