# Sundex.Engine.Android

Runs a Sundex app on Android: a full-screen activity with a surface for the Vulkan backend, touch, keyboards and gamepads. It isn't in `Sundex.slnx`, because building it needs the .NET 11 SDK and its `android` workload. See [BUILDING.md](../../../BUILDING.md#android).

- `Sundex.Engine.Android.props` holds the build settings of an app. Import it in the app's project.
- `SundexActivity.cs` holds the activity that an app derives from.
- `AndroidGame.cs` runs the game's thread and passes it the surface and the input.
- `GameView.cs` is the view that the game draws to.
- `AndroidKeys.cs` maps Android's keys and buttons to the engine's.
- `GraphicsDrivers.cs` loads a Vulkan driver that the app brings along.
- `CrashReport.cs` tells the player why the last run ended.
- `LaunchOptionsActivity.cs` edits the app's `environment` file before the game starts (from App info preferences or the launcher shortcut).
- `LogcatSink.cs` writes the log to logcat, under the app's name.

Give the derived activity an `[Activity]` attribute with `ConfigurationChanges = HandledChanges`.

An app reads environment variables from the file `environment` in its external files folder, one `NAME=value` per line.

On phones with an Adreno GPU, an app can bring its own Vulkan driver, such as Mesa's Turnip. Add the driver's archive for [libadrenotools](https://github.com/bylaws/libadrenotools) as an `AndroidAsset` named `Drivers/<name>.zip`. `IGameHost.GraphicsDrivers` lists the drivers and `IGameHost.GraphicsDriver` picks one for the next start. If you ship such an app, include the licenses of libadrenotools and of the driver.
