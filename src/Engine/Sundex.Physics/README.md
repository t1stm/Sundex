# Sundex.Physics

Rigid-body physics and collision queries for Sundex apps through [Box3D](https://github.com/erincatto/box3d), with a capsule character controller. It doesn't depend on the rest of Sundex.

```sh
dotnet add package Sundex.Physics --prerelease
```

The build compiles the native physics library on Linux and macOS. See [BUILDING.md](../../../BUILDING.md) for Windows.

```csharp
using var world = new PhysicsWorld();
var ground = world.CreateBody(BodyType.Static, Vector3d.Zero);
world.AddBox(ground, new Vector3(50f, 0.5f, 50f), new Vector3(0f, -0.5f, 0f), new ShapeOptions());

var player = new KinematicCharacterController(world, new Vector3d(0, 0, 0));
player.Move(walkVelocity, dt);
world.Step(1f / 60f);
```

World positions are doubles. Use a world from one thread at a time.

## Files

- `PhysicsWorld.cs` holds a world: its bodies, shapes, ray casts and sensor events.
- `PhysicsGeometry.cs` holds the convex hulls, triangle meshes and height fields shapes are made from.
- `PhysicsTypes.cs` holds body and shape ids, shape options, collision layers, ray hits and sensor events.
- `KinematicCharacterController.cs` walks a capsule over the ground, up steps and against walls.
- `Native.cs` binds the native library.
- `Native/` holds the `sundex_physics` shim, built with Box3D from `deps/` by `build/physics-native.sh`.
