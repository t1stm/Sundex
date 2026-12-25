using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Import;

/// <summary>Turns OpenStreetMap's roads, tram tracks, tracks and paths into stamped splines.</summary>
internal static class RoadMaker
{
    /// <summary>What a road is built as. Ways that share one can become one spline.</summary>
    /// <param name="Rank">0 for motorways, more for lesser roads. The lower one keeps its height where two meet.</param>
    private sealed record Style(string Name, int Rank, float Width, bool OneWay, RoadProfile? Road, SidewalkTag Left = SidewalkTag.Unknown, SidewalkTag Right = SidewalkTag.Unknown);

    private static readonly string[] Ranks =
        ["motorway", "trunk", "primary", "secondary", "tertiary", "unclassified", "residential", "living_street", "service", "track", "bridleway", "path"];

    // After the streets, which carry the rails.
    private const int TramRank = 9;

    /// <param name="crossings">Where roads have crosswalks.</param>
    public static void AddTo(Level level, World world, List<MapWay> ways, List<Vector2> crossings, GroundGrid ground)
    {
        var lines = new List<(Style Style, List<Vector2> Points)>();
        var lanes = new LaneReader(ways);
        foreach (var way in ways)
        {
            // ponytail: tunnels are left out until roads can go under the ground, and only paved roads get bridges.
            if (way.Points.Count < 2 || (way["highway"] ?? way["railway"]) is not { } kind || way["area"] == "yes" || way["tunnel"] is not (null or "no" or "building_passage")) continue;
            if ((kind == "tram" ? TramStyle(way) : StyleOf(way, kind, ground.IsBuiltUp(way.Points[way.Points.Count / 2]), lanes)) is not { } style) continue;
            if (way["oneway"] == "-1") way.Points.Reverse();
            lines.Add((style, way.Points));
        }
        lines = Lines.Join(lines, (a, b) => a == b, style => !style.OneWay && style.Left == style.Right && (style.Road is null || LaneReader.IsEven(style.Road.Lanes)));
        for (var i = 0; i < lines.Count; i++) lines[i] = lines[i] with { Points = Lines.Space(lines[i].Points, 1.5f, 35f) };
        lines.RemoveAll(line => line.Points.Count < 2);
        // Tram lines go on for many kilometres, and a road is built in one go.
        lines = lines.SelectMany(line => line.Style.Road is null ? [line.Points]
            : Lines.Untangle(line.Points, line.Style.Width * 2f + 2f, line.Style.Road.HasRails ? 2000f : float.MaxValue), (line, piece) => (line.Style, piece)).ToList();
        lines.Sort((a, b) => a.Style.Rank.CompareTo(b.Style.Rank));

        var bridges = new BridgeFinder(ways);
        var runs = lines.ConvertAll(line => line.Style.Road is null ? [] : bridges.RunsOf(line.Points)).ToArray();
        var crossed = bridges.CrossingsOf(lines.ConvertAll(line => (line.Points, line.Style.Road is null ? 0f : line.Style.Width)), runs);
        var heights = Level(lines, runs, crossed, world);
        var sides = new RoadSides(ways);
        var splines = new List<(LevelSpline Spline, List<Vector2> Points, List<BridgeFinder.Run> Runs)>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var (style, points) = lines[i];
            var closed = points.Count > 3 && points[0] == points[^1];
            var spline = new LevelSpline
            {
                Name = style.Name, Width = style.Width, Closed = closed, Road = style.Road,
                Kind = style.Road is null ? SplineKind.Trail : SplineKind.Road,
                BlendWidth = style.Road is null ? 1.5f : 4f,
                Points = [.. points.Take(points.Count - (closed ? 1 : 0)).Select(at => new LevelSplinePoint(new Vector3(at.X, heights[at], at.Y)))]
            };
            splines.Add((spline, points, runs[i]));
        }
        var lined = splines.ConvertAll(s => s.Spline);
        RoadAlignment.LineUp(lined);
        RoadAlignment.AttachRamps(lined);
        for (var i = 0; i < lined.Count; i++) splines[i] = splines[i] with { Spline = lined[i] };
        var withBridges = BridgeFinder.Apply(splines);
        for (var i = 0; i < lines.Count; i++)
            if (withBridges[i].Road is not null) sides.Add(withBridges[i], lines[i].Style.Left, lines[i].Style.Right);
        var order = SplineGround.TopOrder(level.Splines) + 1;
        var (paved, next) = (sides.Finish(crossings), 0);
        foreach (var plain in withBridges)
        {
            var spline = plain.Road is not null ? paved[next++] : plain;
            level.Splines.Add(spline with { Stamp = SplineGround.OrderFor(spline, order++) });
        }
    }

    /// <summary>
    ///     How high the roads are at each of their points: as the ground, without its short bumps. Roads that share a point
    ///     share its height. Bridges go straight from one end to the other, high enough above what they cross.
    /// </summary>
    private static Dictionary<Vector2, float> Level(List<(Style Style, List<Vector2> Points)> lines, List<BridgeFinder.Run>[] runs,
        List<BridgeFinder.Crossing> crossings, World world)
    {
        var places = new Dictionary<Vector2, int>();
        var links = new List<(int A, int B, float Length, float Pull)>();
        var ground = new List<float>();
        var hold = new List<float>();
        foreach (var (style, points) in lines)
        {
            // Bumps shorter than this are gone.
            var evenOver = style.Road is { HasRails: true } ? 35f : style.Rank switch { <= 1 => 110f, <= 4 => 60f, <= 8 => 35f, _ => 12f };
            for (var i = 0; i < points.Count; i++)
            {
                if (!places.TryGetValue(points[i], out var at))
                {
                    places[points[i]] = at = places.Count;
                    ground.Add(world.HeightWithoutSplines(points[i].X, points[i].Y) + (style.Road is null ? 0f : 0.15f));
                    hold.Add(0f);
                }
                if (i == 0) continue;
                var before = places[points[i - 1]];
                var length = (points[i] - points[i - 1]).Length;
                links.Add((before, at, length, evenOver * evenOver / length));
                hold[before] += length * 0.5f;
                hold[at] += length * 0.5f;
            }
        }

        var heights = ground.ToArray();
        var floor = new float[heights.Length];
        Array.Fill(floor, float.MinValue);
        for (var line = 0; line < lines.Count; line++) LayBridges(lines[line].Points, runs[line]);
        var spans = crossings.ConvertAll(c => (A: places[lines[c.Line].Points[c.Segment]], B: places[lines[c.Line].Points[c.Segment + 1]], c.T,
            Under: c.Under is { } u ? (A: places[lines[u.Line].Points[u.Segment]], B: places[lines[u.Line].Points[u.Segment + 1]], u.T) : (A: -1, B: -1, T: 0f),
            Ground: world.HeightWithoutSplines(c.At.X, c.At.Y), c.Clearance, c.Down));
        // The links of each point, one point's after another's.
        var starts = new int[heights.Length + 1];
        foreach (var link in links) (starts[link.A + 1], starts[link.B + 1]) = (starts[link.A + 1] + 1, starts[link.B + 1] + 1);
        for (var i = 0; i < heights.Length; i++) starts[i + 1] += starts[i];
        var neighbours = new (int To, float Length, float Pull)[links.Count * 2];
        var filled = starts.AsSpan(0, heights.Length).ToArray();
        foreach (var (a, b, length, pull) in links)
        {
            neighbours[filled[a]++] = (b, length, pull);
            neighbours[filled[b]++] = (a, length, pull);
        }
        EaseRamps();
        for (var pass = 0; pass < 600; pass++)
        {
            KeepClear();
            for (var i = 0; i < heights.Length; i++)
            {
                var (sum, weight) = (ground[i] * hold[i], hold[i]);
                foreach (var (to, _, pull) in neighbours.AsSpan(starts[i]..starts[i + 1]))
                {
                    sum += heights[to] * pull;
                    weight += pull;
                }
                if (weight > 0f) heights[i] = sum / weight;
            }
        }
        KeepClear();

        var level = new Dictionary<Vector2, float>(places.Count);
        foreach (var (point, at) in places) level[point] = heights[at];
        return level;

        void LayBridges(List<Vector2> points, List<BridgeFinder.Run> own)
        {
            var next = 1;
            var along = 0f;
            foreach (var run in own)
            {
                // The last point before the bridge and the first one after it.
                for (; next < points.Count; next++)
                {
                    var length = (points[next] - points[next - 1]).Length;
                    if (along + length > run.From + 0.5f) break;
                    along += length;
                }
                if (next == points.Count) break;
                var (first, start, last, end) = (next - 1, along, next, along);
                for (; last < points.Count; last++)
                {
                    end += (points[last] - points[last - 1]).Length;
                    if (end >= run.To - 0.5f) break;
                }
                last = Math.Min(last, points.Count - 1);
                var (from, to, at) = (ground[places[points[first]]], ground[places[points[last]]], start);
                for (var i = first + 1; i < last; i++)
                {
                    at += (points[i] - points[i - 1]).Length;
                    var place = places[points[i]];
                    hold[place] = 0f;
                    heights[place] = float.Lerp(from, to, (at - start) / (end - start));
                    // Above the ground on the way, if there's room to rise.
                    floor[place] = ground[place] + MathF.Min(2.5f, MathF.Min(at - run.From, run.To - at) * 0.06f);
                }
            }
        }

        // Points closer to a crossing along the roads are held less by the ground.
        void EaseRamps()
        {
            const float ramp = 150f;
            var away = new Dictionary<int, float>();
            var next = new PriorityQueue<int, float>();
            foreach (var span in spans)
            {
                next.Enqueue(span.A, 0f);
                next.Enqueue(span.B, 0f);
            }
            while (next.TryDequeue(out var at, out var distance))
            {
                if (!away.TryAdd(at, distance)) continue;
                hold[at] *= float.Lerp(0.15f, 1f, distance / ramp);
                for (var k = starts[at]; k < starts[at + 1]; k++)
                    if (distance + neighbours[k].Length < ramp) next.Enqueue(neighbours[k].To, distance + neighbours[k].Length);
            }
        }

        void KeepClear()
        {
            for (var i = 0; i < heights.Length; i++) heights[i] = MathF.Max(heights[i], floor[i]);
            foreach (var (a, b, t, under, below, clearance, share) in spans)
            {
                var low = under.A < 0 ? below : float.Lerp(heights[under.A], heights[under.B], under.T);
                var missing = low + clearance - float.Lerp(heights[a], heights[b], t);
                if (missing <= 0f) continue;
                var down = missing * share;
                Move(a, b, t, missing - down);
                if (down > 0f) Move(under.A, under.B, under.T, -down);
            }

            void Move(int a, int b, float t, float by)
            {
                by /= (1f - t) * (1f - t) + t * t;
                heights[a] += (1f - t) * by;
                heights[b] += t * by;
            }
        }
    }

    private static Style TramStyle(MapWay way) => new("Tram track", TramRank, 2.4f, false, RoadProfile.Tram with
    {
        // Narrow is what's usual in Sofia.
        RailGauge = float.TryParse(way["gauge"]?.Split(';')[0], CultureInfo.InvariantCulture, out var gauge) && gauge is >= 600f and <= 1700f ? gauge / 1000f : 1.009f
    });

    private static Style? StyleOf(MapWay way, string highway, bool builtUp, LaneReader reader)
    {
        var isLink = highway.EndsWith("_link", StringComparison.Ordinal);
        var rank = Array.IndexOf(Ranks, isLink ? highway[..^5] : highway);
        if (rank < 0) return null;
        var name = way["name"] ?? highway switch { "track" => "Track", "path" or "bridleway" => "Path", _ => "Road" };
        var width = float.TryParse(way["width"], CultureInfo.InvariantCulture, out var metres) && metres is > 0.5f and < 40f ? metres : (float?)null;
        if (rank >= 9 && !(highway == "track" && way["tracktype"] == "grade1"))
            return new Style(name, rank, width ?? (highway == "track" ? 2.6f : 1.2f), false, null);

        var oneWay = way["oneway"] is "yes" or "-1" || highway == "motorway" || way["oneway"] is null && way["junction"] is "roundabout" or "circular";
        var laneWidth = rank switch { 0 => 3.75f, 1 or 2 => 3.5f, <= 4 => 3.25f, <= 7 => 2.75f, _ => 3.2f };
        var lanes = reader.Read(way, oneWay, rank >= 8 || isLink || oneWay && rank > 1 ? 1 : 2, laneWidth);
        var laneTotal = RoadLanes.WidthOf(lanes);
        var main = rank <= 4;
        var surface = way["surface"] switch
        {
            "concrete" or "concrete:plates" or "concrete:lanes" => RoadTexture.Concrete,
            "sett" or "cobblestone" or "unhewn_cobblestone" => RoadTexture.Cobblestone,
            "paving_stones" or "grass_paver" => RoadTexture.Slabs,
            "bricks" => RoadTexture.Bricks,
            "gravel" or "fine_gravel" or "compacted" or "unpaved" or "dirt" or "ground" or "earth" or "grass" => RoadTexture.Gravel,
            _ => highway == "track" ? RoadTexture.Gravel : RoadTexture.Asphalt
        };
        var painted = surface is RoadTexture.Asphalt or RoadTexture.Concrete && way["lane_markings"] != "no" && (rank <= 5 || way["lane_markings"] == "yes" || way["turn:lanes"] is not null);
        var usual = builtUp && rank is >= 2 and <= 7 && !isLink && surface != RoadTexture.Gravel ? rank <= 4 ? 2.5f : 1.5f : 0f;
        var (leftTag, rightTag) = RoadSides.TagsOf(way);
        var (left, right) = (WidthOf(leftTag), WidthOf(rightTag));
        return new Style(name, rank, width ?? MathF.Max(laneTotal, lanes.Length == 1 ? 3.2f : 4.5f), oneWay, new RoadProfile
        {
            Surface = new RoadSurface(surface),
            Lanes = lanes,
            LaneLines = painted,
            EdgeLines = painted && main && left == 0f && right == 0f,
            LeftSidewalk = left,
            RightSidewalk = right,
            Shoulder = rank <= 1 ? 1.5f : rank <= 5 ? 0.6f : 0.3f,
            Wear = rank switch { 0 => 0.15f, <= 2 => 0.25f, <= 4 => 0.35f, _ => 0.5f }
        }, leftTag, rightTag);

        float WidthOf(SidewalkTag tag) => tag switch
        {
            SidewalkTag.Beside => MathF.Max(usual, 1.5f),
            SidewalkTag.Unknown => usual,
            _ => 0f
        };
    }
}
