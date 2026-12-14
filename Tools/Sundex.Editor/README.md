# Sundex.Editor

A live 3D level editor built on Sundex UI and [Sundex.Render3D.Landscape](../../Engine/Sundex.Render3D.Landscape/README.md) for sculpting terrain, painting surface materials and placing models in fixed or infinite levels.

## Run

You need the .NET 10 SDK and `slangc`/`spirv-cross` on `PATH`, as [BUILDING.md](../../BUILDING.md) describes.

```bash
dotnet run --project Tools/Sundex.Editor/Sundex.Editor.csproj
dotnet run --project Tools/Sundex.Editor/Sundex.Editor.csproj -- --level path/to/level
```

Hold right mouse button to look, `W` `A` `S` `D` `Q` `E` to fly (`Shift` faster, scroll adjusts speed), `Alt+LMB` to orbit, `MMB` to pan, `Ctrl+1`–`9` to save and `1`–`9` to recall camera bookmarks, `Numpad 7` for a top-down view, `Home` to return to spawn and `Tab` to walk the level. Use `T`/`R`/`Y` for move/rotate/scale gizmos, `X` for local/world axes, `Ctrl` to snap, `V` to snap to a vertex, `End` to drop to the ground, `F` to frame the selection, `Shift`/`Ctrl`-click or box-drag to multi-select, `Ctrl+D`/`C`/`V` to duplicate/copy/paste, `Ctrl+G`/`Ctrl+Shift+G` to group/ungroup, `Delete` to remove, `Ctrl+Z`/`Ctrl+Y` to undo/redo, `Ctrl+S` to save and `[` `]` for brush size. Drag `.gltf` or `.glb` files onto the window to import them.

Unsaved changes are autosaved to the level's `.autosave/` folder, and the editor offers to recover them after a crash. Recent levels, the recovery marker and the assets of levels not saved yet live in `$LOCAL/SundexEditor`.

## Files

- `Program.cs` parses `--level` and launches the editor window.
- `EditorScene.cs` owns the 3D view, overlay and level lifecycle; `EditorScene.Viewport.cs` handles viewport input, camera modes and gizmo drags; `EditorScene.Objects.cs` manages selection, the outliner and inspector edits; `EditorScene.Overlay.cs` draws viewport debug overlays; `EditorScene.Terrain.cs` handles terrain brushes, materials, splines and prop scatter; `EditorScene.Phase3.cs` handles lights, volumes, spawns, prefabs and environment authoring; `EditorScene.Phase4.cs` handles the Content Browser, library imports, preflight validation, exporting and Live Camera Link.
- `EditorState.cs` holds the reactive UI state bound to the overlay.
- `EditorCamera.cs` handles free-fly, orbit, pan, top-down and bookmarked camera movement and terrain ray picking.
- `WalkPreview.cs` drives the first-person walk mode through the level's physics world.
- `TerrainBrush.cs` sculpts heights and paints surface materials onto level chunks.
- `ObjectManager.cs` cooks imported models in the background and keeps the staging folder of unsaved levels.
- `ThumbnailRenderer.cs` renders and caches 3D mesh thumbnails for the Content Browser.
- `UndoStack.cs` holds the undo and redo history and its commands.
- `EditorSession.cs` keeps the recent levels and the crash-recovery marker.
- `EditorDialogs.cs` builds the modal dialogs for new, open, save, import and unsaved-changes prompts.
- `OutlinerRowPanel.cs` defines the `outliner-row` markup tag for drag-and-drop reparenting.
- `Terrain/` holds brush shaping options, alpha stamps, heightmap/splatmap I/O, auto-paint rules, spline authoring and the prop scatter brush.
- `Gizmos/` holds the 3D move, rotate and scale gizmo, volume face-resize handles and selection transform math.
- `Picking/` holds per-mesh triangle BVHs and ray picking for placed objects.
- `Markup/` holds the Markup 2.0 overlay components and stylesheet.
