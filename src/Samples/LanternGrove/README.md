# Lantern Grove

A ring of standing stones lit by orbiting lanterns, drawn by [`Sundex.Render3D`](../../Engine/Sundex.Render3D/README.md) inside Sundex's `Game` on the Vulkan backend.

Run from the repository root with the .NET 10 SDK, `slangc` and a Vulkan 1.3 GPU.

```sh
dotnet run --project src/Samples/LanternGrove
```

## Controls

- `W` `A` `S` `D` move, `E` or `Space` rises, `Q` or `C` sinks, `Shift` moves faster.
- Drag with either mouse button, or use the arrow keys, to look around.
- `P` pauses the animation.

## Contents

- `Program.cs` starts the engine with the Vulkan backend.
- `GroveScene.cs` is the scene: camera, input, and the 3D frame.
- `Grove.cs` builds the meshes, materials, textures and lights, and animates them.
