using System.Globalization;
using Sundex.Import;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var values = new List<string>();
string? name = null, osm = null;
var onlyOsmBuildings = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--name" or "--osm" && i + 1 < args.Length)
    {
        if (args[i] == "--name") name = args[++i];
        else osm = args[++i];
    }
    else if (args[i] == "--only-osm-buildings") onlyOsmBuildings = true;
    else values.Add(args[i]);
}
if (values.Count != 4
    || !double.TryParse(values[0], CultureInfo.InvariantCulture, out var latitude) || latitude is not (> -80 and < 80)
    || !double.TryParse(values[1], CultureInfo.InvariantCulture, out var longitude) || longitude is not (>= -180 and <= 180)
    || !double.TryParse(values[2], CultureInfo.InvariantCulture, out var kilometres) || kilometres is not (>= 1 and <= 200))
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  sundex-import <latitude> <longitude> <kilometres across, 1 to 200> <new level folder> [--name <name>] [--osm <extract.osm.pbf>] [--only-osm-buildings]");
    return 1;
}

try
{
    var folder = Path.GetFullPath(values[3]);
    AreaImporter.Import(new ImportArea(latitude, longitude, kilometres * 1000.0), folder, name ?? Path.GetFileName(folder), osm, onlyOsmBuildings, Console.WriteLine);
    return 0;
}
catch (Exception e) when (e is ImportException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
