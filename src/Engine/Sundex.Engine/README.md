# Sundex.Engine

The base of Sundex: the window and scene loop, a backend-neutral renderer, Slug text and assets.
Every other Sundex package except Slug, Reactive and the markup generator builds on it.

```sh
dotnet add package Sundex.Engine --prerelease
```

## Game and scenes

- `Game` opens an OpenTK window and runs the scene loop, input, the frame tick and the clipboard. Alt+Enter, or Ctrl+Cmd+F on macOS, toggles fullscreen. Set `RenderOnDemand` and `Busy` to skip idle frames and wait on window events.
- `Scenes/` holds `Scene`, the base class an app's screens derive from, and `SceneManager`, which loads them and switches between them.
- `Threading/ThreadRunner` runs work on threads and tasks, and rethrows their exceptions on the main thread at `Update`.

## Rendering

- `Renderer/` is the backend-neutral API: `IGraphicsDevice` starts and ends frames, and `ICommandList` records passes, pipelines and draws.
- `Renderer/GraphicsBackend` is what a backend package implements. `Game` takes backends in order of preference and opens the window with the first one the machine runs. `SUNDEX_RENDER_BACKEND` forces one by name.
- [Sundex.Engine.Backends.OpenGL](../RenderBackends/Sundex.Engine.Backends.OpenGL/README.md) is the OpenGL backend.
- `Renderer/Cameras/`, `Renderer/Textures/` and `Renderer/Shaders/` hold cameras, textures with atlases, and shader loading.

## Text

- `Text/` lays out and draws text with [Slug](../Sundex.Slug/README.md).
- `Text/Fonts/FontProvider` bundles Lato Regular, Lato Bold and Lucide icons. `AddFont` adds an app's font, and `Alias` replaces the default.

## Assets

- `AssetManagement/AssetProvider` loads embedded resources from every assembly marked `[assembly: SundexAssets]`, and preloads graphics for `IGamePreloadable` types.
- Debug builds load assets from the project directory first, and reload stylesheets automatically when saved.
- `buildTransitive/Sundex.Engine.props` stamps the asset and source roots into an app's assembly. Project references must import it themselves.

## Environment variables

`Game` logs the ones that are set, and warns about values it ignores or clamps.

| Variable | Value | Effect |
|---|---|---|
| `SUNDEX_DEV` | `0` or `1` | Overrides the `Sundex.Development` switch. |
| `SUNDEX_RENDER_BACKEND` | backend name | Forces a graphics backend. |
| `SUNDEX_VULKAN_DEVICE` | part of a name | Picks the Vulkan device. |
| `SUNDEX_VULKAN_VALIDATION` | `sync`, `gpu` | Adds validation-layer checks in development builds. |
| `SUNDEX_DISABLE_FEATURES` | `mesh-shader`, `task-shader`, `ray-query`, `acceleration-structure`, `opacity-micromap`, `async-compute`, `transfer-queue`, `divisor`, `rebar`, `wave64`, `shading-rate` | Treats device features as missing. Without `wave64`, ray tracing shaders run in waves of 32. |
| `SUNDEX_ASYNC_COMPUTE` | `0` or `1` | Opens the compute queue that `UseAsyncCompute` needs. |
| `SUNDEX_GRAPHICS_DRIVER` | name of a driver in the APK | Uses that driver in an Android app instead of the picked one. |
| `SUNDEX_PIPELINE_CACHE` | folder or `off` | Moves or turns off the Vulkan pipeline cache. |
| `SUNDEX_SLANGC`, `SUNDEX_SPIRV_CROSS`, `SUNDEX_SPIRV_VAL` | path | Shader tools to use instead of the ones on `PATH`. |
| `SUNDEX_RESOLUTION` | `1280x720` | Window client size. |
| `SUNDEX_MAXIMIZE` | `0` or `1` | Opens the window maximized, or not. |
| `SUNDEX_HDR` | `0` or `1` | HDR10 output, where the desktop offers it. Vulkan only, and on Linux only under Wayland. |
| `SUNDEX_VSYNC` | `on`, `off`, `adaptive` | Overrides the app's vsync. |
| `SUNDEX_LOG_LEVEL` | Serilog level | Minimum log level, for loggers built with `MinimumLevelFromEnvironment()`. |
| `SUNDEX_AUDIO` | `off` | Opens a silent audio device. |
| `SUNDEX_REDUCED_MOTION` | `0` or `1` | Overrides the desktop's reduced-motion setting. |
| `SUNDEX_FIXED_DT` | seconds | Fixed frame delta for updates and rendering. |
| `SUNDEX_EXIT_AFTER` | frames | Closes the window after that many frames. |
| `SUNDEX_CAPTURE` | `frame:path.png` | Saves that frame as a PNG, then closes unless `SUNDEX_EXIT_AFTER` is set. |
| `SUNDEX_GPU_MARKS` | `0` or `1` | Logs the render pass that the GPU stopped in when it hangs. |
| `SUNDEX_GPU_TIMINGS` | `path.csv` | Writes per-pass and whole-frame GPU times, and logs their percentiles on exit. |
| `SUNDEX_OPAQUE_PIPELINE` | `forward`, `visbuf` | How the 3D renderer shades opaque geometry. |
| `SUNDEX_RTGI`, `SUNDEX_RTGI_FG_DIST`, `SUNDEX_RTGI_FG_TMAX`, `SUNDEX_RTGI_SHADOWMAP`, `SUNDEX_RT_PATH`, `SUNDEX_RT_DEBUG` | see `ReferenceRenderer3D` | Ray-traced GI quality, distances and debug views. |

`SUNDEX_VULKAN_VALIDATION` and `SUNDEX_DISABLE_FEATURES` take several values, comma-separated. On-or-off variables also take `on`, `off`, `true`, `false`, `yes` and `no`.
