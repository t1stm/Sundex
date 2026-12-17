using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape;
using Sundex.Render3D;

namespace Sundex.Editor;

internal static class Program
{
    private static void Main(string[] args)
    {
        string? levelPath = null;
        var gameAssemblies = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--level" && i + 1 < args.Length)
                levelPath = args[++i];
            else if (args[i] == "--game-assembly" && i + 1 < args.Length)
                gameAssemblies.Add(args[++i]);
            else if (args[i].StartsWith("--game-assembly=", StringComparison.Ordinal))
                gameAssemblies.Add(args[i]["--game-assembly=".Length..]);
        }

        using var logger = new LoggerConfiguration()
            .MinimumLevelFromEnvironment()
            .WriteTo.Console()
            .CreateLogger();

        var vsyncOff = string.Equals(Environment.GetEnvironmentVariable("SUNDEX_VSYNC"), "off", StringComparison.OrdinalIgnoreCase);

        using var game = new Game(
            logger,
            [typeof(Program).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            new GameWindowSettings(),
            new NativeWindowSettings
            {
                ClientSize = (1280, 720),
                MinimumClientSize = (1080, 720),
                Title = "Sundex Editor",
                Vsync = vsyncOff ? VSyncMode.Off : VSyncMode.On
            },
            "SundexEditor",
            [new VulkanBackend(DeviceRequirements.Renderer3D)]);

        game.Runtime.Enqueue(runtime => runtime.SceneManager.LoadScene("editor", _ => new EditorScene(runtime, levelPath, gameAssemblies)));
        game.Runtime.Enqueue(runtime => runtime.SceneManager.TransitionTo("editor"));
        game.Run();
    }
}
