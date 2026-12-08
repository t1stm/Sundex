using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Serilog;
using FlyingMoai;
using FlyingMoai.Desktop;
using Sundex.Engine;
using Sundex.Engine.Backends.OpenGL;
using Sundex.Engine.Backends.Vulkan;

using var logger = new LoggerConfiguration().MinimumLevelFromEnvironment().WriteTo.Console().CreateLogger();
using var game = new Game(logger, [typeof(MoaiGame).Assembly], new GameWindowSettings(), new NativeWindowSettings
{
    ClientSize = (480, 720),
    Title = "Flying Moai",
    Vsync = VSyncMode.On
}, "FlyingMoai", [new VulkanBackend(), new OpenGLBackend()]);

// Scenes touch the graphics device when they build, so they load once the window is up.
game.Runtime.Enqueue(runtime => runtime.SceneManager.LoadScene("moai", _ => new MoaiScene(runtime)));
game.Runtime.Enqueue(runtime => runtime.SceneManager.TransitionTo("moai"));
game.Run();
