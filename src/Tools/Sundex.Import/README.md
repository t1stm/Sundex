# Sundex.Import

A command line tool that turns a real place into a level: its terrain, forests, roads with their lanes, turns, signals, bridges, sidewalks and crosswalks, tram tracks, trails, rivers, lakes and buildings, with generated terrain around it. Its cities, towns, villages and districts become bookmarks.

## Run

You need a network connection, [GDAL](https://gdal.org)'s command line tools on `PATH`, and what [BUILDING.md](../../../BUILDING.md) lists.

```bash
dotnet run -c Release --project src/Tools/Sundex.Import -- <latitude> <longitude> <kilometres across> <new level folder>
```

- `--name <name>` names the level. Without it, the level is named after its folder.
- `--osm <file.osm.pbf>` reads the map from an [OpenStreetMap extract](https://download.geofabrik.de) of your own. Without it, the tool downloads the one of Bulgaria to `$LOCAL/Sundex/Import/` and keeps it there.

- `--only-osm-buildings` leaves out the buildings that OpenStreetMap lacks.

Buildings are plain blocks. Their heights need GDAL's Parquet driver, which can be a package of its own, such as `arrow` on Arch Linux.

The place is at the level's origin, with east along +X and north along −Z, in metres. Open the level in [Sundex.Editor](../Sundex.Editor/README.md).

## Data

Heights come from Copernicus DEM GLO-30, forests and towns from ESA WorldCover 2021, and roads, water and buildings from OpenStreetMap. In the EU, [EUBUCCO](https://eubucco.com) adds estimated building heights and the buildings that OpenStreetMap lacks. The level's description holds the attribution they require. Keep it with anything you publish.

## Files

- `Program.cs` reads the command line.
- `AreaImporter.cs` runs the import.
- `AreaSource.cs` downloads and reads the data.
- `GroundGrid.cs` holds the measured heights and land cover.
- `WaterMaker.cs` makes lakes and rivers.
- `RoadMaker.cs` makes roads, tram tracks, tracks and paths.
- `BridgeFinder.cs` finds the roads' bridges and what they cross.
- `LaneReader.cs` reads the lanes of a road.
- `JunctionMaker.cs` gives junctions their signals, signs and forbidden turns.
- `RoadSides.cs` gives roads their sidewalks and crosswalks.
- `BuildingMaker.cs` makes buildings and finds their heights.
- `PlaceMaker.cs` makes bookmarks of cities, towns, villages and districts.
- `Lines.cs` holds the geometry they share.
