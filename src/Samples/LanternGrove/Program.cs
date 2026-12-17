using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Serilog;
using LanternGrove;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;

using var logger = new LoggerConfiguration().MinimumLevelFromEnvironment().WriteTo.Console().CreateLogger();
using var game = new Game(logger, [typeof(GroveScene).Assembly], new GameWindowSettings(), new NativeWindowSettings
{
    ClientSize = (1280, 720),
    Title = "Lantern Grove",
    Vsync = VSyncMode.On
}, "LanternGrove", [new VulkanBackend(DeviceRequirements.Renderer3D)]);

// Scenes touch the graphics device when they build, so they load once the window is up.
game.Runtime.Enqueue(runtime => runtime.SceneManager.LoadScene("grove", _ => new GroveScene(runtime)));
game.Runtime.Enqueue(runtime => runtime.SceneManager.TransitionTo("grove"));
game.Run();
