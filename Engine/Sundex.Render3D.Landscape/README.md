# Sundex.Render3D.Landscape

An infinite procedural landscape for `Sundex.Render3D`: terrain, forests, grass, wind, weather, seasons and a day-night cycle.

## Build

You need `slangc` and `spirv-cross` on `PATH`, as [BUILDING.md](../../BUILDING.md) describes.

```bash
dotnet build Engine/Sundex.Render3D.Landscape/Sundex.Render3D.Landscape.csproj
```

## Use

The device needs mesh shaders, so create it with `DeviceRequirements.Renderer3D`.

```csharp
var renderer = LandscapeRenderer.Create(runtime.Device);
var world = new World(seed, VistaFeatures.All);
var scene = world.CreateSceneData(runtime.Device, runtime.AssetProvider.ShaderPool);
```

Debug builds reload edited shaders automatically.

## Files

- `World.cs` holds the world: its heights, surfaces, trees and spawn point.
- `LandscapeRenderer.cs` creates a renderer with the landscape's settings.
- `GpuTerrain.cs` draws the terrain.
- `GpuTrees.cs` draws the nearby trees.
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
- `Levels/` holds the level format, immutable edited chunks, 256-entry material table, file I/O and GPU sync.
- `Assets/Shaders/` holds the Slang shaders.
