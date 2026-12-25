using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Scripting;

namespace Sundex.Editor.Graphs;

/// <summary>
///     The changes the canvas and the agents make to a graph. A graph in the editor is never changed in place: each edit
///     returns a new one that shares the nodes it left alone, so undo keeps the old graph as it is.
/// </summary>
internal static class GraphEdits
{
    public const string VariableOption = "variable";

    public static GraphNode? FindNode(this ScriptGraph graph, string id)
    {
        foreach (var node in graph.Nodes)
            if (node.Id == id) return node;
        return null;
    }

    public static Vector2 At(this GraphNode node) =>
        node.Position is [var x, var y, ..] ? new Vector2(x, y) : Vector2.Zero;

    /// <summary>A name that isn't taken: the last part of <paramref name="type" />, with a number when it's taken.</summary>
    public static string FreeId(ICollection<string> taken, string type)
    {
        var name = type[(type.LastIndexOf('/') + 1)..];
        if (!taken.Contains(name)) return name;
        for (var i = 2;; i++)
            if (!taken.Contains($"{name}{i}")) return $"{name}{i}";
    }

    public static ScriptGraph Add(ScriptGraph graph, NodeDefinition definition, Vector2 position, out string id)
    {
        id = FreeId(graph.Nodes.Select(n => n.Id).ToHashSet(), definition.Type);
        var config = definition.Options.ToDictionary(o => o.Name, o => ParseJson(o.DefaultJson));
        if (config.ContainsKey(VariableOption) && graph.Variables.Count > 0)
            config[VariableOption] = Text(graph.Variables[0].Name);
        return graph with
        {
            Nodes = [.. graph.Nodes, new GraphNode { Id = id, Type = definition.Type, Config = config, Position = Place(position) }]
        };
    }

    public static ScriptGraph Delete(ScriptGraph graph, IReadOnlySet<string> ids) => graph with
    {
        Nodes = [.. graph.Nodes.Where(n => !ids.Contains(n.Id)).Select(n => KeepLinks(n, link => !ids.Contains(link.Node)))]
    };

    public static ScriptGraph Move(ScriptGraph graph, IReadOnlySet<string> ids, Vector2 by) =>
        by == Vector2.Zero ? graph : Each(graph, ids.Contains, n => n with { Position = Place(n.At() + by) });

    /// <summary>
    ///     Leads a flow or a value from one node's output to another's input. An output flow leads to one node and an input
    ///     value comes from one, so the link that was there goes.
    /// </summary>
    public static ScriptGraph Connect(ScriptGraph graph, string from, string output, string to, string input, bool flow) => flow
        ? Change(graph, from, n => n with { Flows = With(n.Flows, output, new GraphLink(to, input)) })
        : Change(graph, to, n => n with
        {
            Inputs = With(n.Inputs, input, (n.Inputs.GetValueOrDefault(input) ?? new GraphInput()) with { Link = new GraphLink(from, output) })
        });

    /// <summary>Cuts every link at the socket. A value that was typed in before the link was made comes back.</summary>
    public static ScriptGraph Disconnect(ScriptGraph graph, string node, string socket, bool flow, bool output) => (flow, output) switch
    {
        (true, true) => Change(graph, node, n => n with { Flows = Without(n.Flows, socket) }),
        (false, false) => Change(graph, node, n => n.Inputs.TryGetValue(socket, out var had) ? n with { Inputs = Unlinked(n.Inputs, socket, had) } : n),
        _ => graph with { Nodes = [.. graph.Nodes.Select(n => KeepLinks(n, link => link.Node != node || link.Socket != socket, flow, !flow))] }
    };

    /// <summary>Types a value into an input. Null goes back to the node's own default.</summary>
    public static ScriptGraph SetValue(ScriptGraph graph, string node, string input, JsonElement? value) => Change(graph, node, n =>
    {
        var next = (n.Inputs.GetValueOrDefault(input) ?? new GraphInput()) with { Value = value };
        return n with { Inputs = next is { Value: null, Link: null } ? Without(n.Inputs, input) : With(n.Inputs, input, next) };
    });

    public static ScriptGraph SetOption(ScriptGraph graph, string node, string option, JsonElement value) =>
        Change(graph, node, n => n with { Config = With(n.Config, option, value) });

    public static ScriptGraph SetComment(ScriptGraph graph, string node, string? comment) =>
        Change(graph, node, n => n with { Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim() });

    /// <summary>Adds copies of the nodes with new ids. Links among them stay, and links to nodes that weren't copied go.</summary>
    public static ScriptGraph Paste(ScriptGraph graph, IReadOnlyList<GraphNode> nodes, Vector2 by, out HashSet<string> added)
    {
        var taken = graph.Nodes.Select(n => n.Id).ToHashSet();
        var ids = new Dictionary<string, string>();
        foreach (var node in nodes)
        {
            var id = FreeId(taken, node.Type);
            taken.Add(id);
            ids[node.Id] = id;
        }
        added = [.. ids.Values];
        return graph with
        {
            Nodes =
            [
                .. graph.Nodes,
                .. nodes.Select(n =>
                {
                    var kept = KeepLinks(n, link => ids.ContainsKey(link.Node));
                    return kept with
                    {
                        Id = ids[n.Id],
                        Position = Place(n.At() + by),
                        Flows = kept.Flows.ToDictionary(f => f.Key, f => f.Value with { Node = ids[f.Value.Node] }),
                        Inputs = kept.Inputs.ToDictionary(i => i.Key, i => i.Value.Link is { } link
                            ? i.Value with { Link = link with { Node = ids[link.Node] } }
                            : i.Value)
                    };
                })
            ]
        };
    }

    public static ScriptGraph AddVariable(ScriptGraph graph, out string name)
    {
        name = FreeId(graph.Variables.Select(v => v.Name).ToHashSet(), "value");
        return graph with
        {
            Variables = [.. graph.Variables, new GraphVariable { Name = name, Value = DefaultOf(GraphValueType.Float), Exposed = true }]
        };
    }

    /// <summary>Replaces a variable, or removes it when <paramref name="next" /> is null. The nodes that use it follow a new name.</summary>
    public static ScriptGraph SetVariable(ScriptGraph graph, string name, GraphVariable? next)
    {
        var changed = graph with
        {
            Variables = next is null
                ? [.. graph.Variables.Where(v => v.Name != name)]
                : [.. graph.Variables.Select(v => v.Name == name ? next : v)]
        };
        if (next is null || next.Name == name) return changed;
        return changed with
        {
            Nodes =
            [
                .. changed.Nodes.Select(n => n.Config.TryGetValue(VariableOption, out var used) && Shown(used) == name
                    ? n with { Config = With(n.Config, VariableOption, Text(next.Name)) }
                    : n)
            ]
        };
    }

    /// <summary>Puts the nodes in columns along their links, for a graph that was written without positions.</summary>
    public static ScriptGraph Arrange(ScriptGraph graph, Func<GraphNode, Vector2> size)
    {
        const float columnGap = 70f, rowGap = 30f;
        var after = graph.Nodes.ToDictionary(n => n.Id, _ => new List<string>());
        var inDegree = graph.Nodes.ToDictionary(n => n.Id, _ => 0);
        foreach (var node in graph.Nodes)
        {
            foreach (var flow in node.Flows.Values)
                if (after.ContainsKey(flow.Node))
                {
                    after[node.Id].Add(flow.Node);
                    inDegree[flow.Node]++;
                }
            foreach (var input in node.Inputs.Values)
                if (input.Link is { } link && after.TryGetValue(link.Node, out var list))
                {
                    list.Add(node.Id);
                    inDegree[node.Id]++;
                }
        }

        // Walk forward from entry nodes and leave out edges that loop back to an ancestor.
        var before = graph.Nodes.ToDictionary(n => n.Id, _ => new List<string>());
        var state = new Dictionary<string, byte>(graph.Nodes.Count); // 1 = visiting, 2 = done
        foreach (var node in graph.Nodes)
            if (inDegree[node.Id] == 0 && !state.ContainsKey(node.Id))
                Walk(node.Id);
        foreach (var node in graph.Nodes)
            if (!state.ContainsKey(node.Id))
                Walk(node.Id);

        var column = new Dictionary<string, int>(graph.Nodes.Count);
        var placed = new Dictionary<string, Vector2>(graph.Nodes.Count);
        var x = 0f;
        foreach (var group in graph.Nodes.GroupBy(n => Column(n.Id)).OrderBy(g => g.Key))
        {
            var (y, width) = (0f, 0f);
            foreach (var node in group)
            {
                var box = size(node);
                placed[node.Id] = new Vector2(x, y);
                y += box.Y + rowGap;
                width = MathF.Max(width, box.X);
            }
            x += width + columnGap;
        }
        return Each(graph, _ => true, n => n with { Position = Place(placed[n.Id]) });

        void Walk(string id)
        {
            state[id] = 1;
            foreach (var next in after[id])
            {
                if (state.TryGetValue(next, out var seen) && seen == 1) continue;
                before[next].Add(id);
                if (seen == 0) Walk(next);
            }
            state[id] = 2;
        }

        int Column(string id)
        {
            if (column.TryGetValue(id, out var known)) return known;
            var at = 0;
            foreach (var earlier in before[id]) at = Math.Max(at, Column(earlier) + 1);
            return column[id] = at;
        }
    }

    // ---------------------------------------------------------------- values

    public static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static JsonElement Text(string text) => JsonSerializer.SerializeToElement(text);

    /// <summary>A value as a field shows it: text without quotes, a vector as its numbers.</summary>
    public static string Shown(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => "",
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(Shown)),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText()
    };

    /// <summary>Reads what was typed into a field of the type. One number fills a whole vector.</summary>
    public static bool TryRead(GraphValueType type, string text, out JsonElement value)
    {
        value = default;
        text = text.Trim();
        switch (type)
        {
            case GraphValueType.String or GraphValueType.Object:
                value = Text(text);
                return true;
            case GraphValueType.Bool:
                if (!bool.TryParse(text, out var on)) return false;
                value = JsonSerializer.SerializeToElement(on);
                return true;
            case GraphValueType.Int:
                if (!int.TryParse(text, CultureInfo.InvariantCulture, out var whole)) return false;
                value = JsonSerializer.SerializeToElement(whole);
                return true;
        }

        var size = Size(type);
        var parts = text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != size && parts.Length != 1) return false;
        var numbers = new float[size];
        for (var i = 0; i < size; i++)
            if (!float.TryParse(parts[parts.Length == 1 ? 0 : i], CultureInfo.InvariantCulture, out numbers[i]) || !float.IsFinite(numbers[i]))
                return false;
        value = size == 1 ? JsonSerializer.SerializeToElement(numbers[0]) : JsonSerializer.SerializeToElement(numbers);
        return true;
    }

    public static JsonElement DefaultOf(GraphValueType type) => ParseJson(type switch
    {
        GraphValueType.Bool => "false",
        GraphValueType.Int or GraphValueType.Float => "0",
        GraphValueType.Float2 => "[0,0]",
        GraphValueType.Float3 => "[0,0,0]",
        GraphValueType.Float4 => "[0,0,0,0]",
        _ => "\"\""
    });

    private static int Size(GraphValueType type) => type switch
    {
        GraphValueType.Float2 => 2,
        GraphValueType.Float3 => 3,
        GraphValueType.Float4 => 4,
        _ => 1
    };

    // ---------------------------------------------------------------- copy

    /// <summary>The nodes as text for the clipboard: a graph of their own.</summary>
    public static string Copy(ScriptGraph graph, IReadOnlySet<string> ids) =>
        new ScriptGraph { Name = "Copied nodes", Nodes = [.. graph.Nodes.Where(n => ids.Contains(n.Id))] }.ToJson();

    public static bool TryReadCopy(string text, [NotNullWhen(true)] out IReadOnlyList<GraphNode>? nodes)
    {
        nodes = null;
        if (!text.StartsWith('{')) return false;
        try
        {
            nodes = ScriptGraph.Parse(text).Nodes;
            return nodes.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- pieces

    // Whole units keep the saved file readable.
    private static float[] Place(Vector2 position) => [MathF.Round(position.X), MathF.Round(position.Y)];

    private static ScriptGraph Change(ScriptGraph graph, string id, Func<GraphNode, GraphNode> change) => Each(graph, n => n == id, change);

    private static ScriptGraph Each(ScriptGraph graph, Func<string, bool> which, Func<GraphNode, GraphNode> change) =>
        graph with { Nodes = [.. graph.Nodes.Select(n => which(n.Id) ? change(n) : n)] };

    private static Dictionary<string, T> With<T>(Dictionary<string, T> from, string key, T value) => new(from) { [key] = value };

    private static Dictionary<string, T> Without<T>(Dictionary<string, T> from, string key)
    {
        var copy = new Dictionary<string, T>(from);
        copy.Remove(key);
        return copy;
    }

    private static Dictionary<string, GraphInput> Unlinked(Dictionary<string, GraphInput> inputs, string input, GraphInput had) =>
        had.Value is null ? Without(inputs, input) : With(inputs, input, had with { Link = null });

    private static GraphNode KeepLinks(GraphNode node, Func<GraphLink, bool> keep, bool flows = true, bool values = true)
    {
        if (flows && node.Flows.Values.Any(f => !keep(f)))
            node = node with { Flows = node.Flows.Where(f => keep(f.Value)).ToDictionary() };
        if (!values) return node;
        foreach (var (name, input) in node.Inputs)
            if (input.Link is { } link && !keep(link)) node = node with { Inputs = Unlinked(node.Inputs, name, input) };
        return node;
    }
}
