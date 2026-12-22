using System.Diagnostics;
using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>Something that keeps an area from being imported, said so that whoever ran the import can act on it.</summary>
public sealed class ImportException(string message) : Exception(message);

/// <summary>A square around a place, with its sides along north and east.</summary>
public readonly record struct ImportArea(double Latitude, double Longitude, double Size);

/// <summary>Turns a real area into a level.</summary>
public static class AreaImporter
{
    public const string Attribution =
        "Roads, water and house outlines © OpenStreetMap contributors (ODbL). Heights: Copernicus DEM GLO-30, © DLR e.V. 2010-2014 and " +
        "© Airbus Defence and Space GmbH 2014-2018, provided under COPERNICUS by the European Union and ESA. " +
        "Forests: © ESA WorldCover project 2021, contains modified Copernicus Sentinel data (CC BY 4.0).";

    /// <param name="folder">Where the level goes. It must not hold one yet.</param>
    /// <param name="osmFile">An OpenStreetMap extract with the area in it, or null to use the one of Bulgaria.</param>
    public static void Import(ImportArea area, string folder, string name, string? osmFile, Action<string> log)
    {
        if (File.Exists(Path.Combine(folder, LevelFile.ManifestFileName)) || File.Exists(Path.Combine(folder, LevelFile.LegacyManifestFileName)))
            throw new ImportException($"There is a level in {folder} already. Choose a new folder.");

        var watch = Stopwatch.StartNew();
        using var source = new AreaSource(area, osmFile, log);
        log("Reading heights and land cover...");
        var ground = source.ReadGround();
        ground.LowerBuiltUpAreas();
        log("Reading roads, water and houses...");
        var (ways, outlines, houses, crossings, places) = source.ReadMap();
        var plots = ClearPlots(houses, ground);

        // Trees grow up to about 1,850 m in Bulgaria, and higher towards the equator.
        var treeLine = Math.Clamp(MathF.Round((70f - MathF.Abs((float)area.Latitude)) * 68f), 1f, 4000f);
        var level = new Level { Name = name, Description = Attribution, TreeLine = treeLine, SnowLine = treeLine + 450f };
        var water = new WaterMaker(outlines, ways, ground);
        water.CarveLakes();
        level.Ground = ground.Build();
        level.HeightRange = level.Ground.HeightRange;
        var world = new World(level);
        water.AddTo(level, world);
        log($"{level.WaterBodies.Count} lakes and rivers.");

        var before = level.Splines.Count;
        RoadMaker.AddTo(level, world, ways, crossings, ground);
        log($"{level.Splines.Count - before} roads, tram tracks, tracks and paths. Joining them...");
        SplineLayers.JoinAll(level);

        level.Plots = plots;
        log($"{plots.All.Length} house plots.");
        PlaceMaker.AddTo(level, world, places);
        log($"{level.Bookmarks.Count} bookmarks.");
        level.Spawn = new LevelSpawn(NearestRoad(level));
        LevelFile.Save(level, folder);
        log($"Saved {folder} after {watch.Elapsed.TotalSeconds:F0} s.");
    }

    // Takes the forest off the houses and gives them a floor of bare soil.
    internal static LevelPlots ClearPlots(List<MapOutline> houses, GroundGrid ground)
    {
        var plots = new List<LevelPlots.Plot>(houses.Count);
        foreach (var house in houses)
        {
            var outline = Lines.Simplify(house.Points, 0.3f);
            for (var tolerance = 1f; outline.Count > LevelPlots.MaxPoints; tolerance *= 2f) outline = Lines.Simplify(house.Points, tolerance);
            if (MathF.Abs(Lines.Area(outline)) < 8f) continue;
            ground.ClearForest(outline, LevelPlots.Yard);
            plots.Add(new LevelPlots.Plot(outline.ToArray(), SurfaceMaterialTable.BuiltInDirt));
        }
        return LevelPlots.Create(plots);
    }

    // The point of a paved road that's closest to the middle.
    private static Vector2 NearestRoad(Level level)
    {
        var (nearest, best) = (Vector2.Zero, float.MaxValue);
        foreach (var spline in level.Splines)
        {
            if (spline.Road is null) continue;
            foreach (var point in spline.Points)
                if (point.Position.Xz.LengthSquared < best) (nearest, best) = (point.Position.Xz, point.Position.Xz.LengthSquared);
        }
        return nearest;
    }
}
