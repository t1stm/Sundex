using System.Runtime.CompilerServices;
using System.Text.Json;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting;

/// <summary>The graphs of a <see cref="Level" />, which keeps them as text.</summary>
public static class LevelGraphs
{
    // Text is replaced when a graph changes, so each is parsed once.
    private static readonly ConditionalWeakTable<string, ScriptGraph> Parsed = [];

    /// <summary>The graph at <paramref name="path" />, or null when the level has none there. Don't change it; write a new one.</summary>
    /// <exception cref="JsonException">The file isn't a graph.</exception>
    public static ScriptGraph? Read(Level level, string path) =>
        level.Graphs.TryGetValue(path, out var json) ? Parsed.GetValue(json, ScriptGraph.Parse) : null;

    /// <summary>Puts <paramref name="graph" /> into the level at <paramref name="path" />. It's saved with the level.</summary>
    public static void Write(Level level, string path, ScriptGraph graph)
    {
        var json = graph.ToJson();
        Parsed.AddOrUpdate(json, graph);
        level.Graphs[path] = json;
    }

    /// <summary>The paths of the graphs that ship with the engine, <see cref="AddBuiltIn" /> puts into a level.</summary>
    public static readonly IReadOnlyList<string> BuiltIn = ["Graphs/door.snx.graph", "Graphs/lantern.snx.graph"];

    /// <summary>Puts one of the <see cref="BuiltIn" /> graphs into the level, unless it has one of that name.</summary>
    public static void AddBuiltIn(Level level, string path)
    {
        if (level.Graphs.ContainsKey(path)) return;
        using var stream = typeof(LevelGraphs).Assembly.GetManifestResourceStream(Path.GetFileName(path))
                           ?? throw new ArgumentException($"There's no built-in graph '{path}'.", nameof(path));
        using var reader = new StreamReader(stream);
        level.Graphs[path] = reader.ReadToEnd();
    }
}
