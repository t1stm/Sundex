# Sundex.Engine

The base of Sundex: the window and scene loop, a backend-neutral renderer, Slug text and assets.
Every other Sundex package except Slug, Reactive and the markup generator builds on it.

```sh
dotnet add package Sundex.Engine --prerelease
```

## Game and scenes

- `Game` opens an OpenTK window and runs the scene loop, input, the frame tick and the clipboard. Alt+Enter, or Ctrl+Cmd+F on macOS, toggles fullscreen.
- `Scenes/` holds `Scene`, the base class an app's screens derive from, and `SceneManager`, which loads them and switches between them.
- `Threading/ThreadRunner` runs work on threads and tasks, and rethrows their exceptions on the main thread at `Update`.

## Rendering

- `Renderer/` is the backend-neutral API: `IGraphicsDevice` starts and ends frames, and `ICommandList` records passes, pipelines and draws.
- `Renderer/GraphicsBackend` is what a backend package implements. `Game` takes backends in order of preference and opens the window with the first one the machine runs. Set `SUNDEX_RENDER_BACKEND` to a backend's name to force it.
- [Sundex.Engine.Backends.OpenGL](../RenderBackends/Sundex.Engine.Backends.OpenGL/README.md) is the OpenGL backend.
- `Renderer/Cameras/`, `Renderer/Textures/` and `Renderer/Shaders/` hold cameras, textures with atlases, and shader loading.

## Text

- `Text/` lays out and draws text with [Slug](../Sundex.Slug/README.md).
- `Text/Fonts/FontProvider` bundles Lato Regular, Lato Bold and Lucide icons. `AddFont` adds an app's font, and `Alias` replaces the default.

## Assets

- `AssetManagement/AssetProvider` loads embedded resources from every assembly marked `[assembly: SundexAssets]`, and preloads graphics for `IGamePreloadable` types.
- Debug builds load assets from the project directory first, and reload stylesheets automatically when saved.
- `buildTransitive/Sundex.Engine.props` stamps the asset and source roots into an app's assembly. Project references must import it themselves.
