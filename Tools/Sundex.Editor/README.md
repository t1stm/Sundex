# Sundex.Editor

A live 3D level editor built on Sundex UI and [Sundex.Render3D.Landscape](../../Engine/Sundex.Render3D.Landscape/README.md) for sculpting terrain, painting surface materials and placing models in fixed or infinite levels.

## Run

You need the .NET 10 SDK and `slangc`/`spirv-cross` on `PATH`, as [BUILDING.md](../../BUILDING.md) describes.

```bash
dotnet run --project Tools/Sundex.Editor/Sundex.Editor.csproj
dotnet run --project Tools/Sundex.Editor/Sundex.Editor.csproj -- --level path/to/level
```

Hold right mouse button to look, `W` `A` `S` `D` `Q` `E` to fly (`Shift` faster), `Ctrl+Z`/`Ctrl+Y` to undo/redo, `Ctrl+S` to save, `[` `]` for brush size, `Delete` to remove a selected object and `Home` to return to spawn. Drag `.gltf` or `.glb` files onto the window to import them.

## Files

- `Program.cs` parses `--level` and launches the editor window.
- `EditorScene.cs` owns the 3D view, input routing, tools and level lifecycle.
- `EditorState.cs` holds the reactive UI state bound to the overlay.
- `EditorCamera.cs` handles free-fly movement and terrain ray picking.
- `TerrainBrush.cs` sculpts heights and paints surface materials onto level chunks.
- `ObjectManager.cs` cooks imported models, places and picks instances, and manages scene handles.
- `UndoStack.cs` stores undo and redo commands.
- `EditorDialogs.cs` builds the modal dialogs for new, open, save, import and unsaved-changes prompts.
- `Markup/` holds the Markup 2.0 overlay document and stylesheet.
