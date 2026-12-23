using System.Globalization;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>A building as EUBUCCO has it, with its height in metres, in world XZ. Some come from OpenStreetMap.</summary>
internal sealed record KnownBuilding(List<Vector2> Points, float Height, bool IsFromOsm);

/// <summary>Makes a block on a cleared plot for each building, as high as the map says or as others suggest.</summary>
internal static class BuildingMaker
{
    private const float Floor = 3f;

    // Nothing to put a block in place of.
    private static readonly HashSet<string> Open = ["roof", "no", "construction", "proposed", "ruins", "demolished", "collapsed", "tent", "bridge"];

    private static readonly HashSet<string> Small =
        ["garage", "garages", "shed", "hut", "kiosk", "carport", "greenhouse", "toilets", "service", "transformer_tower", "guardhouse", "cabin"];

    /// <summary>A building's outline, the area within its outer walls, and its height, or 0 when that isn't known.</summary>
    private struct Building
    {
        public List<Vector2> Outline;
        public Vector2 Middle;
        public float Area;
        public float Height;
        public string? Kind;
        public bool IsTold;
        public bool IsOpen;
    }

    /// <summary>Takes the forest off the buildings and gives them a floor of bare soil.</summary>
    /// <param name="houses">The buildings of OpenStreetMap.</param>
    /// <param name="known">Those of EUBUCCO, which give heights and what OpenStreetMap lacks.</param>
    /// <param name="ways">Buildings that OpenStreetMap lacks aren't put on these.</param>
    public static LevelPlots Make(List<MapOutline> houses, List<KnownBuilding> known, List<MapWay> ways, GroundGrid ground)
    {
        var buildings = new List<Building>(houses.Count + known.Count);
        foreach (var house in houses)
        {
            var kind = house["building"];
            var isOpen = kind is not null && Open.Contains(kind) || house["location"] == "underground" || Number(house["layer"]) < 0f;
            var told = Number(house["height"]) is > 0f and <= LevelPlots.MaxHeight and var height ? height
                : Number(house["building:levels"]) is > 0f and < 100f and var floors ? floors * Floor + 1f : 0f;
            buildings.Add(new Building
            {
                Outline = Lines.CutOut(house.Points, house.Islands), Middle = MiddleOf(house.Points), Area = MathF.Abs(Lines.Area(house.Points)),
                Height = told, Kind = kind, IsTold = told > 0f && !isOpen, IsOpen = isOpen
            });
        }

        var estimates = new Grid<int>(16f);
        for (var i = 0; i < known.Count; i++) estimates.Add(MiddleOf(known[i].Points), i);
        var osm = buildings.Count;
        var missing = MissingFrom(houses, known, ways);
        foreach (var building in missing)
            buildings.Add(new Building { Outline = building.Points, Middle = MiddleOf(building.Points), Area = MathF.Abs(Lines.Area(building.Points)) });

        var all = CollectionsMarshal.AsSpan(buildings).ToArray();
        var toldNear = new Grid<int>(200f);
        for (var i = 0; i < osm; i++)
            if (all[i].IsTold) toldNear.Add(all[i].Middle, i);
        Parallel.For(0, all.Length, i =>
        {
            ref var building = ref all[i];
            if (building.IsOpen || building.IsTold) return;
            building.Height = building.Kind is { } kind && Small.Contains(kind) ? Floor
                : LikeNeighbours(all, toldNear, building) is > 0f and var like ? like
                : Estimate(known, estimates, building) is > 0f and var estimate ? estimate
                : Usual(building);
        });

        var plots = new List<LevelPlots.Plot>(all.Length);
        foreach (ref readonly var building in all.AsSpan())
        {
            var outline = Lines.Simplify(building.Outline, 0.3f);
            for (var tolerance = 1f; outline.Count > LevelPlots.MaxPoints; tolerance *= 2f) outline = Lines.Simplify(building.Outline, tolerance);
            if (MathF.Abs(Lines.Area(outline)) < 8f) continue;
            ground.ClearForest(outline, LevelPlots.Yard);
            plots.Add(new LevelPlots.Plot(outline.ToArray(), SurfaceMaterialTable.BuiltInDirt,
                building.IsOpen ? 0f : Math.Clamp(building.Height, 2f, LevelPlots.MaxHeight)));
        }
        return LevelPlots.Create(plots);
    }

    // What's usual among the buildings of about the same size nearby whose height is on the map. They're a better guide than the
    // estimates, which are too low for blocks of flats.
    private static float LikeNeighbours(Building[] all, Grid<int> told, in Building building)
    {
        const int most = 5, least = 3;
        const float reach = 600f;
        Span<(float Distance, float Height)> nearest = stackalloc (float, float)[most];
        var count = 0;
        foreach (var here in told.Near(building.Middle, reach))
        foreach (var i in here)
        {
            ref readonly var other = ref all[i];
            var distance = (other.Middle - building.Middle).LengthSquared;
            if (distance > reach * reach || other.Area > building.Area * 1.65f || building.Area > other.Area * 1.65f) continue;
            var at = count < most ? count++ : distance < nearest[most - 1].Distance ? most - 1 : -1;
            if (at < 0) continue;
            for (; at > 0 && nearest[at - 1].Distance > distance; at--) nearest[at] = nearest[at - 1];
            nearest[at] = (distance, other.Height);
        }
        if (count < least) return 0f;
        nearest[..count].Sort((a, b) => a.Height.CompareTo(b.Height));
        return (nearest[(count - 1) / 2].Height + nearest[count / 2].Height) * 0.5f;
    }

    private static float Estimate(List<KnownBuilding> known, Grid<int> estimates, in Building building)
    {
        var (best, nearest) = (0f, 4f);
        foreach (var here in estimates.Near(building.Middle, nearest))
        foreach (var i in here)
        {
            var distance = (MiddleOf(known[i].Points) - building.Middle).Length;
            var area = MathF.Abs(Lines.Area(known[i].Points));
            if (distance < nearest && MathF.Abs(area - building.Area) < 0.3f * building.Area) (best, nearest) = (known[i].Height, distance);
        }
        return best;
    }

    private static float Usual(in Building building) => building.Kind switch
    {
        "apartments" or "dormitory" => 16f,
        "office" or "hospital" or "hotel" or "university" => 13f,
        "church" or "cathedral" or "industrial" or "warehouse" or "school" => 10f,
        _ => building.Area < 30f ? Floor : 7f
    };

    // The buildings that overlap none of the map's, and that no way goes through.
    private static List<KnownBuilding> MissingFrom(List<MapOutline> houses, List<KnownBuilding> known, List<MapWay> ways)
    {
        const float cell = 32f;
        var taken = new Grid<int>(cell);
        for (var i = 0; i < houses.Count; i++)
        {
            var (min, max) = Lines.Bounds(houses[i].Points);
            taken.Add(min, max, i);
        }
        var passed = new Grid<Vector2>(cell);
        foreach (var way in ways)
        {
            if ((way["highway"] ?? way["railway"]) is null || way["tunnel"] is not (null or "no")) continue;
            foreach (var point in Lines.Space(way.Points, 0.5f, 3f)) passed.Add(point, point);
        }

        var missing = new bool[known.Count];
        Parallel.For(0, known.Count, i =>
        {
            if (known[i].IsFromOsm) return;
            var outline = known[i].Points;
            var (min, max) = Lines.Bounds(outline);
            foreach (var here in taken.Between(min, max))
            foreach (var house in here)
                if (Overlap(houses[house].Points, outline)) return;
            foreach (var here in passed.Between(min - new Vector2(2f), max + new Vector2(2f)))
            foreach (var point in here)
                if (Lines.Contains(outline, point) || Lines.DistanceTo(outline, point) < 2f) return;
            missing[i] = true;
        });
        var found = new List<KnownBuilding>();
        for (var i = 0; i < missing.Length; i++)
            if (missing[i]) found.Add(known[i]);
        return found;

        // ponytail: two that cross without a corner or the middle of one in the other don't count, which takes long thin ones.
        static bool Overlap(List<Vector2> a, List<Vector2> b)
        {
            foreach (var point in a)
                if (Lines.Contains(b, point)) return true;
            foreach (var point in b)
                if (Lines.Contains(a, point)) return true;
            return Lines.Contains(a, MiddleOf(b)) || Lines.Contains(b, MiddleOf(a));
        }
    }

    private static Vector2 MiddleOf(List<Vector2> points)
    {
        var sum = Vector2.Zero;
        foreach (var point in points) sum += point - points[0];
        return points[0] + sum / points.Count;
    }

    /// <summary>The number that a tag starts with, or 0: "12.5 m" is 12.5, and "5;6" is 5.</summary>
    internal static float Number(string? tag)
    {
        if (tag is null) return 0f;
        var text = tag.AsSpan().Trim();
        var length = 0;
        while (length < text.Length && (char.IsAsciiDigit(text[length]) || text[length] == '.' || length == 0 && text[length] == '-')) length++;
        return float.TryParse(text[..length], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0f;
    }

    // Things by the squares they're in.
    private sealed class Grid<T>(float size)
    {
        private readonly Dictionary<(int, int), List<T>> _cells = [];

        public void Add(Vector2 at, T thing) => Add(at, at, thing);

        public void Add(Vector2 min, Vector2 max, T thing)
        {
            var (from, to) = (Cell(min), Cell(max));
            for (var z = from.Z; z <= to.Z; z++)
            for (var x = from.X; x <= to.X; x++)
                (CollectionsMarshal.GetValueRefOrAddDefault(_cells, (x, z), out _) ??= []).Add(thing);
        }

        public IEnumerable<List<T>> Near(Vector2 at, float reach) => Between(at - new Vector2(reach), at + new Vector2(reach));

        public IEnumerable<List<T>> Between(Vector2 min, Vector2 max)
        {
            var (from, to) = (Cell(min), Cell(max));
            for (var z = from.Z; z <= to.Z; z++)
            for (var x = from.X; x <= to.X; x++)
                if (_cells.TryGetValue((x, z), out var here)) yield return here;
        }

        private (int X, int Z) Cell(Vector2 at) => ((int)MathF.Floor(at.X / size), (int)MathF.Floor(at.Y / size));
    }
}
