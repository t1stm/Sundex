using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Sundex.Scripting;

/// <summary>The types of values that travel between nodes.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GraphValueType>))]
public enum GraphValueType : byte
{
    Bool,
    Int,
    Float,
    Float2,
    Float3,
    Float4,
    String,

    /// <summary>A level object or volume by its id. Empty is the object that the graph is on.</summary>
    Object
}

/// <summary>The end of a connection: a socket of a node.</summary>
public sealed record GraphLink(string Node, string Socket);

/// <summary>What an input value socket gets: a value typed in, or the output of another node.</summary>
public sealed record GraphInput
{
    public JsonElement? Value { get; init; }
    public GraphLink? Link { get; init; }
}

// Properties with a start value have a setter, since the JSON generator sets every init property and gives those that a file
// leaves out null.

/// <summary>A variable that each object running the graph has a copy of.</summary>
public sealed record GraphVariable
{
    public required string Name { get; init; }
    public GraphValueType Type { get; set; } = GraphValueType.Float;
    public JsonElement? Value { get; init; }

    /// <summary>Whether objects can start with a value of their own.</summary>
    public bool Exposed { get; set; }
}

/// <summary>A node placed in a graph. <see cref="Type" /> names its <see cref="NodeDefinition" />.</summary>
public sealed record GraphNode
{
    public required string Id { get; init; }
    public required string Type { get; init; }

    /// <summary>Choices that aren't sockets, such as the variable that a variable/get reads.</summary>
    public Dictionary<string, JsonElement> Config { get; set; } = [];

    public Dictionary<string, GraphInput> Inputs { get; set; } = [];

    /// <summary>Where each output flow socket leads. One flow leads to one node.</summary>
    public Dictionary<string, GraphLink> Flows { get; set; } = [];

    public float[] Position { get; set; } = [0f, 0f];
    public string? Comment { get; init; }
}

/// <summary>A node graph, saved as a <c>.snx.graph</c> file. Many objects can run the same one.</summary>
public sealed record ScriptGraph
{
    public const string FileExtension = ".snx.graph";
    public const string DirectoryName = "Graphs";
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Name { get; set; } = "Graph";
    public string Description { get; set; } = "";
    public List<GraphVariable> Variables { get; set; } = [];
    public List<GraphNode> Nodes { get; set; } = [];

    public static ScriptGraph Parse(string json) =>
        JsonSerializer.Deserialize(json, ScriptGraphJson.Default.ScriptGraph) ?? throw new JsonException("The graph is empty.");

    public string ToJson() => JsonSerializer.Serialize(this, ScriptGraphJson.Default.ScriptGraph);
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScriptGraph))]
[JsonSerializable(typeof(float[]))]
[JsonSerializable(typeof(JsonObject))]
internal sealed partial class ScriptGraphJson : JsonSerializerContext
{
    /// <summary>A value written as JSON.</summary>
    public static JsonElement Element(string json) => JsonSerializer.Deserialize(json, Default.JsonElement);
}
