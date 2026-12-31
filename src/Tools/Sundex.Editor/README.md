# Sundex.Editor

A live 3D level editor built on Sundex UI and [Sundex.Render3D.Landscape](../../Engine/Sundex.Render3D.Landscape/README.md) for sculpting terrain, painting surface materials and placing models in fixed or infinite levels.

## Run

You need the .NET 10 SDK and `slangc`/`spirv-cross` on `PATH`, as [BUILDING.md](../../../BUILDING.md) describes.

```bash
dotnet run --project src/Tools/Sundex.Editor/Sundex.Editor.csproj
dotnet run --project src/Tools/Sundex.Editor/Sundex.Editor.csproj -- --level path/to/level
dotnet run --project src/Tools/Sundex.Editor/Sundex.Editor.csproj -- --game-assembly path/to/Game.dll
dotnet run --project src/Tools/Sundex.Editor/Sundex.Editor.csproj -- --mcp
dotnet run --project src/Tools/Sundex.Editor/Sundex.Editor.csproj -- --join address
```

`--game-assembly` loads a game's components into the Add Component menu and reloads them when the DLL changes. Pass it once per assembly.

Hold right mouse button to look, `W` `A` `S` `D` `Q` `E` to fly (`Shift` faster, scroll or `-` `=` adjusts speed), `Alt+LMB` to orbit, `MMB` to pan, `Ctrl+1`–`9` to save and `Shift+1`–`9` to recall quick camera slots that last until the editor closes, `` ` `` or `Numpad 7` for a top-down view, `Home` to return to spawn, `Tab` to walk the level, with `E` to use what you look at and `F` for a flashlight, and `P` to simulate. Use `1`–`9` and `0` to pick a tool, left to right on the tool dock, `T`/`R`/`Y` for move/rotate/scale gizmos, `X` for local/world axes, `Ctrl` to snap, `V` to snap to a vertex, `End` to drop to the ground, `F` to frame the selection, `Shift`/`Ctrl`-click or box-drag to multi-select, `Ctrl+D`/`C`/`V` to duplicate/copy/paste, `Ctrl+G`/`Ctrl+Shift+G` to group/ungroup, `Delete` or `Backspace` to remove, `Ctrl+Z`/`Ctrl+Y` to undo/redo, `Ctrl+S` to save, `[` `]` for brush size and `Ctrl+Space` to hide or show both side panels. The buttons at the ends of the top bar hide and show each panel on its own. Drag `.gltf` or `.glb` files onto the window to import them.

**View > Controls** switches between mouse and trackpad controls and sets scrolling, sensitivity and inversion for each. With trackpad controls, a two-finger scroll looks around, or pans in the top-down view. `Shift` + scroll pans, `Alt` + scroll orbits and `Ctrl` + scroll changes the speed, or the height in the top-down view.

**Bookmarks**, the third tab of the left panel, lists named views that are saved in the level. Click one to jump there, search by name, and right-click one to rename, move or delete it. `+` bookmarks the current view.

**Simulate** runs the physics while you keep flying the camera. In Simulate and Walk mode, objects with **Static** off and a collider fall, float, carry you and can be pushed, together with the objects parented to them. They go back to their places when you stop. You can start and stop walking while the simulation runs.

**Add light emitter**, in the Edit menu and an object's right-click menu, puts a light under the selected object. It moves with the object, and prefabs made from the object include it.

**Graphs** in the Assets tab and the Object inspector author and attach [Sundex.Scripting](../../Engine/Sundex.Scripting/README.md) node graphs to objects. While walking or simulating, the canvas highlights nodes as they run and shows live variable values for the selected object.

The Sculpt tool's height settings also hold the level's tree line and snow line.

Click with the **Spline** tool to draw a path. Pick an end and click the ground to extend it, or click the other end to close it; `Esc` stops drawing. `Shift`+click adds a point between others, and `Shift`+drag or **Point height** raises or lowers one. Drag a handle to bend the path, with `Ctrl` for one side only. **View > Hide splines** hides the lines and points of all paths and the outlines of water. Where stamped paths meet, the later one takes the height of the earlier one, or of a paved road.

The tool also scatters a model or a prefab along a path, such as lamp posts beside a road, with a spacing and an offset to the side, up and along. They follow the path and the ground as either changes.

A road or trail spline can be paved under **Paving**, starting from a country road, a street, a gravel track or a tram track. Set its surfaces, lines, sidewalks, curbs, rails and wear, and give stretches of it other sidewalks. Stretches can also be modern, stone or wooden bridges, which run at the height of the path's points over the ground and other roads. Any textured material of the level can pave it. Place potholes, patches, cracks, stains, manholes, drains and crosswalks by clicking the road, or let **Scatter wear** add them and change them one by one. Potholes and curbs are part of the collision.

**Lanes** shows the road's lanes from left to right. Start from a layout, or pick a lane there or on the road to set its kind (cars, bus, bikes, parking, median or emergency), width, direction, turns and the line beside it, and to move, copy or remove it. **Emergency lane, whole road** adds one to all pieces of the road with the same name, or removes it. **Split road here** lets the lanes change along the way.

Drag the end of a road onto a lane of another road to start or end it there, or pick the lane under **Lane at this end**. Hold Ctrl to place the end freely.

**Connect lanes** marks where every lane starts and ends. Click one end, then where it should lead; click there again to disconnect them. A road that ends before the one it's led to with all its lanes is made longer. Other lanes that don't meet get a road between them, and `Shift` gives it the lanes beside them too. `Delete` leaves the lane to its roads again, and `Esc` lets go of it. A dashed ring marks where roads that end around an empty place can meet: click it, or lead a lane of one to another, to make a junction of them. Click a ring to choose who goes first at a junction, its stop lines, guide lines, arrows, crosswalks, allowed turns and lanes only for turning.

The **Water** tool adds lakes, rivers and oceans. **Generate lakes and streams** fills the hollows around the camera with natural lakes and carves the streams that connect them.

**View > Graphics settings** changes how the editor draws: VSync, render scale, upscaling, anti-aliasing, ray-traced lighting and landscape detail. The settings belong to the editor, not to the level.

Unsaved changes are autosaved to the level's `.autosave/` folder, and the editor offers to recover them after a crash. Recent levels, the graphics and control settings, the recovery marker and the assets of levels not saved yet live in `$LOCAL/SundexEditor`.

## Agents

AI agents can edit the open level through an [MCP](https://modelcontextprotocol.io) server on this machine. Switch it on in **Agents**, the fourth tab of the left panel, or start the editor with `--mcp [port]`. Add it to Claude Code with **Copy setup** in that tab, or with:

```bash
claude mcp add --transport http sundex http://127.0.0.1:7420/mcp
```

Each client gets a number, or the name at the end of its URL, such as `http://127.0.0.1:7420/mcp/houses`.

Agents can sculpt and paint terrain, lay roads and water, place and change everything in a level, build models, grow trees and garden plants, author and test node graphs, import CC0 models and textures from [Poly Haven](https://polyhaven.com) and [ambientCG](https://ambientcg.com) and CC0 sounds from [Openverse](https://openverse.org), change the environment and the graphics settings, and take screenshots. Several agents can work at the same time and leave each other notes. They have a camera of their own, so your view, selection and tool stay as they are. Their edits are in the same undo history as yours.

Openverse allows few sound searches a day without an account. To raise that, [register](https://docs.openverse.org/api/reference/authentication_and_throttling.html) and set `OPENVERSE_CLIENT_ID` and `OPENVERSE_CLIENT_SECRET` for the editor.

The Agents tab shows the last picture and the latest calls of each client. Click a client to open its picture and list only its calls, and click **Follow** to look where it looks, in the view mode of its pictures, until you move the camera. Click a call to go to its place, and right-click an edit to undo it. The view marks where agents look and what they change, which **View > Hide what agents do** turns off.

## People

Several people can edit one level at once over the local network. Whoever has the level turns on **Open to LAN** in **People**, the last tab of the left panel, and lets each guest in. Guests pick the session under **Nearby** in the same tab, type its address, or start the editor with `--join address`. Everybody needs the same version of the editor.

The view marks where the others look, what they selected and where they paint, and **Follow** in the People tab looks where somebody looks until you move the camera. Meanwhile the others see you as spectating, without your view. Undo takes back only your own edits.

The level stays on the host's computer. A guest's **Save** writes a copy on the guest's own computer and never saves anything on the host's.

The host's firewall has to let the local network in on TCP port 7430, and on UDP port 7431 on every computer for Nearby. The connection isn't encrypted, so open a level only on a network you trust.

## Files

- `Program.cs` parses `--level`, `--game-assembly`, `--mcp` and `--join` and launches the editor window.
- `EditorScene.cs` owns the 3D view, overlay and level lifecycle; `EditorScene.Viewport.cs` handles viewport input, camera modes and gizmo drags; `EditorScene.Objects.cs` manages selection, the outliner and inspector edits; `EditorScene.Overlay.cs` draws viewport debug overlays; `EditorScene.Terrain.cs` handles terrain brushes, materials, splines and prop scatter; `EditorScene.Roads.cs` handles paved roads and what's placed on them; `EditorScene.Lanes.cs` handles lanes, how they're connected, and junctions; `EditorScene.Components.cs` builds the component cards and loads game component assemblies.
- `EditorScene.Environment.cs`, `EditorScene.Lights.cs`, `EditorScene.Volumes.cs`, `EditorScene.Audio.cs`, `EditorScene.Water.cs`, `EditorScene.Spawns.cs`, `EditorScene.Bookmarks.cs`, `EditorScene.Prefabs.cs`, `EditorScene.Graphs.cs` and `EditorScene.ObjectGraphs.cs` each handle authoring of what they're named after; `EditorScene.Markers.cs` holds the selection and gizmo drags that lights, volumes, audio emitters, water bodies and spawns share.
- `EditorScene.ContentBrowser.cs` handles the Content Browser, its thumbnails and dragging assets into the level; `EditorScene.Libraries.cs` handles shared asset libraries and imports; `EditorScene.Export.cs` handles preflight validation and exporting; `EditorScene.CameraLink.cs` handles Live Camera Link.
- `EditorScene.Chrome.cs` builds the menu bar and the menus that the overlay's buttons open.
- `EditorScene.Graphics.cs` holds the graphics settings.
- `EditorScene.Controls.cs` applies and saves the control settings.
- `EditorControls.cs` defines the mouse and trackpad control settings.
- `GraphicsOption.cs` defines one setting of the Graphics panel.
- `EditorState.cs` holds the reactive UI state bound to the overlay.
- `EditorKeys.cs` holds the keyboard shortcuts that both input handling and the buttons' key chips use.
- `EditorIcons.cs` holds the Lucide codepoints of the editor's icons.
- `ToolButton.cs` defines the `tool-button` markup tag: a tool dock or viewport button whose name opens beside its icon when it's picked.
- `ScrubField.cs` is the inspector's number field: drag to change a value, click to type one.
- `EditorCamera.cs` handles free-fly, orbit, pan, top-down and bookmarked camera movement and terrain ray picking.
- `WalkPreview.cs` drives the first-person walk mode through the level's physics world.
- `TerrainBrush.cs` sculpts heights and paints surface materials onto level chunks.
- `ObjectManager.cs` cooks imported models in the background and keeps the staging folder of unsaved levels.
- `ThumbnailRenderer.cs` renders and caches 3D mesh thumbnails for the Content Browser.
- `UndoStack.cs` holds the undo and redo history and its commands.
- `EditorSession.cs` keeps the recent levels, the graphics and control settings and the crash-recovery marker.
- `EditorDialogs.cs` builds the modal dialogs for new, open, save, import and unsaved-changes prompts.
- `OutlinerRowPanel.cs` defines the `outliner-row` markup tag for drag-and-drop reparenting.
- `Graphs/` holds the node graph canvas, pure graph edits, link rules, layout boxes, searchable menus and graph undo commands.
- `Terrain/` holds brush shaping options, alpha stamps, heightmap/splatmap I/O, auto-paint rules, spline authoring, road details, lanes and the prop scatter brush.
- `Session/` holds shared sessions: hosting, joining, finding them on the network, and the People tab.
- `Mcp/` holds the MCP server and its tools, the Agents tab, the CC0 library search and the builders of models made from simple shapes and of plants.
- `Gizmos/` holds the 3D move, rotate and scale gizmo, volume face-resize handles and selection transform math.
- `Picking/` holds per-mesh triangle BVHs and ray picking for placed objects.
- `Markup/` holds the Markup 2.0 overlay components and `Editor.snx.ss`, which styles the whole editor, the dialogs and component cards included.
