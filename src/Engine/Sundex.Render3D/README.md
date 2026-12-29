# Sundex.Render3D

A GPU-driven clustered forward renderer on `Sundex.Engine`'s Vulkan 3D tier: two-phase Hi-Z occlusion culling, metallic-roughness shading, cascaded shadows, ray-traced or shadow-mapped shadows for point and spot lights, ray-traced reflections, variable rate shading, particles, dual Kawase bloom, MSAA, and ACES, AgX or Tony McMapface tonemapping. Geometry draws through task and mesh shaders when the device has them, and through indirect-count draws otherwise.

## Build

You need `slangc` and `spirv-cross` on `PATH`, as [BUILDING.md](../../../BUILDING.md) describes; the shaders compile at build time.

```bash
dotnet build src/Engine/Sundex.Render3D/Sundex.Render3D.csproj
```

The renderer needs a device created with `DeviceRequirements.Renderer3D`. [Lantern Grove](../../Samples/LanternGrove/README.md) shows it inside a `Game`.

## Files

The folders group code only. Every type stays in the `Sundex.Render3D` namespace.

- `Rendering/ReferenceRenderer3D.cs` holds the renderer's settings, debug shading views and frame setup.
- `Rendering/ReferenceRenderer3D.Graph.cs` builds each frame's render graph.
- `Rendering/ReferenceRenderer3D.Passes.cs` records the culling, depth, shadow, lighting and forward passes.
- `Rendering/ReferenceRenderer3D.VisBuffer.cs` records the visibility buffer's passes, which `SUNDEX_OPAQUE_PIPELINE=visbuf` turns on.
- `Rendering/ReferenceRenderer3D.LightShadows.cs` traces the point and spot lights' shadows.
- `Rendering/ReferenceRenderer3D.ShadingRate.cs` picks how coarsely the forward pass shades each part of the picture.
- `Rendering/RenderRates.cs` holds how often the passes at a reduced rate do their work.
- `Rendering/ReferenceRenderer3D.PostProcess.cs` records bloom, tonemapping and the overlay pass.
- `Rendering/ReferenceRenderer3D.GpuData.cs` holds the uniform and push-constant layouts.
- `Rendering/ICustomGeometry3D.cs` defines the hooks for custom geometry passes and post-tonemap overlays.
- `Rendering/DebugDraw3D.cs` draws post-tonemap debug lines and shapes over the frame.
- `Rendering/ShadowCascades.cs` places the four shadow cascades and owns their shadow map.
- `Rendering/Render3DShaders.cs` loads the embedded shader bundles.
- `Culling/CullingPipeline3D.cs` holds the culling: visibility history and the Hi-Z pyramid.
- `Culling/SceneBatches.cs` groups a scene's instances into batches per mesh and bucket.
- `Culling/DrawList.cs` holds one view's culled indirect draws.
- `Culling/CullingStats.cs` holds the culling statistics.
- `Culling/ArrangementBenchmark.cs` times culling reads over AoS, SoA and AoSoA(64) instance data.
- `Scene/Scene3DData.cs` holds what a frame draws.
- `Scene/MaterialTable.cs` holds the materials.
- `Scene/MeshLods.cs` holds the meshes' levels of detail, which culling picks from each instance's size on screen.
- `Scene/LightTable.cs` holds the sun, the ambient light and the point lights.
- `Scene/ParticleSystem3D.cs` holds the particles and their emitter settings.
- `Scene/ProceduralSceneBuilder.cs` builds the courtyard and the synthetic instancing scene.
- `Scene/CookedSceneLoader.cs` loads a folder that `src/Tools/Sundex.Cook` cooked.
- `Assets/Shaders/` holds the Slang shaders; `r3d_*.slang`, `vis_common.slang`, `vis_forward.slang` and `vis_barycentrics.slang` are modules the others import.
- `Assets/Luts/` holds Tony McMapface's LUT and its license.
