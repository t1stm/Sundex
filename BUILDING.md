# Building Sundex

## Build the libraries

You need the .NET 10 SDK, `slangc` (`v2026.18.2`), and `spirv-cross` (`vulkan-sdk-1.4.363.0`). Put `slangc` and `spirv-cross` on `PATH`, or pass `-p:SundexSlangc=...` and `-p:SundexSpirvCross=...`. Run these from the repository root.

```sh
git submodule update --init
dotnet build Sundex.slnx
dotnet test --solution Sundex.slnx
```

The code is in `src/`. `deps/` holds the projects Sundex builds from source, as git submodules:

- `box3d` is the physics engine behind `Sundex.Physics`.
- `miniaudio` plays and decodes audio for `Sundex.Audio`.
- `fsr4up-vk` builds the optional FSR 4 library for Linux.

Update one to its latest version with `git submodule update --remote deps/box3d`, then commit `deps/box3d`.

`Sundex.Audio` builds its native audio library, miniaudio and the `sundex_audio` shim, for the host machine. On Linux and macOS the build runs `build/audio-native.sh` with `cc`, or `$CC` if set. On Windows the build skips it. Run `sh build/audio-native.sh win-x64 clang` from Git Bash, or take `sundex_audio.dll` from a CI build. Pass `-p:SundexSkipAudioNative=true` to skip the native build.

`Sundex.Physics` builds its native physics library, Box3D and the `sundex_physics` shim, the same way with `build/physics-native.sh`. On Windows, run `sh build/physics-native.sh win-x64 clang` from Git Bash, or take `sundex_physics.dll` from a CI build. Pass `-p:SundexSkipPhysicsNative=true` to skip it.

FSR 4 on Linux needs the library from [fsr4up-vk](https://github.com/auz466/fsr4up-vk). Build it into `Sundex.Render3D`. If you ship an app with the library, include fsr4up-vk's `THIRD_PARTY_NOTICES.md`.

```sh
deps/fsr4up-vk/tools/build/linux.sh --install "$PWD/src/Engine/Sundex.Render3D/Native/runtimes/linux-x64/native"
```

Debug builds need nothing else. Release builds validate the ImageSharp license, so set `SIXLABORS_LICENSE_KEY` in the environment or add a `sixlabors.lic` file.

To test an app against local changes, pack the libraries to a folder and use it as a package source.

```sh
dotnet pack Sundex.slnx -c Release -o artifacts -p:Version=0.0.1-local.1
```

A local pack ships only the native libraries present under `src/Engine/Sundex.Audio/Native/runtimes` and `src/Engine/Sundex.Physics/Native/runtimes`. Usually that is just the host's.

### Android

You need the .NET 11 SDK with the `android` workload, JDK 21, CMake, Ninja, and the Android SDK with platform 36 and the NDK. Set `ANDROID_HOME` to the Android SDK. Build the native libraries once, then the app.

```sh
sh build/android-native.sh
dotnet build -c Release path/to/MyGame.Android
```

Set `SundexAndroidRuntimes` to `android-arm64` or `android-x64` to build for one of them only.

[Sundex.Engine.Android](src/Engine/Sundex.Engine.Android/README.md) hosts the app.

## Start a new app

Sundex is published to nuget.org as prerelease packages. Create a console app and add `Sundex.Core`, which brings in Engine, Slug and Reactive, and a render backend.

```sh
dotnet new console -n MyGame
cd MyGame
dotnet add package Sundex.Core --prerelease
dotnet add package Sundex.Engine.Backends.OpenGL --prerelease
```

`Game` opens the window and runs the scene loop. Pass it the assemblies that hold your embedded assets and the render backends in order of preference, then load a scene once the window is up. The window opens with the first backend the machine runs.

```csharp
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Engine;
using Sundex.Engine.Backends.OpenGL;

using var logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();
using var game = new Game(logger, [typeof(Program).Assembly], new GameWindowSettings(), new NativeWindowSettings
{
    ClientSize = (1280, 720),
    Title = "My Game",
    Vsync = VSyncMode.On
}, "MyGame", [new OpenGLBackend()]);

game.Runtime.Enqueue(runtime => runtime.SceneManager.LoadScene("main", _ => new MainScene(runtime)));
game.Runtime.Enqueue(runtime => runtime.SceneManager.TransitionTo("main"));
game.Run();
```

`MainScene` derives from `Sundex.Engine.Scenes.Scene`, which takes the window's `GameRuntime`. Build its contents in `Initialize`, and draw them in `Render`. [Flying Moai's scene](src/Samples/FlyingMoai.Desktop/MoaiScene.cs) is a complete example. Keep textures, fonts and shaders as `EmbeddedResource` items. Add `Sundex.Audio` for sound.

For 3D, pass `new VulkanBackend(DeviceRequirements.Renderer3D)` and add `Sundex.Render3D`. Work that runs outside the frame pass, such as `ReferenceRenderer3D.RenderFrame`, goes in the scene's `RenderOffscreen`. [Lantern Grove](src/Samples/LanternGrove/README.md) renders into a texture there and copies it to the window in `Render`.

### UI and markup

Add the packages for the parts you use. `Sundex.Style.DSL` adds styling. `Sundex.Components` adds UI controls. `Sundex.Markup` adds Markup 2.0, and brings both of those and `Sundex.Markup.Generator`, which compiles the documents to C#.

```sh
dotnet add package Sundex.Markup --prerelease
```

The generator compiles every `.snx.xml` in the project into a component class in `$(RootNamespace).Markup`. Set `SundexMarkupContext` in the project file to the type the documents bind to. Override the namespace with `SundexMarkupNamespace`. [Flying Moai](src/Samples/FlyingMoai/FlyingMoai.csproj) has documents with styles and logic under `Markup/`.

### Develop against a Sundex checkout

To change Sundex and the app together, reference the projects instead of the packages. Project references don't apply the packages' `buildTransitive` props, so import them yourself. The samples do the same.

```xml
<Import Project="../Sundex/src/Engine/Sundex.Engine/buildTransitive/Sundex.Engine.props"/>
<Import Project="../Sundex/src/UI/Sundex.Markup.Generator/buildTransitive/Sundex.Markup.Generator.props"/>

<ItemGroup>
  <ProjectReference Include="../Sundex/src/Engine/RenderBackends/Sundex.Engine.Backends.OpenGL/Sundex.Engine.Backends.OpenGL.csproj"/>
  <ProjectReference Include="../Sundex/src/UI/Sundex.Markup/Sundex.Markup.csproj"/>
  <ProjectReference Include="../Sundex/src/UI/Sundex.Markup.Generator/Sundex.Markup.Generator.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false"/>
</ItemGroup>
```

For a browser build, start from [the WASM sample](src/Samples/FlyingMoai.WASM/README.md).
