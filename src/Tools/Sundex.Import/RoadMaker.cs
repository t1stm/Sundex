using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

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
        foreach (var way in ways)
        {
            // ponytail: bridges follow the ground, and tunnels are left out, until roads can leave the ground.
            if (way.Points.Count < 2 || (way["highway"] ?? way["railway"]) is not { } kind || way["area"] == "yes" || way["tunnel"] is not (null or "no" or "building_passage")) continue;
            if ((kind == "tram" ? TramStyle(way) : StyleOf(way, kind, ground.IsBuiltUp(way.Points[way.Points.Count / 2]))) is not { } style) continue;
            if (way["oneway"] == "-1") way.Points.Reverse();
            lines.Add((style, way.Points));
        }
        lines = Lines.Join(lines, (a, b) => a == b, style => !style.OneWay && style.Left == style.Right);
        for (var i = 0; i < lines.Count; i++) lines[i] = lines[i] with { Points = Lines.Space(lines[i].Points, 1.5f, 35f) };
        lines.RemoveAll(line => line.Points.Count < 2);
        // Tram lines go on for many kilometres, and a road is built in one go.
        lines = lines.SelectMany(line => line.Style.Road is null ? [line.Points]
            : Lines.Untangle(line.Points, line.Style.Width * 2f + 2f, line.Style.Road.HasRails ? 2000f : float.MaxValue), (line, piece) => (line.Style, piece)).ToList();
        lines.Sort((a, b) => a.Style.Rank.CompareTo(b.Style.Rank));

        var heights = Level(lines, world);
        var sides = new RoadSides(ways);
        var splines = new List<(LevelSpline Spline, bool IsPaved)>(lines.Count);
        foreach (var (style, points) in lines)
        {
            var closed = points.Count > 3 && points[0] == points[^1];
            var spline = new LevelSpline
            {
                Name = style.Name, Width = style.Width, Closed = closed, Road = style.Road,
                Kind = style.Road is null ? SplineKind.Trail : SplineKind.Road,
                BlendWidth = style.Road is null ? 1.5f : 4f,
                Points = [.. points.Take(points.Count - (closed ? 1 : 0)).Select(at => new LevelSplinePoint(new Vector3(at.X, heights[at], at.Y)))]
            };
            splines.Add((spline, spline.Road is not null));
            if (spline.Road is not null) sides.Add(spline, style.Left, style.Right);
        }
        var order = SplineGround.TopOrder(level.Splines) + 1;
        var (paved, next) = (sides.Finish(crossings), 0);
        foreach (var (plain, isPaved) in splines)
        {
            var spline = isPaved ? paved[next++] : plain;
            level.Splines.Add(spline with { Stamp = SplineGround.OrderFor(spline, order++) });
        }
    }

    /// <summary>
    ///     How high the roads are at each of their points: as the ground, without its short bumps. Roads that share a point
    ///     share its height.
    /// </summary>
    private static Dictionary<Vector2, float> Level(List<(Style Style, List<Vector2> Points)> lines, World world)
    {
        var places = new Dictionary<Vector2, int>();
        var links = new List<(int A, int B, float Pull)>();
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
                links.Add((before, at, evenOver * evenOver / length));
                hold[before] += length * 0.5f;
                hold[at] += length * 0.5f;
            }
        }

        var heights = ground.ToArray();
        var (sum, weight) = (new float[heights.Length], new float[heights.Length]);
        for (var pass = 0; pass < 150; pass++)
        {
            for (var i = 0; i < heights.Length; i++) (sum[i], weight[i]) = (ground[i] * hold[i], hold[i]);
            foreach (var (a, b, pull) in links)
            {
                sum[a] += heights[b] * pull;
                sum[b] += heights[a] * pull;
                weight[a] += pull;
                weight[b] += pull;
            }
            // Part of the way each time, since points that only swap heights would never settle.
            for (var i = 0; i < heights.Length; i++) heights[i] = float.Lerp(heights[i], sum[i] / weight[i], 0.8f);
        }

        var level = new Dictionary<Vector2, float>(places.Count);
        foreach (var (point, at) in places) level[point] = heights[at];
        return level;
    }

    private static Style TramStyle(MapWay way) => new("Tram track", TramRank, 2.4f, false, RoadProfile.Tram with
    {
        // Narrow is what's usual in Sofia.
        RailGauge = float.TryParse(way["gauge"]?.Split(';')[0], CultureInfo.InvariantCulture, out var gauge) && gauge is >= 600f and <= 1700f ? gauge / 1000f : 1.009f
    });

    private static Style? StyleOf(MapWay way, string highway, bool builtUp)
    {
        var isLink = highway.EndsWith("_link", StringComparison.Ordinal);
        var rank = Array.IndexOf(Ranks, isLink ? highway[..^5] : highway);
        if (rank < 0) return null;
        var name = way["name"] ?? highway switch { "track" => "Track", "path" or "bridleway" => "Path", _ => "Road" };
        var width = float.TryParse(way["width"], CultureInfo.InvariantCulture, out var metres) && metres is > 0.5f and < 40f ? metres : (float?)null;
        if (rank >= 9 && !(highway == "track" && way["tracktype"] == "grade1"))
            return new Style(name, rank, width ?? (highway == "track" ? 2.6f : 1.2f), false, null);

        var oneWay = way["oneway"] is "yes" or "-1" || highway == "motorway";
        var lanes = int.TryParse(way["lanes"], CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 10
            ? count
            : rank >= 8 || isLink || oneWay && rank > 1 ? 1 : 2;
        var laneWidth = rank switch { 0 => 3.75f, 1 or 2 => 3.5f, <= 4 => 3.25f, <= 7 => 2.75f, _ => 3.2f };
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
        var painted = surface is RoadTexture.Asphalt or RoadTexture.Concrete && rank <= 5;
        var usual = builtUp && rank is >= 2 and <= 7 && !isLink && surface != RoadTexture.Gravel ? rank <= 4 ? 2.5f : 1.5f : 0f;
        var (leftTag, rightTag) = RoadSides.TagsOf(way);
        var (left, right) = (WidthOf(leftTag), WidthOf(rightTag));
        return new Style(name, rank, width ?? MathF.Max(lanes * laneWidth, lanes == 1 ? 3.2f : 4.5f), oneWay, new RoadProfile
        {
            Surface = new RoadSurface(surface),
            Lanes = lanes,
            CentreLine = !painted || lanes < 2 ? RoadCentreLine.None : oneWay ? RoadCentreLine.Dashed : lanes >= 4 ? RoadCentreLine.Double : RoadCentreLine.Dashed,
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
