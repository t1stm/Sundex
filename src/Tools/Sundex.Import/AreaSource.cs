using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>A road, track or watercourse as OpenStreetMap has it, in world XZ.</summary>
internal sealed record MapWay(IReadOnlyDictionary<string, string> Tags, List<Vector2> Points)
{
    public string? this[string tag] => Tags.GetValueOrDefault(tag);
}

/// <summary>The outline of a water area without its repeated last point, and the islands in it, in world XZ.</summary>
internal sealed record MapOutline(IReadOnlyDictionary<string, string> Tags, List<Vector2> Points, List<List<Vector2>> Islands)
{
    public string? this[string tag] => Tags.GetValueOrDefault(tag);
}

/// <summary>Signals or a sign at a junction or before it.</summary>
internal readonly record struct MapSign(JunctionControl Control, Vector2 At);

/// <summary>One may not go from one way to another at a place where both have an end, or may only do that.</summary>
internal sealed record MapBan(List<Vector2> From, Vector2 Via, List<Vector2> To, bool IsOnly);

/// <summary>What an area has on the map.</summary>
/// <param name="Crossings">Where crosswalks are painted.</param>
/// <param name="Places">The middles of towns and the like.</param>
internal sealed record MapData(List<MapWay> Ways, List<MapOutline> Water, List<MapOutline> Houses, List<Vector2> Crossings, List<MapSign> Signs, List<MapBan> Bans,
    List<(IReadOnlyDictionary<string, string> Tags, Vector2 At)> Places);

/// <summary>Reads an area out of Copernicus, WorldCover and OpenStreetMap data with GDAL's command line tools.</summary>
internal sealed class AreaSource : IDisposable
{
    private const string UserAgent = "Sundex-Development/0.1 (terrain import tool)";

    // ponytail: only knows the extract of Bulgaria. Geofabrik's index-v1.json has the outline of every extract to pick from
    // once areas elsewhere are wanted without --osm.
    private const string DefaultExtract = "https://download.geofabrik.de/europe/bulgaria-latest.osm.pbf";

    // Buildings of the EU with their heights, a file for each region, and the outlines of the regions.
    private const string Eubucco = "https://s3.eubucco.com/eubucco/v0.2/";

    private const string OsmFields = """
                                     closed_ways_are_polygons=building,landuse,natural,water,place
                                     attribute_name_laundering=no
                                     [points]
                                     osm_id=no
                                     attributes=highway,crossing,crossing:markings,traffic_signals,place,name,name:en
                                     [lines]
                                     osm_id=no
                                     attributes=name,highway,waterway,lanes,lanes:forward,lanes:backward,lanes:both_ways,lanes:psv,lanes:psv:forward,lanes:psv:backward,lanes:bus,lanes:bus:forward,lanes:bus:backward,turn:lanes,turn:lanes:forward,turn:lanes:backward,bus:lanes,bus:lanes:forward,bus:lanes:backward,psv:lanes,psv:lanes:forward,psv:lanes:backward,lane_markings,cycleway,cycleway:both,cycleway:left,cycleway:right,parking:both,parking:left,parking:right,oneway,junction,surface,sidewalk,sidewalk:both,sidewalk:left,sidewalk:right,width,tunnel,bridge,layer,tracktype,area,footway,railway,gauge
                                     [multipolygons]
                                     osm_id=no
                                     attributes=name,name:en,natural,water,landuse,waterway,building,building:levels,height,layer,location,place
                                     [other_relations]
                                     osm_id=no
                                     attributes=type,restriction
                                     """;

    private readonly ImportArea _area;
    private readonly string _osmFile;
    private readonly Action<string> _log;
    private readonly string _folder;
    private readonly string _projection;
    private readonly double _west, _east, _south, _north;

    public AreaSource(ImportArea area, string? osmFile, Action<string> log)
    {
        _area = area;
        _log = log;
        _projection = Invariant($"+proj=tmerc +lat_0={area.Latitude} +lon_0={area.Longitude} +k=1 +datum=WGS84 +units=m");
        // A little more than the area, which is not quite square in degrees.
        var reach = area.Size * 0.5 * 1.02 + 500.0;
        _south = area.Latitude - reach / 110_500.0;
        _north = area.Latitude + reach / 110_500.0;
        var degree = 111_320.0 * Math.Cos(Math.Max(Math.Abs(_south), Math.Abs(_north)) * Math.PI / 180.0);
        _west = area.Longitude - reach / degree;
        _east = area.Longitude + reach / degree;
        if (osmFile is not null && !File.Exists(osmFile)) throw new ImportException($"There is no {osmFile}.");
        _osmFile = osmFile ?? Download(DefaultExtract);
        // Not with the system's temporary files, which can be in memory: GDAL keeps gigabytes there for a large extract.
        _folder = Path.Combine(Cache, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        // What imports that were stopped left behind.
        foreach (var left in Directory.GetDirectories(Cache, "work-*"))
            if (Directory.GetLastWriteTimeUtc(left) < DateTime.UtcNow.AddDays(-1)) Directory.Delete(left, recursive: true);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    public GroundGrid ReadGround()
    {
        const int spacing = GroundGrid.Spacing;
        var side = (int)Math.Ceiling(_area.Size / spacing) + 1;
        var origin = -(side - 1) * spacing * 0.5;
        const double cell = (double)spacing / GroundGrid.CoverCells;

        var heights = new List<string>();
        for (var lat = (int)Math.Floor(_south); lat <= Math.Floor(_north); lat++)
        for (var lon = (int)Math.Floor(_west); lon <= Math.Floor(_east); lon++)
        {
            var tile = $"Copernicus_DSM_COG_10_{Degrees(lat, 2, 'N', 'S')}_00_{Degrees(lon, 3, 'E', 'W')}_00_DEM";
            heights.Add($"/vsicurl/https://copernicus-dem-30m.s3.amazonaws.com/{tile}/{tile}.tif");
        }
        var covers = new List<string>();
        for (var lat = (int)Math.Floor(_south / 3.0) * 3; lat <= _north; lat += 3)
        for (var lon = (int)Math.Floor(_west / 3.0) * 3; lon <= _east; lon += 3)
            covers.Add("/vsicurl/https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/" +
                       $"ESA_WorldCover_10m_2021_v200_{Degrees(lat, 2, 'N', 'S')}{Degrees(lon, 3, 'E', 'W')}_Map.tif");

        // Heights are at the middle of a pixel, cover fills the cells after each height. Rows run from north to south.
        var end = origin + (side - 1) * spacing;
        var height = Warp("height", heights, spacing, "cubic", "Float32",
            origin - spacing * 0.5, -end - spacing * 0.5, end + spacing * 0.5, -origin + spacing * 0.5);
        var cover = Warp("cover", covers, cell, "near", "Byte", origin, -end - spacing, end + spacing, -origin);
        var samples = MemoryMarshal.Cast<byte, float>(height).ToArray();
        if (samples.Length != side * side || cover.Length != samples.Length * GroundGrid.CoverCells * GroundGrid.CoverCells)
            throw new ImportException("GDAL gave the heights or the land cover in another size than asked for.");
        return new GroundGrid(samples, cover, side, new Vector2((float)origin));
    }

    private byte[] Warp(string name, List<string> tiles, double pixel, string filter, string type, double west, double south, double east, double north)
    {
        var mosaic = Path.Combine(_folder, name + ".vrt");
        var output = Path.Combine(_folder, name + ".bin");
        // Tiles that are all sea don't exist, which GDAL warns about and leaves at 0.
        Run("gdalbuildvrt", ["-q", mosaic, .. tiles]);
        if (!File.Exists(mosaic)) throw new ImportException($"None of the {name} tiles could be read. Is there a network connection?");
        Run("gdalwarp", ["-q", "-t_srs", _projection, "-te", Text(west), Text(south), Text(east), Text(north), "-tr", Text(pixel), Text(pixel),
            "-r", filter, "-ot", type, "-of", "ENVI", mosaic, output]);
        return File.ReadAllBytes(output);
    }

    public MapData ReadMap()
    {
        var fields = Path.Combine(_folder, "osmconf.ini");
        File.WriteAllText(fields, OsmFields);
        var ways = new List<MapWay>();
        var water = new List<MapOutline>();
        var houses = new List<MapOutline>();
        var crossings = new List<Vector2>();
        var signs = new List<MapSign>();
        var bans = new List<MapBan>();
        var places = new List<(IReadOnlyDictionary<string, string> Tags, Vector2 At)>();
        var placeOutlines = new List<(IReadOnlyDictionary<string, string> Tags, Vector2 At)>();
        try
        {
            Parallel.Invoke(ReadWays, ReadOutlines, ReadPoints, ReadBans);
        }
        catch (AggregateException e)
        {
            throw e.InnerExceptions[0] as ImportException ?? new ImportException($"Couldn't read the map: {e.InnerExceptions[0].Message}");
        }
        return new MapData(ways, water, houses, crossings, signs, bans, [.. places, .. placeOutlines]);

        void ReadWays() =>
            ReadLayer("lines", "highway IS NOT NULL OR waterway IS NOT NULL OR railway IN ('tram', 'rail', 'light_rail', 'subway')", (type, shape, tags) =>
            {
                if (type == "LineString") ways.Add(new MapWay(tags, Points(shape)));
                else if (type == "MultiLineString")
                    foreach (var line in shape.EnumerateArray()) ways.Add(new MapWay(tags, Points(line)));
            });

        void ReadPoints() =>
            ReadLayer("points", "highway IN ('crossing', 'traffic_signals', 'stop', 'give_way') OR place IS NOT NULL", (type, shape, tags) =>
            {
                if (type != "Point") return;
                if (PlaceMaker.IsPlace(tags)) places.Add((tags, new Vector2(shape[0].GetSingle(), -shape[1].GetSingle())));
                JunctionControl? control = tags.GetValueOrDefault("highway") switch
                {
                    "traffic_signals" when tags.GetValueOrDefault("traffic_signals") is not ("pedestrian_crossing" or "crossing") => JunctionControl.Signals,
                    "stop" => JunctionControl.Stop,
                    "give_way" => JunctionControl.Yield,
                    _ => null
                };
                if (control is { } sign) signs.Add(new MapSign(sign, new Vector2(shape[0].GetSingle(), -shape[1].GetSingle())));
                if (tags.GetValueOrDefault("highway") != "crossing" || tags.GetValueOrDefault("crossing") is "unmarked" or "informal" or "no" || tags.GetValueOrDefault("crossing:markings") == "no") return;
                crossings.Add(new Vector2(shape[0].GetSingle(), -shape[1].GetSingle()));
            });

        // The ways and the point of a restriction have no roles here, but they come in the order from, via, to.
        // ponytail: those over a way instead of a point are left out, which are mostly U-turns.
        void ReadBans() =>
            ReadLayer("other_relations", "type = 'restriction'", (type, shape, tags) =>
            {
                if (type != "GeometryCollection" || tags.GetValueOrDefault("restriction") is not { } kind || kind.EndsWith("u_turn", StringComparison.Ordinal)) return;
                var lines = new List<List<Vector2>>();
                Vector2? via = null;
                foreach (var part in shape.EnumerateArray())
                {
                    var at = part.GetProperty("coordinates");
                    if (part.GetProperty("type").GetString() == "LineString") lines.Add(Points(at));
                    else if (part.GetProperty("type").GetString() == "Point" && via is null) via = new Vector2(at[0].GetSingle(), -at[1].GetSingle());
                    else return;
                }
                if (via is not { } point || lines.Count != 2 || !lines.TrueForAll(l => l.Count > 1 && (l[0] == point || l[^1] == point))) return;
                var (from, to) = (lines[0], lines[1]);
                // A left turn one way is a right turn the other way, which shows when they came in another order.
                var turn = Vector2.PerpDot(point - Next(from), Next(to) - point);
                if (kind.EndsWith("left_turn", StringComparison.Ordinal) && turn > 0f || kind.EndsWith("right_turn", StringComparison.Ordinal) && turn < 0f) (from, to) = (to, from);
                bans.Add(new MapBan(from, point, to, kind.StartsWith("only_", StringComparison.Ordinal)));

                Vector2 Next(List<Vector2> line) => line[0] == point ? line[1] : line[^2];
            });

        void ReadOutlines() =>
            ReadLayer("multipolygons", "natural = 'water' OR landuse IN ('reservoir', 'basin') OR waterway = 'riverbank' OR building IS NOT NULL OR place IS NOT NULL", (type, shape, tags) =>
            {
                if (tags.ContainsKey("place"))
                {
                    if (PlaceMaker.IsPlace(tags) && type is "Polygon" or "MultiPolygon") placeOutlines.Add((tags, MiddleOf(type == "Polygon" ? shape : shape[0])));
                    // Others are here for the place alone.
                    if (!tags.ContainsKey("building") && tags.GetValueOrDefault("natural") != "water" && tags.GetValueOrDefault("waterway") != "riverbank" &&
                        tags.GetValueOrDefault("landuse") is not ("reservoir" or "basin")) return;
                }
                if (type == "Polygon") AddOutline(shape, tags);
                else if (type == "MultiPolygon")
                    foreach (var polygon in shape.EnumerateArray()) AddOutline(polygon, tags);
            });

        void AddOutline(JsonElement polygon, IReadOnlyDictionary<string, string> tags)
        {
            var rings = new List<List<Vector2>>();
            foreach (var ring in polygon.EnumerateArray())
            {
                var points = Points(ring);
                if (points.Count > 1 && points[0] == points[^1]) points.RemoveAt(points.Count - 1);
                rings.Add(points);
            }
            if (rings.Count > 0 && rings[0].Count >= 3) (tags.ContainsKey("building") ? houses : water).Add(new MapOutline(tags, rings[0], rings[1..]));
        }

        void ReadLayer(string layer, string where, Action<string, JsonElement, IReadOnlyDictionary<string, string>> add) =>
            ReadFeatures(layer, _osmFile, [layer, "-where", where], add, ("OSM_CONFIG_FILE", fields), ("CPL_TMPDIR", _folder));
    }

    /// <summary>The buildings of EUBUCCO in the area, or none when they can't be read.</summary>
    public List<KnownBuilding> ReadKnownBuildings()
    {
        var known = new List<KnownBuilding>();
        try
        {
            foreach (var region in RegionsHere())
                ReadFeatures(region, Download($"{Eubucco}buildings/parquet/nuts_id={region}/{region}.parquet"), ["-select", "height,geometry_source_id"], (type, shape, tags) =>
                {
                    if (!tags.TryGetValue("height", out var height)) return;
                    // Those of OpenStreetMap are numbered within an extract of it.
                    var isFromOsm = tags.GetValueOrDefault("geometry_source_id")?.Contains("-latest_", StringComparison.Ordinal) == true;
                    if (type == "Polygon") Add(shape);
                    else if (type == "MultiPolygon")
                        foreach (var polygon in shape.EnumerateArray()) Add(polygon);

                    void Add(JsonElement polygon)
                    {
                        var points = Points(polygon[0]);
                        if (points.Count > 1 && points[0] == points[^1]) points.RemoveAt(points.Count - 1);
                        if (points.Count >= 3) known.Add(new KnownBuilding(points, BuildingMaker.Number(height), isFromOsm));
                    }
                });
        }
        catch (ImportException e)
        {
            _log($"{e.Message}\nGoing on without EUBUCCO, so buildings are only those of OpenStreetMap, and more of their heights are guesses. GDAL needs its Parquet driver for it.");
            known.Clear();
        }
        return known;
    }

    // The regions of the EU that the area is in, as files are named after them.
    private List<string> RegionsHere()
    {
        var output = Path.Combine(_folder, "regions.csv");
        Run("ogr2ogr", ["-q", "-f", "CSV", "-select", "nuts_level,region_id", "-spat", Text(_west), Text(_south), Text(_east), Text(_north),
            "-spat_srs", "EPSG:4326", output, Download($"{Eubucco}additional/NUTS-regions-2016.parquet")]);
        var regions = new List<string>();
        foreach (var line in File.ReadLines(output))
            if (line.StartsWith("2,", StringComparison.Ordinal) && line[2..].Trim('"') is { Length: > 0 } region && region.All(char.IsAsciiLetterOrDigit)) regions.Add(region);
        return regions;
    }

    // Goes through the shapes of a file that are in the area, cut off at its edge.
    private void ReadFeatures(string name, string file, IEnumerable<string> what, Action<string, JsonElement, IReadOnlyDictionary<string, string>> add,
        params ReadOnlySpan<(string Name, string Value)> environment)
    {
        var output = Path.Combine(_folder, name + ".json");
        var half = _area.Size * 0.5;
        Run("ogr2ogr", ["-q", "-f", "GeoJSON", "-lco", "RFC7946=NO", "-lco", "COORDINATE_PRECISION=2", "-t_srs", _projection,
            "-spat", Text(_west), Text(_south), Text(_east), Text(_north), "-spat_srs", "EPSG:4326",
            "-clipdst", Text(-half), Text(-half), Text(half), Text(half), output, file, .. what], environment);
        // It writes a feature to a line, so the file needn't be in memory at once.
        foreach (var line in File.ReadLines(output))
        {
            if (!line.StartsWith("{\"type\":\"Feature\",", StringComparison.Ordinal) && !line.StartsWith("{ \"type\": \"Feature\",", StringComparison.Ordinal)) continue;
            using var feature = JsonDocument.Parse(line.AsMemory().TrimEnd(','));
            if (feature.RootElement.GetProperty("geometry") is not { ValueKind: JsonValueKind.Object } geometry) continue;
            var tags = new Dictionary<string, string>();
            foreach (var tag in feature.RootElement.GetProperty("properties").EnumerateObject())
                if (tag.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number && tag.Name != "other_tags") tags[tag.Name] = tag.Value.ToString();
            if (geometry.TryGetProperty("coordinates", out var shape) || geometry.TryGetProperty("geometries", out shape)) add(geometry.GetProperty("type").GetString()!, shape, tags);
        }
    }

    private static Vector2 MiddleOf(JsonElement polygon)
    {
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var point in Points(polygon[0])) (min, max) = (Vector2.ComponentMin(min, point), Vector2.ComponentMax(max, point));
        return (min + max) * 0.5f;
    }

    // North is -Z.
    private static List<Vector2> Points(JsonElement line)
    {
        var points = new List<Vector2>(line.GetArrayLength());
        foreach (var point in line.EnumerateArray())
        {
            var at = new Vector2(point[0].GetSingle(), -point[1].GetSingle());
            if (points.Count == 0 || points[^1] != at) points.Add(at);
        }
        return points;
    }

    private static string Cache => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sundex", "Import");

    private string Download(string url)
    {
        var file = Path.Combine(Cache, Path.GetFileName(url));
        if (File.Exists(file))
        {
            _log($"Using {file} from {File.GetLastWriteTime(file):yyyy-MM-dd}. Delete it to get a newer one.");
            return file;
        }
        _log($"Downloading {url} to {file}...");
        Directory.CreateDirectory(Cache);
        var partial = file + ".part";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            using var response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            using (var output = File.Create(partial)) response.Content.CopyToAsync(output).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            File.Delete(partial);
            throw new ImportException($"Couldn't download {url}: {e.Message}");
        }
        File.Move(partial, file, overwrite: true);
        return file;
    }

    private void Run(string program, IEnumerable<string> arguments, params ReadOnlySpan<(string Name, string Value)> environment)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardError = true, RedirectStandardOutput = true };
        start.Environment["GDAL_HTTP_USERAGENT"] = UserAgent;
        start.Environment["GDAL_HTTP_MAX_RETRY"] = "3";
        start.Environment["CPL_VSIL_CURL_ALLOWED_EXTENSIONS"] = ".tif";
        foreach (var (name, value) in environment) start.Environment[name] = value;
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Win32Exception)
        {
            throw new ImportException($"Couldn't start {program}. Install GDAL and make sure its commands are on the PATH.");
        }
        using (process)
        {
            _ = process.StandardOutput.ReadToEndAsync();
            // The first lines say what's wrong. A list of every format it knows can follow.
            var messages = string.Join('\n', process.StandardError.ReadToEnd().Trim().Split('\n').Take(4));
            process.WaitForExit();
            if (process.ExitCode != 0) throw new ImportException($"{program} failed: {messages}");
            if (messages.Length > 0) _log($"{program}: {messages}");
        }
    }

    private static string Degrees(int value, int digits, char positive, char negative) =>
        (value < 0 ? negative : positive) + Math.Abs(value).ToString("D" + digits, CultureInfo.InvariantCulture);

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);
}
