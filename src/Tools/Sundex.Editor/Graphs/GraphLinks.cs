using System.Diagnostics.CodeAnalysis;
using Sundex.Scripting;

namespace Sundex.Editor.Graphs;

/// <summary>What can be linked to what.</summary>
internal static class GraphLinks
{
    private const string TypeOption = "type";

    /// <summary>
    ///     Links two sockets given in either order. A node that takes values of a chosen type, such as math/add, changes to
    ///     the type of its first link.
    /// </summary>
    public static bool TryLink(NodeRegistry registry, ScriptGraph graph, LinkEnd a, LinkEnd b, [NotNullWhen(true)] out ScriptGraph? linked)
    {
        linked = null;
        if (a.Output == b.Output || a.Flow != b.Flow || a.Node == b.Node) return false;
        var (from, to) = a.Output ? (a, b) : (b, a);
        if (from.Flow || NodeRegistry.CanConvert(from.Type, to.Type))
        {
            linked = GraphEdits.Connect(graph, from.Node, from.Socket, to.Node, to.Socket, from.Flow);
            return true;
        }
        var fitted = Retype(registry, graph, to, from.Type) ?? Retype(registry, graph, from, to.Type);
        if (fitted is null) return false;
        linked = GraphEdits.Connect(fitted, from.Node, from.Socket, to.Node, to.Socket, false);
        return true;
    }

    public static string WhyNot(LinkEnd from, LinkEnd to)
    {
        if (from.Node == to.Node) return "A node can't be linked to itself";
        if (from.Flow != to.Flow) return "A flow links to a flow, and a value to a value";
        if (from.Output == to.Output) return from.Output ? "Both of these are outputs" : "Both of these are inputs";
        var (source, target) = from.Output ? (from, to) : (to, from);
        return $"A {Name(source.Type)} can't become a {Name(target.Type)}";
    }

    /// <summary>The first socket of a new node that the link fits, once the node is added.</summary>
    public static bool TryLinkNew(NodeRegistry registry, ScriptGraph graph, LinkEnd from, string added, [NotNullWhen(true)] out ScriptGraph? linked)
    {
        linked = null;
        if (graph.FindNode(added) is not { } node || registry.Resolve(graph, node) is not { } definition) return false;
        if (from.Flow)
        {
            foreach (var flow in from.Output ? definition.FlowInputs : definition.FlowOutputs)
                if (TryLink(registry, graph, from, new LinkEnd(added, flow, true, !from.Output, default), out linked)) return true;
            return false;
        }
        // A socket of the very same type before one that converts.
        var sockets = from.Output ? definition.Inputs : definition.Outputs;
        foreach (var socket in sockets.OrderBy(s => s.Type == from.Type ? 0 : 1))
            if (TryLink(registry, graph, from, new LinkEnd(added, socket.Name, false, !from.Output, socket.Type), out linked)) return true;
        return false;
    }

    // Only while nothing is linked to the node's sockets of that type, or the links they have would break.
    private static ScriptGraph? Retype(NodeRegistry registry, ScriptGraph graph, LinkEnd end, GraphValueType type)
    {
        if (graph.FindNode(end.Node) is not { } node || registry.Resolve(graph, node) is not { } definition ||
            definition.Options.All(o => o.Name != TypeOption) || Find(definition)?.Generic != true) return null;
        foreach (var input in definition.Inputs)
            if (input.Generic && node.Inputs.GetValueOrDefault(input.Name)?.Link is not null) return null;
        foreach (var other in graph.Nodes)
            foreach (var input in other.Inputs.Values)
                if (input.Link is { } link && link.Node == end.Node && definition.Outputs.Any(o => o.Name == link.Socket && o.Generic)) return null;

        var retyped = GraphEdits.SetOption(graph, end.Node, TypeOption, GraphEdits.Text(Name(type)));
        // Values typed in for the old type wouldn't read as the new one.
        foreach (var input in definition.Inputs)
            if (input.Generic) retyped = GraphEdits.SetValue(retyped, end.Node, input.Name, null);
        return registry.Resolve(retyped, retyped.FindNode(end.Node)!) is { } next && Find(next)?.Type == type ? retyped : null;

        ValueSocket? Find(NodeDefinition of) => (end.Output ? of.Outputs : of.Inputs).FirstOrDefault(s => s.Name == end.Socket);
    }

    /// <summary>The type's name as graphs write it.</summary>
    public static string Name(GraphValueType type) => type.ToString().ToLowerInvariant();
}
