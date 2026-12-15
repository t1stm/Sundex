# Forest.Components

Sample game component library demonstrating `[SundexComponent]` and `[EditorField]` authoring with `Sundex.ECS` and `Sundex.ECS.Generator`.

Load the built assembly into the level editor with:

```sh
dotnet run --project Tools/Sundex.Editor -- --game-assembly Samples/Forest.Components/bin/Debug/net10.0/Forest.Components.dll
```

## Files

- `ForestComponents.cs` declares sample gameplay components (`Campfire`, `LootChest`, `NpcSpawner`).
