namespace Sundex.Scripting;

/// <summary>A graph made ready to run: its nodes in an array, with links as indices into it. Every object that runs the graph shares it.</summary>
internal sealed class GraphProgram
{
    /// <summary>Where an input comes from: an output of a node, or the value typed in when <see cref="Node" /> is -1.</summary>
    public readonly record struct Source(int Node, int Output, GraphValueType Type);

    /// <summary>Where a flow leads; <see cref="Node" /> is -1 when nowhere.</summary>
    public readonly record struct Target(int Node, int FlowInput);

    public readonly record struct Node(string Id, NodeRegistration Code, NodeDefinition Definition, GraphValue[] Options,
        int FirstInput, Source[] Inputs, int FirstOutput, GraphValueType[] Outputs, Target[] Flows);

    public readonly record struct Variable(string Name, GraphValueType Type, GraphValue Value, bool Exposed);

    public readonly Node[] Nodes;
    public readonly Variable[] Variables;

    /// <summary>The typed-in value of every input, which a linked one has none of.</summary>
    public readonly GraphValue[] Inputs;

    public readonly GraphValue[] Outputs;

    /// <summary>Compiles a graph that <see cref="GraphValidator" /> has no errors for.</summary>
    public GraphProgram(ScriptGraph graph, NodeRegistry registry)
    {
        Variables = [.. graph.Variables.Select(v => new Variable(v.Name, v.Type,
            v.Value is { } json && GraphValue.TryRead(json, v.Type, out var value) ? value : GraphValue.Zero(v.Type), v.Exposed))];

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var definitions = new NodeDefinition[graph.Nodes.Count];
        for (var i = 0; i < definitions.Length; i++)
        {
            index[graph.Nodes[i].Id] = i;
            definitions[i] = registry.Resolve(graph, graph.Nodes[i])!;
        }

        Nodes = new Node[definitions.Length];
        var inputs = new List<GraphValue>();
        var outputs = new List<GraphValue>();
        for (var i = 0; i < Nodes.Length; i++)
        {
            var (node, definition) = (graph.Nodes[i], definitions[i]);
            var (firstInput, firstOutput) = (inputs.Count, outputs.Count);
            var sources = new Source[definition.Inputs.Count];
            for (var s = 0; s < sources.Length; s++)
            {
                var socket = definition.Inputs[s];
                var input = node.Inputs.GetValueOrDefault(socket.Name);
                var from = -1;
                var output = 0;
                if (input?.Link is { } link)
                {
                    from = index[link.Node];
                    output = IndexOf(definitions[from].Outputs, link.Socket);
                }
                sources[s] = new Source(from, output, socket.Type);
                inputs.Add(StartValue(input, socket));
            }
            foreach (var socket in definition.Outputs) outputs.Add(GraphValue.Zero(socket.Type));

            var flows = new Target[definition.FlowOutputs.Count];
            for (var f = 0; f < flows.Length; f++)
                flows[f] = node.Flows.TryGetValue(definition.FlowOutputs[f], out var target)
                    ? new Target(index[target.Node], IndexOf(definitions[index[target.Node]].FlowInputs, target.Socket))
                    : new Target(-1, 0);

            Nodes[i] = new Node(node.Id, registry.FindRegistration(node.Type)!, definition,
                [.. definition.Options.Select(o => NodeRegistry.OptionOf(definition, node, o))],
                firstInput, sources, firstOutput, [.. definition.Outputs.Select(o => o.Type)], flows);
        }
        Inputs = [.. inputs];
        Outputs = [.. outputs];
    }

    public int IndexOfVariable(string name)
    {
        for (var i = 0; i < Variables.Length; i++)
            if (Variables[i].Name == name)
                return i;
        throw new InvalidOperationException($"The graph has no variable '{name}'.");
    }

    private static GraphValue StartValue(GraphInput? input, ValueSocket socket)
    {
        if (input?.Value is { } typed && GraphValue.TryRead(typed, socket.Type, out var value)) return value;
        return socket.DefaultJson is { } json && GraphValue.TryRead(ScriptGraphJson.Element(json), socket.Type, out value)
            ? value
            : GraphValue.Zero(socket.Type);
    }

    private static int IndexOf(IReadOnlyList<ValueSocket> sockets, string name)
    {
        for (var i = 0; i < sockets.Count; i++)
            if (sockets[i].Name == name)
                return i;
        return 0;
    }

    private static int IndexOf(IReadOnlyList<string> sockets, string name)
    {
        for (var i = 0; i < sockets.Count; i++)
            if (sockets[i] == name)
                return i;
        return 0;
    }
}
