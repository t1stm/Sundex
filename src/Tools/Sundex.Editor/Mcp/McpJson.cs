using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using OpenTK.Mathematics;

namespace Sundex.Editor.Mcp;

/// <summary>How the MCP server reads and writes the level's records: camelCase, vectors as arrays, and patches merged into what's there.</summary>
internal static class McpJson
{
    public static readonly JsonSerializerOptions Options = Create(rounds: true);

    // For patches, which mustn't move what they don't change.
    private static readonly JsonSerializerOptions Exact = Create(rounds: false);

    private static JsonSerializerOptions Create(bool rounds) => new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            // What a record works out from its fields can't be set. Anonymous types, which results are made of, have nothing else.
            Modifiers =
            {
                info =>
                {
                    if (info.Kind != JsonTypeInfoKind.Object || info.Type.IsDefined(typeof(CompilerGeneratedAttribute), false)) return;
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                        if (info.Properties[i].Set is null && info.Properties[i].AttributeProvider is PropertyInfo { CanWrite: false }) info.Properties.RemoveAt(i);
                }
            }
        },
        Converters =
        {
            new JsonStringEnumConverter(),
            new VectorConverter<Vector2>(rounds, 2, v => new Vector2(v[0], v[1]), v => [v.X, v.Y]),
            new VectorConverter<Vector3>(rounds, 3, v => new Vector3(v[0], v[1], v[2]), v => [v.X, v.Y, v.Z]),
            new VectorConverter<Vector4>(rounds, 4, v => new Vector4(v[0], v[1], v[2], v[3]), v => [v.X, v.Y, v.Z, v.W]),
            new VectorConverter<Vector2i>(rounds, 2, v => new Vector2i((int)v[0], (int)v[1]), v => [v.X, v.Y])
        }
    };

    public static string Write(object value) => JsonSerializer.Serialize(value, value.GetType(), Options);

    public static JsonObject ToNode(object value) => JsonSerializer.SerializeToNode(value, value.GetType(), Options)!.AsObject();

    /// <summary>
    ///     What <paramref name="current" /> becomes with the fields of <paramref name="patch" />. Objects merge field by
    ///     field, and null takes a field out. Arrays are replaced.
    /// </summary>
    public static object Patched(object current, Type type, JsonObject patch)
    {
        var node = JsonSerializer.SerializeToNode(current, type, Exact)!.AsObject();
        Merge(node, patch);
        try
        {
            return node.Deserialize(type, Exact)!;
        }
        catch (JsonException ex)
        {
            // The names of an enum's values help more than all fields.
            var wrong = type.GetProperties().FirstOrDefault(p => $"$.{p.Name}".Equals(ex.Path, StringComparison.OrdinalIgnoreCase))?.PropertyType;
            if (wrong is not null && (Nullable.GetUnderlyingType(wrong) ?? wrong) is { IsEnum: true } values)
                throw new ArgumentException($"'{ex.Path![2..]}' is one of {string.Join(", ", Enum.GetNames(values))}.");
            throw new ArgumentException($"{ex.Message} Fields of {type.Name}: {string.Join(", ", FieldsOf(type))}.");
        }
    }

    public static IEnumerable<string> FieldsOf(Type type) =>
        Schema(type)["properties"] is JsonObject properties ? properties.Select(p => p.Key) : [];

    public static JsonObject Schema(Type type) => JsonSchemaExporter.GetJsonSchemaAsNode(Options, type, new JsonSchemaExporterOptions
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = (context, node) =>
        {
            var length = context.TypeInfo.Type switch
            {
                var t when t == typeof(Vector2) || t == typeof(Vector2i) => 2,
                var t when t == typeof(Vector3) => 3,
                var t when t == typeof(Vector4) => 4,
                _ => 0
            };
            return length == 0 ? node : new JsonObject
            {
                ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = length, ["maxItems"] = length
            };
        }
    }).AsObject();

    private static void Merge(JsonObject into, JsonObject patch)
    {
        foreach (var (name, value) in patch)
        {
            var key = into.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Key ?? name;
            if (value is null) into.Remove(key);
            else if (value is JsonObject inner && into[key] is JsonObject there) Merge(there, inner);
            else into[key] = value.DeepClone();
        }
    }

    private sealed class VectorConverter<T>(bool rounds, int length, Func<float[], T> make, Func<T, float[]> parts) : JsonConverter<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var values = reader.TokenType == JsonTokenType.StartArray ? JsonSerializer.Deserialize<float[]>(ref reader, options) : null;
            return values?.Length == length ? make(values) : throw new JsonException($"Expected an array of {length} numbers.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var part in parts(value)) writer.WriteNumberValue(rounds ? MathF.Round(part, 4) : part);
            writer.WriteEndArray();
        }
    }
}
