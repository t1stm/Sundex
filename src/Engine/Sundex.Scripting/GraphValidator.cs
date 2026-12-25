namespace Sundex.Scripting;

/// <summary>Something wrong with a graph.</summary>
/// <param name="NodeId">The node it's on, or null for the whole graph.</param>
/// <param name="Socket">The socket or option, or null for the whole node.</param>
/// <param name="IsError">Whether it keeps the graph from running.</param>
public sealed record GraphProblem(string? NodeId, string? Socket, string Message, bool IsError = true);

/// <summary>Checks that a graph can run.</summary>
public static class GraphValidator
{
    public static List<GraphProblem> Validate(ScriptGraph graph, NodeRegistry registry)
    {
        var problems = new List<GraphProblem>();
        if (graph.Version > ScriptGraph.CurrentVersion)
            problems.Add(new GraphProblem(null, null, $"The graph is version {graph.Version}, and this version of Sundex reads up to {ScriptGraph.CurrentVersion}."));

        var variables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variable in graph.Variables)
        {
            if (string.IsNullOrWhiteSpace(variable.Name)) problems.Add(new GraphProblem(null, null, "A variable has no name."));
            else if (!variables.Add(variable.Name)) problems.Add(new GraphProblem(null, null, $"There are two variables named '{variable.Name}'."));
            if (variable.Value is { } value && !GraphValue.TryRead(value, variable.Type, out _))
                problems.Add(new GraphProblem(null, null, $"The value of variable '{variable.Name}' isn't {Describe(variable.Type)}."));
        }

        var nodes = new Dictionary<string, (GraphNode Node, NodeDefinition? Definition)>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
            if (!nodes.TryAdd(node.Id, (node, registry.Resolve(graph, node))))
                problems.Add(new GraphProblem(node.Id, null, $"There are two nodes with the ID '{node.Id}'."));

        foreach (var (node, definition) in nodes.Values)
        {
            if (definition is null)
            {
                problems.Add(new GraphProblem(node.Id, null, $"There's no node type '{node.Type}'. Is its game assembly loaded?"));
                continue;
            }
            CheckOptions(node, definition);
            foreach (var (name, input) in node.Inputs) CheckInput(node, definition, name, input);
            foreach (var (name, link) in node.Flows) CheckFlow(node, definition, name, link);
        }
        CheckCycles();
        return problems;

        void CheckOptions(GraphNode node, NodeDefinition definition)
        {
            foreach (var (name, json) in node.Config)
            {
                if (definition.Options.FirstOrDefault(o => o.Name == name) is not { } option)
                    problems.Add(new GraphProblem(node.Id, name, $"{definition.DisplayName} has no option '{name}'.", IsError: false));
                else if (option.Choices is { } choices && !choices.Contains(json.ToString()))
                    problems.Add(new GraphProblem(node.Id, name, $"Option '{name}' is '{json}'. It can be {string.Join(", ", choices)}."));
            }

            string Text(string option) => NodeRegistry.OptionOf(definition, node, option, GraphValueType.String).String;
            switch (node.Type)
            {
                case "variable/get" or "variable/set" when !variables.Contains(Text("variable")):
                    problems.Add(new GraphProblem(node.Id, "variable", Text("variable") is { Length: > 0 } name
                        ? $"The graph has no variable '{name}'."
                        : "Pick a variable."));
                    break;
                case "component/get" or "component/set" when registry.Components.GetSchema(Text("component")) is null:
                    problems.Add(new GraphProblem(node.Id, "component", Text("component") is { Length: > 0 } component
                        ? $"There's no component '{component}'. Is its game assembly loaded?"
                        : "Pick a component."));
                    break;
                case "component/get" or "component/set" when registry.FindField(Text("component"), Text("field")) is null:
                    problems.Add(new GraphProblem(node.Id, "field", Text("field") is { Length: > 0 } field
                        ? $"Component '{Text("component")}' has no field '{field}' that a node can read."
                        : "Pick a field."));
                    break;
                case "event/custom" or "event/send" when Text("name").Length == 0:
                    problems.Add(new GraphProblem(node.Id, "name", "The event has no name."));
                    break;
                case "flow/switchInt" when Text("cases").Split(',').Any(c => !int.TryParse(c, out _)):
                    problems.Add(new GraphProblem(node.Id, "cases", "The cases are whole numbers with commas between them, such as 0,1,2."));
                    break;
            }
        }

        void CheckInput(GraphNode node, NodeDefinition definition, string name, GraphInput input)
        {
            if (definition.Inputs.FirstOrDefault(s => s.Name == name) is not { } socket)
            {
                problems.Add(new GraphProblem(node.Id, name, $"{definition.DisplayName} has no input '{name}'."));
                return;
            }
            if (input.Link is not { } link)
            {
                if (input.Value is { } value && !GraphValue.TryRead(value, socket.Type, out _))
                    problems.Add(new GraphProblem(node.Id, name, $"The value of '{name}' isn't {Describe(socket.Type)}."));
                return;
            }
            if (!nodes.TryGetValue(link.Node, out var source))
                problems.Add(new GraphProblem(node.Id, name, $"'{name}' comes from node '{link.Node}', which isn't in the graph."));
            else if (source.Definition is { } from)
            {
                if (from.Outputs.FirstOrDefault(s => s.Name == link.Socket) is not { } output)
                    problems.Add(new GraphProblem(node.Id, name, $"'{name}' comes from output '{link.Socket}', which {from.DisplayName} doesn't have."));
                else if (!NodeRegistry.CanConvert(output.Type, socket.Type))
                    problems.Add(new GraphProblem(node.Id, name, $"'{name}' is {Describe(socket.Type)}, but '{link.Socket}' of {from.DisplayName} is {Describe(output.Type)}."));
            }
        }

        void CheckFlow(GraphNode node, NodeDefinition definition, string name, GraphLink link)
        {
            if (!definition.FlowOutputs.Contains(name))
                problems.Add(new GraphProblem(node.Id, name, $"{definition.DisplayName} has no flow output '{name}'."));
            else if (!nodes.TryGetValue(link.Node, out var target))
                problems.Add(new GraphProblem(node.Id, name, $"'{name}' leads to node '{link.Node}', which isn't in the graph."));
            else if (target.Definition is { } to && !to.FlowInputs.Contains(link.Socket))
                problems.Add(new GraphProblem(node.Id, name, to.Kind == NodeKind.Pure
                    ? $"'{name}' leads to {to.DisplayName}, which only gives values. Connect its outputs instead."
                    : $"'{name}' leads to flow input '{link.Socket}', which {to.DisplayName} doesn't have."));
        }

        // Pure nodes run when they're read, so one that reads itself would never finish.
        void CheckCycles()
        {
            var state = new Dictionary<string, bool>(StringComparer.Ordinal); // False while it's being looked at.
            foreach (var id in nodes.Keys) Visit(id);

            bool Visit(string id)
            {
                if (!nodes.TryGetValue(id, out var at) || at.Definition is not { Kind: NodeKind.Pure }) return true;
                if (state.TryGetValue(id, out var done)) return done;
                state[id] = false;
                foreach (var (name, input) in at.Node.Inputs)
                    if (input.Link is { } link && !Visit(link.Node))
                        problems.Add(new GraphProblem(id, name, $"'{name}' depends on this node itself, through node '{link.Node}'."));
                return state[id] = true;
            }
        }
    }

    internal static string Describe(GraphValueType type) => type switch
    {
        GraphValueType.Bool => "true or false",
        GraphValueType.Int => "a whole number",
        GraphValueType.Float => "a number",
        GraphValueType.Float2 => "2 numbers",
        GraphValueType.Float3 => "3 numbers",
        GraphValueType.Float4 => "4 numbers",
        GraphValueType.String => "text",
        _ => "an object"
    };
}
