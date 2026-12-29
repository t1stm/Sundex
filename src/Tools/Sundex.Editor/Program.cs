using System.Globalization;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;

namespace Sundex.Editor;

internal static class Program
{
    private static void Main(string[] args)
    {
        string? levelPath = null;
        var gameAssemblies = new List<string>();
        int? mcpPort = null;
        string? joinAddress = null;
        string? exportPath = null;
        var maxTexture = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--level" && i + 1 < args.Length)
                levelPath = args[++i];
            else if (args[i] == "--export" && i + 1 < args.Length)
                exportPath = args[++i];
            else if (args[i] == "--max-texture" && i + 1 < args.Length)
                maxTexture = int.Parse(args[++i], CultureInfo.InvariantCulture);
            else if (args[i] == "--game-assembly" && i + 1 < args.Length)
                gameAssemblies.Add(args[++i]);
            else if (args[i].StartsWith("--game-assembly=", StringComparison.Ordinal))
                gameAssemblies.Add(args[i]["--game-assembly=".Length..]);
            else if (args[i] == "--join" && i + 1 < args.Length)
                joinAddress = args[++i];
            else if (args[i] == "--mcp")
                mcpPort = i + 1 < args.Length && int.TryParse(args[i + 1], out var port) && args[++i].Length > 0 ? port : EditorScene.DefaultMcpPort;
        }

        if (exportPath is not null)
        {
            // Exports without a window: --level <folder> --export <file.snx.lvl> [--max-texture <pixels>].
            var level = LevelFile.Load(levelPath ?? throw new ArgumentException("--export needs a --level."));
            var result = LevelExporter.Export(level, levelPath, exportPath, new LevelExportOptions { MaxTextureSize = maxTexture });
            Console.WriteLine($"Exported {result.EntryCount} files to {result.OutputPath}, {result.TotalBytes >> 20} MB");
            return;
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

        game.Runtime.Enqueue(runtime => runtime.SceneManager.LoadScene("editor", _ => new EditorScene(runtime, levelPath, gameAssemblies, mcpPort, joinAddress)));
        game.Runtime.Enqueue(runtime => runtime.SceneManager.TransitionTo("editor"));
        game.Run();
    }
}
