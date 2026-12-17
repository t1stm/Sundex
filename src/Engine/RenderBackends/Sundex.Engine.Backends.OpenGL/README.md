# Sundex.Engine.Backends.OpenGL

The OpenGL backend for [Sundex.Engine](../../Sundex.Engine/README.md): OpenGL 3.3 core on desktop, and WebGL 2 in the browser.

```sh
dotnet add package Sundex.Engine.Backends.OpenGL --prerelease
```

- `OpenGLBackend` is the desktop backend to list when creating a `Game`.
- `GLGraphicsDevice` implements `IGraphicsDevice`. `GLGraphicsDevice.CreateWebGL2` creates one for the current WebGL 2 context, and `RunNative` runs an app's own GL calls on the context's thread.
- Sundex.Engine doesn't reference `OpenTK.Graphics`, so Sundex's GL code lives in this project.
