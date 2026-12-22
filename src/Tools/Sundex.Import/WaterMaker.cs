using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>Turns OpenStreetMap's water into lakes and rivers with beds in the ground.</summary>
internal sealed class WaterMaker
{
    // How far a lake's water reaches past its outline, so that the ground makes the shoreline.
    private const float PastShore = 6f;

    private sealed record Lake(string Name, List<Vector2> Outline, List<List<Vector2>> Islands, float Height, float MeanWidth)
    {
        public (Vector2 Min, Vector2 Max) Bounds { get; } = Lines.Bounds(Outline);

        /// <summary>Half the width of the bed along the shore.</summary>
        public float ShoreBed { get; } = Math.Clamp(MeanWidth * 0.1f, 2f, 12f);

        public bool Contains(Vector2 at)
        {
            if (at.X < Bounds.Min.X || at.Y < Bounds.Min.Y || at.X > Bounds.Max.X || at.Y > Bounds.Max.Y || !Lines.Contains(Outline, at)) return false;
            foreach (var island in Islands)
                if (Lines.Contains(island, at)) return false;
            return true;
        }
    }

    private sealed record Course(string Name, bool IsRiver, float? Width);

    private readonly GroundGrid _ground;
    private readonly List<Lake> _lakes = [];
    private readonly List<(List<Vector2> Points, (Vector2 Min, Vector2 Max) Bounds)> _banks = []; // outlines of rivers
    private readonly List<(Course Kind, List<Vector2> Points)> _courses = [];

    public WaterMaker(List<MapOutline> outlines, List<MapWay> ways, GroundGrid ground)
    {
        _ground = ground;
        foreach (var way in ways)
        {
            // They should be drawn downstream, but not all are.
            const float certain = 3f;
            if (way["waterway"] is not ("river" or "stream" or "canal") || way.Points.Count < 2 || way["tunnel"] is not (null or "no")) continue;
            var width = float.TryParse(way["width"], CultureInfo.InvariantCulture, out var metres) && metres is > 0.3f and < 500f ? metres : (float?)null;
            if (_ground.HeightNear(way.Points[0]) < _ground.HeightNear(way.Points[^1]) - certain) way.Points.Reverse();
            _courses.Add((new Course(way["name"] ?? (way["waterway"] == "stream" ? "Stream" : "River"), way["waterway"] != "stream", width), way.Points));
        }

        foreach (var outline in outlines)
        {
            if (outline["water"] is "wastewater" or "pool" or "fountain" or "reflecting_pool") continue;
            var points = Lines.Simplify(outline.Points, 0.75f);
            var (area, around) = (MathF.Abs(Lines.Area(points)), Lines.Around(points));
            if (points.Count < 3 || area < 300f) continue;
            // A river's outline isn't level like a lake. Some are only tagged as water, but no lake is that drawn out.
            if (outline["water"] is "river" or "canal" or "stream" or "ditch" || outline["waterway"] == "riverbank" || around * around > 250f * area)
            {
                _banks.Add((points, Lines.Bounds(points)));
                continue;
            }
            var name = outline["name"] ?? (area < 5000f ? "Pond" : "Lake");
            _lakes.Add(new Lake(name, points, outline.Islands, SurfaceOf(points), 2f * area / around));
        }
    }

    // The heights show the water's surface, and the ground around it, which is higher except below a dam.
    private float SurfaceOf(List<Vector2> outline)
    {
        var heights = new List<float>();
        foreach (var at in Lines.Space([.. outline, outline[0]], 5f, 20f)) heights.Add(_ground.HeightNear(at));
        var (min, max) = Lines.Bounds(outline);
        var (x0, z0, x1, z1) = _ground.CellsBetween(min, max);
        for (var z = z0; z <= z1; z++)
        for (var x = x0; x <= x1; x++)
            if (Lines.Contains(outline, _ground.At(x, z))) heights.Add(_ground.Heights[z * _ground.Side + x]);
        heights.Sort();
        return heights[heights.Count * 3 / 10];
    }

    /// <summary>Digs the beds of lakes into the measured heights, and keeps the ground around them above the water.</summary>
    public void CarveLakes()
    {
        const float rim = GroundGrid.Spacing * 1.5f;
        const float deepest = 14f;
        foreach (var lake in _lakes)
        {
            var (x0, z0, x1, z1) = _ground.CellsBetween(lake.Bounds.Min - new Vector2(rim), lake.Bounds.Max + new Vector2(rim));
            Parallel.For(z0, z1 + 1, z =>
            {
                for (var x = x0; x <= x1; x++)
                {
                    var at = _ground.At(x, z);
                    ref var height = ref _ground.Heights[z * _ground.Side + x];
                    var toShore = Lines.DistanceTo(lake.Outline, at);
                    // What's dug right beside the shore would pull down the ground outside it. The shore's own bed is there.
                    if (lake.Contains(at) && toShore > lake.ShoreBed * 0.8f)
                        height = MathF.Min(height, lake.Height - MathF.Min(1.2f + 0.1f * toShore, deepest));
                    else if (toShore < rim) height = MathF.Max(height, lake.Height + 0.6f);
                }
            });
        }
    }

    public void AddTo(Level level, World world)
    {
        var order = 0;
        var heights = new Dictionary<Vector2, float>(); // of the courses so far
        var courses = Lines.Join(_courses, (a, b) => a.Name == b.Name && a.IsRiver == b.IsRiver, _ => false);
        // Those that others run into come first.
        courses.Sort((a, b) => a.Kind.IsRiver != b.Kind.IsRiver ? b.Kind.IsRiver.CompareTo(a.Kind.IsRiver) : b.Points.Count.CompareTo(a.Points.Count));
        foreach (var (kind, points) in courses)
        {
            var width = kind.Width ?? WidthOf(points) ?? (kind.IsRiver ? 7f : 1.8f);
            foreach (var stretch in OutsideLakes(Lines.Space(points, 2f, 25f)))
                AddCourse(level, world, kind, stretch, width, heights, ref order);
        }
        foreach (var lake in _lakes) AddLake(level, lake, ref order);
        level.NotifyWaterBodiesChanged();
        level.SyncSplines();
        var banks = new List<LevelSpline>();
        foreach (var lake in _lakes) AddBanks(world, lake, banks, ref order);
        level.Splines.AddRange(banks);
    }

    private static void AddCourse(Level level, World world, Course kind, List<(Vector2 At, float? Lake)> stretch, float width, Dictionary<Vector2, float> known, ref int order)
    {
        if (stretch.Count < 2) return;
        var (ground, weights) = (new float[stretch.Count], new float[stretch.Count]);
        for (var i = 0; i < stretch.Count; i++)
        {
            var (at, lake) = stretch[i];
            ground[i] = world.HeightWithoutSplines(at.X, at.Y) - (kind.IsRiver ? 0.6f : 0.25f);
            weights[i] = 1f;
            // Where it meets a lake or another course, that one says how high it is.
            if (lake is { } surface || known.TryGetValue(at, out surface)) (ground[i], weights[i]) = (surface, 1000f);
        }
        var heights = FallingIn(ground, weights, out var offDown);
        // The ways that made it up may be too short or level to tell.
        Array.Reverse(ground);
        Array.Reverse(weights);
        var upwards = FallingIn(ground, weights, out var offUp);
        if (offUp < offDown * 0.8f)
        {
            heights = upwards;
            stretch.Reverse();
        }
        const float deepest = 30f;
        var points = new List<LevelSplinePoint>();
        var cuts = new List<float>();
        for (var i = 0; i < stretch.Count; i++)
        {
            // Evened out, since it falls in steps otherwise. The mean of falling heights still falls.
            var (sum, count) = (0f, 0);
            var reach = Math.Min(2, Math.Min(i, stretch.Count - 1 - i));
            for (var k = -reach; k <= reach; k++, count++) sum += heights[i + k];
            var at = stretch[i].At;
            var cut = MathF.Abs(world.HeightWithoutSplines(at.X, at.Y) - sum / count);
            if (cut > deepest)
            {
                // A few on the map run over a hill.
                Add(ref order);
                continue;
            }
            points.Add(new LevelSplinePoint(new Vector3(at.X, sum / count, at.Y)));
            known.TryAdd(at, sum / count);
            cuts.Add(cut);
        }
        Add(ref order);

        void Add(ref int order)
        {
            if (points.Count >= 2)
            {
                // The deeper it has to cut in, the wider its banks.
                // ponytail: one width for the whole course. Moving it to the lowest ground nearby would follow gorges better,
                // which the measured heights are too coarse to have where the map has them.
                cuts.Sort();
                var spline = new LevelSpline
                {
                    Name = kind.Name, Kind = SplineKind.River, Width = width,
                    BlendWidth = Math.Clamp(MathF.Max(width * 0.5f, cuts[cuts.Count * 9 / 10] * 1.5f), 2f, 20f),
                    ChannelDepth = Math.Clamp(width * 0.15f, 0.35f, 3f), Points = [.. points], Stamp = order++
                };
                level.Splines.Add(spline);
                level.WaterBodies.Add(new LevelWaterBody
                {
                    Name = kind.Name, Kind = WaterBodyKind.River, SplineId = spline.Id, Elevation = 0f, FlowSpeed = kind.IsRiver ? 0.8f : 1.2f
                });
            }
            points.Clear();
            cuts.Clear();
        }
    }

    // Falling heights that would rather cut into the ground than lie above it, and how far off they are.
    private static float[] FallingIn(float[] ground, float[] weights, out float off)
    {
        var pull = weights.ToArray();
        var heights = Lines.Falling(ground, pull);
        for (var pass = 0; pass < 4; pass++)
        {
            for (var i = 0; i < pull.Length; i++) pull[i] = weights[i] * (heights[i] > ground[i] ? 8f : 1f);
            heights = Lines.Falling(ground, pull);
        }
        off = 0f;
        for (var i = 0; i < heights.Length; i++) off += MathF.Abs(heights[i] - ground[i]);
        return heights;
    }

    // Twice as far as its banks are on average, or null when its outline isn't there.
    private float? WidthOf(List<Vector2> course)
    {
        var distances = new List<float>();
        foreach (var at in course)
        foreach (var (points, (min, max)) in _banks)
        {
            if (at.X < min.X || at.Y < min.Y || at.X > max.X || at.Y > max.Y || !Lines.Contains(points, at)) continue;
            distances.Add(Lines.DistanceTo(points, at));
            break;
        }
        if (distances.Count * 3 < course.Count) return null;
        distances.Sort();
        return Math.Clamp(distances[distances.Count / 2] * 2f, 3f, 200f);
    }

    // The parts of a course outside lakes, each with the lake's height at the ends that reach into one.
    private List<List<(Vector2 At, float? Lake)>> OutsideLakes(List<Vector2> course)
    {
        var parts = new List<List<(Vector2, float?)>>();
        var part = new List<(Vector2, float?)>();
        float? before = null;
        for (var i = 0; i < course.Count; i++)
        {
            float? inside = null;
            foreach (var lake in _lakes)
                if (lake.Contains(course[i])) inside = lake.Height;
            if (inside is null)
            {
                if (before is not null) part.Add((course[i - 1], before));
                part.Add((course[i], null));
            }
            else if (part.Count > 0)
            {
                part.Add((course[i], inside));
                parts.Add(part);
                part = [];
            }
            before = inside;
        }
        if (part.Count > 0) parts.Add(part);
        return parts;
    }

    private static void AddLake(Level level, Lake lake, ref int order)
    {
        // The measured ground is too coarse for a shoreline, so a shallow bed runs along it.
        var half = lake.ShoreBed;
        if (lake.MeanWidth < GroundGrid.Spacing)
        {
            // Nor does a pond show in it.
            var (from, to) = LongestAcross(lake.Outline);
            var length = (to - from).Length;
            var width = MathF.Min(MathF.Abs(Lines.Area(lake.Outline)) / length, length);
            var inset = (to - from) / length * MathF.Min(width * 0.5f, length * 0.4f);
            Add(level, lake.Name + " bed", [from + inset, (from + to) * 0.5f, to - inset], false, width * 0.9f, lake.Height - 0.4f, 1.1f, ref order);
        }
        Add(level, lake.Name + " shore", Lines.Space(Lines.Grow(lake.Outline, 1f - half), 2f, 40f), true, half * 2f, lake.Height - 0.35f, 0.4f, ref order);
        var (min, max) = lake.Bounds;
        var centre = (min + max) * 0.5f;
        level.WaterBodies.Add(new LevelWaterBody
        {
            Name = lake.Name, Elevation = lake.Height, Center = centre, HalfExtents = (max - min) * 0.5f,
            Polygon = Lines.Grow(lake.Outline, PastShore).ConvertAll(at => at - centre)
        });

        static void Add(Level level, string name, List<Vector2> points, bool closed, float width, float height, float depth, ref int order)
        {
            if (points.Count < (closed ? 3 : 2)) return;
            level.Splines.Add(new LevelSpline
            {
                Name = name, Kind = SplineKind.River, Closed = closed, Width = width, BlendWidth = 5f, ChannelDepth = depth,
                Points = points.ConvertAll(at => new LevelSplinePoint(new Vector3(at.X, height, at.Y))), Stamp = order++
            });
        }
    }

    // Along dams and on level land, the ground beside the water can be lower than it. A low bank keeps the water in there.
    private static void AddBanks(World world, Lake lake, List<LevelSpline> banks, ref int order)
    {
        var outline = Lines.Grow(lake.Outline, PastShore + 0.5f);
        var ring = Lines.Space([.. outline, outline[0]], 4f, 10f);
        ring.RemoveAt(ring.Count - 1);
        if (ring.Count < 3) return;
        var isLow = new bool[ring.Count];
        for (var i = 0; i < isLow.Length; i++)
        {
            var (at, along) = (ring[i], (ring[(i + 1) % ring.Count] - ring[i == 0 ? ^1 : i - 1]).Normalized());
            var across = new Vector2(along.Y, -along.X) * 4f;
            // Not where a river runs in or out.
            isLow[i] = MathF.Min(world.EvalHeight(at.X, at.Y), world.EvalHeight(at.X - 0.5f * along.Y, at.Y + 0.5f * along.X)) < lake.Height + 0.15f
                       && !IsRiver(at) && !IsRiver(at + across) && !IsRiver(at - across);
        }
        var first = Array.IndexOf(isLow, false);
        if (first < 0)
        {
            Add(ring, true, ref order);
            return;
        }
        var run = new List<Vector2>();
        for (var i = 0; i <= isLow.Length; i++)
        {
            var at = (first + i) % isLow.Length;
            if (isLow[at]) run.Add(ring[at]);
            else
            {
                if (run.Count >= 2) Add(run, false, ref order);
                run = [];
            }
        }

        bool IsRiver(Vector2 at) => world.QueryWater(at.X, at.Y) is { InWater: true, SurfaceY: var y } && MathF.Abs(y - lake.Height) > 1e-3f;

        void Add(List<Vector2> points, bool closed, ref int order) => banks.Add(new LevelSpline
        {
            Name = lake.Name + " bank", Kind = SplineKind.Trail, Closed = closed, Width = 3f, BlendWidth = 4f, ClearVegetation = false,
            MaterialId = SurfaceMaterialTable.BuiltInGrass, Stamp = order++,
            Points = points.ConvertAll(at => new LevelSplinePoint(new Vector3(at.X, lake.Height + 0.35f, at.Y)))
        });
    }

    private static (Vector2 From, Vector2 To) LongestAcross(List<Vector2> outline)
    {
        var (from, to) = (outline[0], outline[1]);
        for (var i = 0; i < outline.Count; i++)
        for (var j = i + 1; j < outline.Count; j++)
            if ((outline[j] - outline[i]).LengthSquared > (to - from).LengthSquared) (from, to) = (outline[i], outline[j]);
        return (from, to);
    }
}
