# Sundex.Render3D.Animation

Skeletal animation for [Sundex.Render3D](../Sundex.Render3D/README.md): clip playback, blending, state machines, root motion and foot IK.

```sh
dotnet add package Sundex.Render3D.Animation --prerelease
```

## Files

- `ClipSampler.cs` plays a cooked animation clip and raises its events.
- `SkeletonPose.cs` holds a skeleton's pose.
- `AnimationBlender.cs` blends poses and holds the bone masks and the 1D and 2D blend spaces.
- `AnimationStateMachine.cs` switches and cross-fades between animation states.
- `RootMotion.cs` extracts root motion from a clip.
- `TwoBoneIkSolver.cs` solves two-bone and foot IK.
