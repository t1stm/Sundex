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
        "Forests: © ESA WorldCover project 2021, contains modified Copernicus Sentinel data (CC BY 4.0). " +
        "Estimated building heights: EUBUCCO v0.2 (ODbL).";

    private const string FootprintAttribution = " Buildings missing from OpenStreetMap: Microsoft Global ML Building Footprints (ODbL), from EUBUCCO.";

    /// <param name="folder">Where the level goes. It must not hold one yet.</param>
    /// <param name="osmFile">An OpenStreetMap extract with the area in it, or null to use the one of Bulgaria.</param>
    /// <param name="onlyOsmBuildings">Leaves out the buildings that OpenStreetMap lacks.</param>
    public static void Import(ImportArea area, string folder, string name, string? osmFile, bool onlyOsmBuildings, Action<string> log)
    {
        if (File.Exists(Path.Combine(folder, LevelFile.ManifestFileName)) || File.Exists(Path.Combine(folder, LevelFile.LegacyManifestFileName)))
            throw new ImportException($"There is a level in {folder} already. Choose a new folder.");

        var watch = Stopwatch.StartNew();
        using var source = new AreaSource(area, osmFile, log);
        log("Reading heights and land cover...");
        var ground = source.ReadGround();
        ground.LowerBuiltUpAreas();
        log("Reading roads, water and houses...");
        var map = source.ReadMap();
        var known = source.ReadKnownBuildings();
        if (onlyOsmBuildings) known.RemoveAll(building => !building.IsFromOsm);
        var plots = BuildingMaker.Make(map.Houses, known, map.Ways, ground);

        // Trees grow up to about 1,850 m in Bulgaria, and higher towards the equator.
        var treeLine = Math.Clamp(MathF.Round((70f - MathF.Abs((float)area.Latitude)) * 68f), 1f, 4000f);
        var level = new Level { Name = name, Description = known.Exists(building => !building.IsFromOsm) ? Attribution + FootprintAttribution : Attribution, TreeLine = treeLine, SnowLine = treeLine + 450f };
        var water = new WaterMaker(map.Water, map.Ways, ground);
        water.CarveLakes();
        level.Ground = ground.Build();
        level.HeightRange = level.Ground.HeightRange;
        var world = new World(level);
        water.AddTo(level, world);
        log($"{level.WaterBodies.Count} lakes and rivers.");

        var before = level.Splines.Count;
        RoadMaker.AddTo(level, world, map.Ways, map.Crossings, ground);
        log($"{level.Splines.Count - before} roads, tram tracks, tracks and paths. Joining them...");
        SplineLayers.JoinAll(level);
        JunctionMaker.AddTo(level, world, map.Signs, map.Bans);
        log($"{level.Junctions.Count} junctions with signals, signs or forbidden turns.");

        level.Plots = plots;
        log($"{plots.All.Length} buildings.");
        PlaceMaker.AddTo(level, world, map.Places);
        log($"{level.Bookmarks.Count} bookmarks.");
        level.Spawn = new LevelSpawn(NearestRoad(level));
        LevelFile.Save(level, folder);
        log($"Saved {folder} after {watch.Elapsed.TotalSeconds:F0} s.");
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
