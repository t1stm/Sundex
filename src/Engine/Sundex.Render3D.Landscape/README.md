# Sundex.Render3D.Landscape

An infinite procedural landscape for `Sundex.Render3D`: terrain, forests, grass, wind, weather, seasons and a day-night cycle. It also runs the levels [Sundex.Editor](../../Tools/Sundex.Editor/README.md) saves.

## Build

You need `slangc` and `spirv-cross` on `PATH`, as [BUILDING.md](../../../BUILDING.md) describes.

```bash
dotnet build src/Engine/Sundex.Render3D.Landscape/Sundex.Render3D.Landscape.csproj
```

## Use

The device needs mesh shaders, so create it with `DeviceRequirements.Renderer3D`.

```csharp
var renderer = LandscapeRenderer.Create(runtime.Device);
using var level = LevelRuntime.Open(runtime.Device, runtime.AssetProvider.ShaderPool, renderer, levelFolder);
// or LevelRuntime.CreateProcedural(runtime.Device, runtime.AssetProvider.ShaderPool, renderer, seed)

level.Update(dt);
level.PrepareFrame(camera.Position);
renderer.RenderFrame(commands, level.Scene, camera, width, height, dt, target);
```

`level.World`, `QuerySurface` and `QueryTreesInRadius` answer gameplay queries. Placed objects without a mesh act as groups, and `SetHidden` toggles whether an object is drawn. With `LevelRuntimeOptions.EnablePhysics`, `level.Physics` holds the level's collision in a [Sundex.Physics](../Sundex.Physics/README.md) world: the ground, buildings and tree trunks near the points its `Update` is given, and the colliders of placed objects whose `Collider` is set. A level folder holds `level.snx.json`, `chunks.snx.bin`, `chunks-on-top.snx.bin` if ground was edited on top of stamped splines, `ground.snx.bin` if the level has measured ground, `plots.snx.bin` if it has house plots, and its cooked models in `Assets/`; version 1 folders (`level.json`, `chunks.bin`, `.sxms`) still load. A level can import shared asset folders and refer to their files as `$alias/path`; `LevelRuntimeOptions.AssetSearchPaths` lists where imports are looked up besides the level folder.

Debug builds reload edited shaders automatically.

## Files

- `World.cs` holds the world: its heights, surfaces, trees and spawn point.
- `LandscapeRenderer.cs` creates a renderer with the landscape's settings.
- `GpuTerrain.cs` draws the terrain.
- `GpuTrees.cs` draws the nearby trees.
- `TreeBark.cs` bakes the bark of oak and spruce.
- `VisPipelines.cs` holds the compute pipelines that shade the ground and the trees' stems from the visibility buffer.
- `GroundMaps.cs` bakes bare soil and rock.
- `Water/` holds the lakes, rivers and oceans: their rendering, buoyancy and `WaterGenerator.cs`, which lays out natural lakes and streams.
- `Roads/` holds the paved roads: their shape, the junctions where they meet and how lanes lead through them, how lanes line up from road to road, painted markings, bridges, mesh, height queries and rendering.
- `Buildings/` holds the plain blocks on house plots: their shape and rendering.
- `GpuDistantTrees.cs` draws the far trees.
- `GpuGrass.cs` draws the nearby grass.
- `ChunkProxySystem.cs` draws the far grass.
- `GpuPrecipitation.cs` draws rain and snow.
- `GpuFallingLeaves.cs` draws falling leaves.
- `WindField.cs` and `TurbulenceField.cs` simulate the wind.
- `Trees.cs` holds the tree species.
- `Seasons.cs` holds the season's colours and weights.
- `DayNight.cs` holds the clock and calendar, and lights the scene.
- `Ephemeris.cs` places the sun, moon, stars and planets.
- `VistaFeatures.cs`, `VegetationFeatures.cs` and `SurfaceMaterialSettings.cs` hold rendering settings.
- `Levels/LevelRuntime.cs` runs a level: its world, scene, placed objects, lights, volumes, spawns, prefabs, environment and live hot-reload.
- `Levels/LevelView.cs` draws a running level from a second camera.
- `Levels/LevelAssetResolver.cs` resolves a level's asset paths through its folder, `.snx.lvl` archive and imported folders or `.snx.lib` libraries.
- `Levels/LevelChunkStore.cs` reads and streams `chunks.snx.bin` v2 indexed chunks.
- `Levels/LevelValidator.cs` and `Levels/LevelExporter.cs` validate levels and export Thin or Standalone `.snx.lvl` bundles.
- `Levels/LevelWatcher.cs` and `Levels/LiveCameraLink.cs` watch level saves for live hot-reload and sync editor camera poses over loopback UDP.
- `Levels/LevelPhysics.cs` holds a level's collision, placed objects' colliders and blocker/trigger volumes.
- `LandscapeColliders.cs` streams the ground and tree trunks into a physics world.
- `Levels/RealGround.cs` holds a level's measured heights and forests, with generated terrain beyond them.
- `Levels/SplineGround.cs` shapes the ground along stamped roads, trails and rivers.
- `Levels/LevelPlots.cs` holds the outlines and heights of buildings, with a bare floor around each.
- `Levels/SampledStamp.cs` converts levels that were saved with that ground in their chunks.
- `Levels/WaterSpatialIndex.cs` finds the water at a place.
- `Levels/` also holds the level format (`Level.cs`, `LevelLight.cs`, `LevelVolume.cs`, `LevelSpline.cs`, `LevelRoad.cs`, `RoadLane.cs`, `LevelJunction.cs`, `LevelBookmark.cs`, `LevelPrefab.cs`), immutable edited chunks, 256-entry material table, file I/O and GPU sync.
- `Assets/Shaders/` holds the Slang shaders.
- `Assets/Textures/Roads/` holds the paving textures, credited in its `CREDITS.md`.
