using System.Text.Json;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     A node graph that runs on a <see cref="LevelObject" />, kept as plain data so the level format doesn't depend on
///     the runtime in Sundex.Scripting. An object can have the same graph more than once.
/// </summary>
public sealed record LevelGraphRef
{
    private static readonly Dictionary<string, JsonElement> NoVariables = [];

    /// <summary>The graph's path in the level, as in <see cref="Level.Graphs" />, such as <c>Graphs/door.snx.graph</c>.</summary>
    public string Graph { get; init; } = "";

    public bool Enabled { get; init; } = true;

    /// <summary>Start values that replace those of the graph's exposed variables.</summary>
    public IReadOnlyDictionary<string, JsonElement> Variables { get; init; } = NoVariables;

    /// <summary>Whether two objects run the same graphs with the same start values.</summary>
    public static bool Same(IReadOnlyList<LevelGraphRef> a, IReadOnlyList<LevelGraphRef> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Graph != b[i].Graph || a[i].Enabled != b[i].Enabled || a[i].Variables.Count != b[i].Variables.Count) return false;
            foreach (var (name, value) in a[i].Variables)
                if (!b[i].Variables.TryGetValue(name, out var other) || value.GetRawText() != other.GetRawText())
                    return false;
        }
        return true;
    }

    internal static LevelGraphRef[] Copy(IReadOnlyList<LevelGraphRef> source)
    {
        if (source.Count == 0) return [];
        var copy = new LevelGraphRef[source.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            var variables = new Dictionary<string, JsonElement>(source[i].Variables.Count);
            foreach (var (name, value) in source[i].Variables) variables[name] = value.Clone();
            copy[i] = source[i] with { Variables = variables };
        }
        return copy;
    }

    internal static List<Dto>? ToDtos(IReadOnlyList<LevelGraphRef>? graphs)
    {
        if (graphs is not { Count: > 0 }) return null;
        var list = new List<Dto>(graphs.Count);
        foreach (var graph in graphs)
            list.Add(new Dto
            {
                Graph = graph.Graph,
                Enabled = graph.Enabled ? null : false,
                Variables = graph.Variables.Count > 0 ? new Dictionary<string, JsonElement>(graph.Variables) : null
            });
        return list;
    }

    internal static LevelGraphRef[] FromDtos(List<Dto>? dtos)
    {
        if (dtos is not { Count: > 0 }) return [];
        var graphs = new LevelGraphRef[dtos.Count];
        for (var i = 0; i < graphs.Length; i++)
            graphs[i] = new LevelGraphRef
            {
                Graph = (dtos[i].Graph ?? "").Trim().Replace('\\', '/'),
                Enabled = dtos[i].Enabled ?? true,
                Variables = dtos[i].Variables ?? NoVariables
            };
        return graphs;
    }

    internal sealed class Dto
    {
        public string? Graph { get; set; }
        public bool? Enabled { get; set; }
        public Dictionary<string, JsonElement>? Variables { get; set; }
    }
}
