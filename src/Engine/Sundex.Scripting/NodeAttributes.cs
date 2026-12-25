namespace Sundex.Scripting;

/// <summary>
///     Makes a static method a node. Its parameters are the input sockets, and its return value and <c>out</c>
///     parameters the output sockets. They can be <c>bool</c>, <c>int</c>, <c>float</c>, <c>Vector2</c>, <c>Vector3</c>,
///     <c>Vector4</c>, <c>string</c> and <c>Guid</c>, which is a level object. A <see cref="NodeContext" /> parameter
///     gives the object the graph is on.
///     A method that returns <c>IEnumerator&lt;float&gt;</c> goes on over time: each number it yields is how many seconds
///     to wait, 0 being until the next frame.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SundexNodeAttribute(string type) : Attribute
{
    /// <summary>The name graphs save, such as <c>forest/warmth</c>. Its first part is the category unless one is set.</summary>
    public string Type { get; } = type;

    public string? DisplayName { get; set; }
    public string? Category { get; set; }
    public string Description { get; set; } = "";

    /// <summary>Whether the node only works out values. It then has no flow sockets and runs whenever its outputs are read.</summary>
    public bool Pure { get; set; }

    /// <summary>The flow inputs, when there's more than "in". <see cref="NodeContext.FlowInput" /> is the one that was used.</summary>
    public string[]? FlowInputs { get; set; }

    /// <summary>
    ///     The flow outputs, in place of "out". A method that returns <c>int</c> then returns the index of the one to go on
    ///     with, or -1, and any other uses <see cref="NodeContext.Run" />.
    /// </summary>
    public string[]? Flows { get; set; }
}

/// <summary>Describes a socket. On the return value, use <c>[return: Socket]</c>.</summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.ReturnValue)]
public sealed class SocketAttribute(string description = "") : Attribute
{
    public string Description { get; } = description;
    public string? Name { get; set; }

    /// <summary>The start value as JSON, for types whose parameters can't have a default in C#.</summary>
    public string? Default { get; set; }

    public string[]? Choices { get; set; }
}

/// <summary>Makes a parameter a choice on the node instead of a socket. It can be <c>string</c>, <c>int</c>, <c>float</c> or <c>bool</c>.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class NodeChoiceAttribute(string description = "") : Attribute
{
    public string Description { get; } = description;
    public string[]? Choices { get; set; }
}

/// <summary>Adds an output socket that the method sets with <see cref="NodeContext.Out" />, after those of its signature.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class NodeOutputAttribute(string name, GraphValueType type, string description = "") : Attribute
{
    public string Name { get; } = name;
    public GraphValueType Type { get; } = type;
    public string Description { get; } = description;
}

/// <summary>Adds an option that isn't a parameter, such as the type of a node's <see cref="GraphValue" /> sockets.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class NodeOptionAttribute(string name, string defaultJson, string description = "") : Attribute
{
    public string Name { get; } = name;
    public string DefaultJson { get; } = defaultJson;
    public string Description { get; } = description;
    public string[]? Choices { get; set; }
}

/// <summary>Points at an assembly's generated <see cref="INodeProvider" />.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SundexNodeProviderAttribute(Type providerType) : Attribute
{
    public Type ProviderType { get; } = providerType;
}
