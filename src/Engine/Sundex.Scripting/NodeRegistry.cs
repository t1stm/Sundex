using System.Reflection;
using System.Text.Json;
using Sundex.ECS;

namespace Sundex.Scripting;

/// <summary>The types of nodes graphs can use: the built-in ones and those of game assemblies.</summary>
public sealed class NodeRegistry
{
    private const int MaxFlows = 16;

    private readonly Dictionary<string, NodeRegistration> _byType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _sources = new(StringComparer.Ordinal);
    private NodeDefinition[]? _sorted;

    /// <param name="components">The components that component/get and component/set know the fields of.</param>
    public NodeRegistry(ComponentRegistry? components = null)
    {
        if (components is null)
        {
            components = new ComponentRegistry();
            components.RegisterBuiltIns();
        }
        Components = components;
        foreach (var definition in EventNodes.Definitions) _byType[definition.Type] = new NodeRegistration(definition, null);
        RegisterAssembly(typeof(NodeRegistry).Assembly, "built-in");
    }

    public ComponentRegistry Components { get; }

    /// <summary>Raised when nodes come or go, as a game assembly is loaded, reloaded or unloaded.</summary>
    public event Action? Changed;

    /// <summary>Every type of node, by category and then name.</summary>
    public IReadOnlyList<NodeDefinition> Definitions =>
        _sorted ??= [.. _byType.Values.Select(r => r.Definition).OrderBy(d => d.Category, StringComparer.Ordinal).ThenBy(d => d.DisplayName, StringComparer.Ordinal)];

    public NodeDefinition? Find(string type) => _byType.GetValueOrDefault(type)?.Definition;

    internal NodeRegistration? FindRegistration(string type) => _byType.GetValueOrDefault(type);

    /// <summary>Adds the nodes of the game assemblies <paramref name="host" /> loads, and removes them as it unloads them.</summary>
    public void Attach(ComponentPluginHost host)
    {
        host.AssemblyLoaded += (assembly, source) => RegisterAssembly(assembly, source);
        host.AssemblyUnloading += Unregister;
    }

    /// <summary>Adds the nodes the generator found in <paramref name="assembly" />, and returns how many there are.</summary>
    public int RegisterAssembly(Assembly assembly, string? source = null)
    {
        source ??= assembly.FullName ?? "";
        var count = 0;
        foreach (var attribute in assembly.GetCustomAttributes<SundexNodeProviderAttribute>())
        {
            if (Activator.CreateInstance(attribute.ProviderType) is not INodeProvider provider) continue;
            if (!_sources.TryGetValue(source, out var types)) _sources[source] = types = [];
            foreach (var node in provider.GetNodes())
            {
                if (!_byType.TryAdd(node.Definition.Type, node)) continue;
                types.Add(node.Definition.Type);
                count++;
            }
        }
        if (count > 0) NotifyChanged();
        return count;
    }

    private void Unregister(string source)
    {
        if (!_sources.Remove(source, out var types) || types.Count == 0) return;
        foreach (var type in types) _byType.Remove(type);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        _sorted = null;
        Changed?.Invoke();
    }

    /// <summary>Whether an output of type <paramref name="from" /> may lead to an input of type <paramref name="to" />.</summary>
    public static bool CanConvert(GraphValueType from, GraphValueType to) =>
        from == to || to == GraphValueType.String
                   || from is GraphValueType.Bool or GraphValueType.Int or GraphValueType.Float && to is GraphValueType.Int or GraphValueType.Float
                   || from is GraphValueType.Int && to is GraphValueType.Bool;

    /// <summary>
    ///     The definition of <paramref name="node" /> as it is in <paramref name="graph" />, with the sockets and types that its
    ///     options give it. Null when there's no such type of node.
    /// </summary>
    public NodeDefinition? Resolve(ScriptGraph graph, GraphNode node)
    {
        if (Find(node.Type) is not { } definition) return null;
        switch (node.Type)
        {
            case "flow/sequence":
                var count = Math.Clamp(OptionOf(definition, node, "outputs", GraphValueType.Int).Int, 1, MaxFlows);
                return definition with { FlowOutputs = [.. Enumerable.Range(1, count).Select(i => i.ToString())] };
            case "flow/switchInt":
                return definition with { FlowOutputs = [.. FlowNodes.Cases(OptionOf(definition, node, "cases", GraphValueType.String).String), "default"] };
            case "component/get" or "component/set":
                return FindField(OptionOf(definition, node, "component", GraphValueType.String).String,
                    OptionOf(definition, node, "field", GraphValueType.String).String) is { } field
                    ? WithType(definition, ValueTypeOf(field))
                    : definition;
            case "variable/get" or "variable/set":
                var name = OptionOf(definition, node, "variable", GraphValueType.String).String;
                return graph.Variables.Find(v => v.Name == name) is { } variable ? WithType(definition, variable.Type) : definition;
        }

        foreach (var option in definition.Options)
            if (option.Name == "type")
                return TryParseType(OptionOf(definition, node, "type", GraphValueType.String).String, out var type) ? WithType(definition, type) : definition;
        return definition;
    }

    /// <summary>The value <paramref name="node" /> has for an option, or the option's own when it has none.</summary>
    internal static GraphValue OptionOf(NodeDefinition definition, GraphNode node, string name, GraphValueType type)
    {
        foreach (var option in definition.Options)
            if (option.Name == name)
                return OptionOf(definition, node, option).As(type);
        return GraphValue.Zero(type);
    }

    /// <summary>The value of an option, of the type its start value has.</summary>
    internal static GraphValue OptionOf(NodeDefinition definition, GraphNode node, NodeOption option)
    {
        var start = ScriptGraphJson.Element(option.DefaultJson);
        var type = start.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => GraphValueType.Bool,
            JsonValueKind.Number => GraphValueType.Float,
            _ => GraphValueType.String
        };
        if (node.Config.TryGetValue(option.Name, out var json) && GraphValue.TryRead(json, type, out var value)) return value;
        return GraphValue.TryRead(start, type, out value) ? value : GraphValue.Zero(type);
    }

    public static bool TryParseType(string text, out GraphValueType type) => Enum.TryParse(text, ignoreCase: true, out type) && Enum.IsDefined(type);

    /// <summary>The field at <paramref name="path" />, with dots into nested ones, by its name in JSON or in C#.</summary>
    internal ComponentFieldSchema? FindField(string component, string path)
    {
        var fields = Components.GetSchema(component)?.Fields;
        ComponentFieldSchema? found = null;
        foreach (var part in path.Split('.'))
        {
            found = fields?.FirstOrDefault(f => f.JsonName == part || f.Name == part);
            fields = found?.NestedFields;
        }
        return found is { Kind: ComponentFieldKind.Struct } ? null : found;
    }

    private static GraphValueType ValueTypeOf(ComponentFieldSchema field) => field.Kind switch
    {
        ComponentFieldKind.Bool => GraphValueType.Bool,
        ComponentFieldKind.Int => GraphValueType.Int,
        ComponentFieldKind.Float or ComponentFieldKind.Double => GraphValueType.Float,
        ComponentFieldKind.Vector2 => GraphValueType.Float2,
        ComponentFieldKind.Vector3 => GraphValueType.Float3,
        ComponentFieldKind.Vector4 => GraphValueType.Float4,
        _ => GraphValueType.String
    };

    private static NodeDefinition WithType(NodeDefinition definition, GraphValueType type)
    {
        return definition with { Inputs = Typed(definition.Inputs), Outputs = Typed(definition.Outputs) };

        // The start value was written for a number.
        IReadOnlyList<ValueSocket> Typed(IReadOnlyList<ValueSocket> sockets) =>
            [.. sockets.Select(s => !s.Generic ? s : s with { Type = type, DefaultJson = type == s.Type ? s.DefaultJson : null })];
    }
}
