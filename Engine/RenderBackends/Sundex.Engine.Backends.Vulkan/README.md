# Sundex.Engine.Backends.Vulkan

The Vulkan 1.3+ backend for [Sundex.Engine](../../Sundex.Engine/README.md).

```sh
dotnet add package Sundex.Engine.Backends.Vulkan --prerelease
```

- `VulkanBackend` is the backend to list before `OpenGLBackend` when creating a `Game`.
- `VkGraphicsDevice` implements `IGraphicsDevice` on Vulkan 1.3 (with 1.4 fast paths when available).
- Sundex.Engine doesn't reference `OpenTK.Graphics`, so Sundex's Vulkan code lives in this project.

## Layout

The folders group code only. Every type stays in the `Sundex.Engine.Backends.Vulkan` namespace.

- `Device/` holds `VkGraphicsDevice`, physical device selection and the swapchain.
- `Commands/` holds `VkCommandList`, the render graph executor and the GPU timer.
- `Memory/` holds the device memory allocator and the per-frame host ring.
- `Resources/` holds buffer, texture and readback resources and the bindless table.
- `Pipelines/` holds pipeline creation, the pipeline cache and vertex pulling.
- `Shaders/` holds shader modules and pipeline layouts.
