# Sundex.Navigation

Tile-aligned navigation mesh baking, streaming, pathfinding, dynamic obstacles, and RVO crowd simulation for Sundex levels, built on DotRecast.

## Layout

- `NavTypes.cs` holds agent bake settings, area IDs, query filters, and debug geometry records.
- `NavGeometryCollector.cs` extracts tile triangle meshes and area volumes from terrain, trees, static colliders, blockers, water, and splines.
- `NavTileBaker.cs` builds 32×32 m Detour tiles aligned 1:1 with `LevelChunk` and serializes `.snx.nav` blobs.
- `LevelNavigation.cs` loads, streams, incrementally rebakes, and queries navmesh tiles, off-mesh links, dynamic obstacles, and crowds.
