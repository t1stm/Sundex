namespace Sundex.Scripting;

public enum NodeKind : byte
{
    /// <summary>Starts a flow when something happens.</summary>
    Event,

    /// <summary>Runs when a flow reaches it.</summary>
    Action,

    /// <summary>Works out its outputs whenever another node reads them, and has no flow sockets.</summary>
    Pure
}

/// <param name="Generic">
///     Whether an option of the node or a variable sets the type. <see cref="NodeRegistry.Resolve" /> gives the type it has
///     on a node of a graph.
/// </param>
/// <param name="Choices">The values it makes sense to type in, or null when there's no fixed set.</param>
public sealed record ValueSocket(string Name, GraphValueType Type, string? DefaultJson = null, string Description = "",
    bool Generic = false, IReadOnlyList<string>? Choices = null);

/// <summary>A choice that is made on the node and not through a socket.</summary>
/// <param name="Choices">The values to pick from, or null for free text.</param>
public sealed record NodeOption(string Name, string DefaultJson, IReadOnlyList<string>? Choices = null, string Description = "");

/// <summary>What the editor and agents need to know about a type of node: its sockets, options and purpose.</summary>
public sealed record NodeDefinition(
    string Type,
    string DisplayName,
    string Category,
    NodeKind Kind,
    string Description,
    IReadOnlyList<string> FlowInputs,
    IReadOnlyList<string> FlowOutputs,
    IReadOnlyList<ValueSocket> Inputs,
    IReadOnlyList<ValueSocket> Outputs,
    IReadOnlyList<NodeOption> Options);

/// <summary>A type of node and the code that runs it. The generator writes these for methods with <see cref="SundexNodeAttribute" />.</summary>
/// <param name="Invoke">Runs the node and returns the index of the flow output to go on with, or -1.</param>
/// <param name="Begin">Starts a node that goes on over time, in place of <paramref name="Invoke" />.</param>
public sealed record NodeRegistration(
    NodeDefinition Definition,
    Func<NodeContext, int>? Invoke,
    Func<NodeContext, IEnumerator<float>>? Begin = null);

/// <summary>Implemented by the generated list of an assembly's nodes.</summary>
public interface INodeProvider
{
    IReadOnlyList<NodeRegistration> GetNodes();
}
