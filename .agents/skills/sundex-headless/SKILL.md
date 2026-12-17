---
name: sundex-headless
description: Run Sundex samples and GPU tests on a private headless Xwayland display with DRI3 GPU acceleration (OpenGL and Vulkan) without opening windows on the user's desktop. Use instead of xvfb-run for any GUI, OpenGL, or Vulkan test or sample run.
---

# Sundex, headless

`sundex-headless.sh` (next to this file) manages a private headless `weston --backend=headless --renderer=gl` + rootful `Xwayland` display (`:97` by default). Because Xwayland on headless weston supports DRI3, both OpenGL and Vulkan render on the real GPU without opening any window on the user's desktop.

**Never use `xvfb-run` for Vulkan or GPU tests.** Xvfb lacks DRI3, so Vulkan drivers cannot create swapchains there, and plain `dotnet run` under Wayland opens a window on the user's desktop because GLFW prefers Wayland unless `XDG_SESSION_TYPE=x11` is set and `WAYLAND_DISPLAY` points to the private compositor.

## Quick start

```bash
S=.agents/skills/sundex-headless

# Run any test suite or command synchronously on the private GPU display:
bash $S/sundex-headless.sh run dotnet test --solution Sundex.slnx
SUNDEX_RENDER_BACKEND=Vulkan bash $S/sundex-headless.sh run dotnet test src/Tests/Sundex.Components.Tests/Sundex.Components.Tests.csproj

# Launch a sample app in the background (defaults to src/Samples/FlyingMoai.Desktop/FlyingMoai.Desktop.csproj):
bash $S/sundex-headless.sh start
bash $S/sundex-headless.sh shot moai     # -> /tmp/sundex-headless/shots/moai.png
bash $S/sundex-headless.sh stop           # stops app, VNC, Xwayland, weston
```

## Commands

- `display-start` / `display-stop`: start or stop the private `weston` + `Xwayland` display.
- `run <command> [args...]`: ensure the private display is running, then run `<command>` synchronously with `XDG_SESSION_TYPE=x11`, `DISPLAY`, and private `WAYLAND_DISPLAY`.
- `start [csproj-or-exe] [-- app args...]`: build (unless `SUNDEX_HEADLESS_NO_BUILD=1`), start VNC if `x11vnc` is available, launch the app on the private display, wait for its window, and print status.
- `stop` / `restart` / `status` / `log [lines]` / `wait <regex> [seconds]` / `shot [name]` / `vnc`.
- Input helpers: `move X Y`, `click X Y [button]`, `dblclick X Y`, `drag X1 Y1 X2 Y2 [button]`, `key <keys>`, `type <text>`, `scroll up|down [n]`.

## Environment variables

- `SUNDEX_HEADLESS_DISPLAY` (default `:97`)
- `SUNDEX_HEADLESS_SIZE` (default `1280x720`)
- `SUNDEX_HEADLESS_DIR` (default `/tmp/sundex-headless`)
- `SUNDEX_HEADLESS_VNC_PORT` (default `5901`)
- `SUNDEX_HEADLESS_NO_BUILD=1` to skip `dotnet build` in `start`
- `SUNDEX_HEADLESS_GPU=0` to fall back to `Xvfb` + software rendering (not suitable for Vulkan swapchains)
