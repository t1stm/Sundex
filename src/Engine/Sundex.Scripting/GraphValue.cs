using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenTK.Mathematics;

namespace Sundex.Scripting;

/// <summary>A value that travels between nodes. Reading it as another type converts it where that makes sense.</summary>
[StructLayout(LayoutKind.Explicit)]
public readonly struct GraphValue : IEquatable<GraphValue>
{
    // The number types and the ID share the first 16 bytes; the type says which it is.
    [FieldOffset(0)] private readonly Vector4 _vector;
    [FieldOffset(0)] private readonly int _int;
    [FieldOffset(0)] private readonly Guid _id;
    [FieldOffset(16)] private readonly string? _text;
    [FieldOffset(24)] public readonly GraphValueType Type;

    private GraphValue(GraphValueType type, Vector4 vector) => (_vector, Type) = (vector, type);
    private GraphValue(GraphValueType type, int value) => (_int, Type) = (value, type);
    private GraphValue(string text) => (_text, Type) = (text, GraphValueType.String);
    private GraphValue(Guid id) => (_id, Type) = (id, GraphValueType.Object);

    public static implicit operator GraphValue(bool value) => new(GraphValueType.Bool, value ? 1 : 0);
    public static implicit operator GraphValue(int value) => new(GraphValueType.Int, value);
    public static implicit operator GraphValue(float value) => new(GraphValueType.Float, new Vector4(value, 0f, 0f, 0f));
    public static implicit operator GraphValue(Vector2 value) => new(GraphValueType.Float2, new Vector4(value.X, value.Y, 0f, 0f));
    public static implicit operator GraphValue(Vector3 value) => new(GraphValueType.Float3, new Vector4(value, 0f));
    public static implicit operator GraphValue(Vector4 value) => new(GraphValueType.Float4, value);
    public static implicit operator GraphValue(string? value) => new(value ?? "");
    public static implicit operator GraphValue(Guid value) => new(value);

    /// <summary>A number or vector of <paramref name="type" /> with the parts of <paramref name="parts" /> it has.</summary>
    public static GraphValue FromParts(GraphValueType type, Vector4 parts) => type switch
    {
        GraphValueType.Bool => parts.X != 0f,
        GraphValueType.Int => (int)parts.X,
        GraphValueType.Float => parts.X,
        GraphValueType.Float2 => parts.Xy,
        GraphValueType.Float3 => parts.Xyz,
        _ => parts
    };

    /// <summary>What a socket or variable without a value has.</summary>
    public static GraphValue Zero(GraphValueType type) => type switch
    {
        GraphValueType.String => "",
        GraphValueType.Object => Guid.Empty,
        _ => FromParts(type, Vector4.Zero)
    };

    /// <summary>The numbers of a number or vector, and zeros after them.</summary>
    public Vector4 Parts => Type switch
    {
        GraphValueType.Bool or GraphValueType.Int => new Vector4(_int, 0f, 0f, 0f),
        GraphValueType.String or GraphValueType.Object => Vector4.Zero,
        _ => _vector
    };

    public bool Bool => Type switch
    {
        GraphValueType.Bool or GraphValueType.Int => _int != 0,
        GraphValueType.Float => _vector.X != 0f,
        _ => false
    };

    public int Int => Type switch
    {
        GraphValueType.Bool or GraphValueType.Int => _int,
        GraphValueType.Float => (int)MathF.Floor(_vector.X),
        _ => 0
    };

    public float Float => Parts.X;
    public Vector2 Float2 => Parts.Xy;
    public Vector3 Float3 => Parts.Xyz;
    public Vector4 Float4 => Parts;
    public Guid Object => Type == GraphValueType.Object ? _id : Guid.Empty;
    public string String => Type == GraphValueType.String ? _text ?? "" : ToString();

    /// <summary>This value as one of <paramref name="type" />.</summary>
    public GraphValue As(GraphValueType type) => type == Type ? this : type switch
    {
        GraphValueType.Bool => Bool,
        GraphValueType.Int => Int,
        GraphValueType.String => ToString(),
        GraphValueType.Object => Object,
        _ => FromParts(type, Parts)
    };

    /// <summary>
    ///     Reads a value typed into a graph: <c>true</c>, a number, an array of numbers, or text. An object is its ID, or
    ///     empty text for the object the graph is on.
    /// </summary>
    public static bool TryRead(JsonElement json, GraphValueType type, out GraphValue value)
    {
        value = Zero(type);
        switch (type)
        {
            case GraphValueType.Bool:
                if (json.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                value = json.GetBoolean();
                return true;
            case GraphValueType.Int:
                if (json.ValueKind != JsonValueKind.Number || !json.TryGetInt32(out var whole)) return false;
                value = whole;
                return true;
            case GraphValueType.Float:
                if (json.ValueKind != JsonValueKind.Number || !json.TryGetSingle(out var number) || !float.IsFinite(number)) return false;
                value = number;
                return true;
            case GraphValueType.String:
                if (json.ValueKind != JsonValueKind.String) return false;
                value = json.GetString();
                return true;
            case GraphValueType.Object:
                if (json.ValueKind != JsonValueKind.String) return false;
                if (json.GetString() is not { Length: > 0 } text) return true;
                if (!Guid.TryParse(text, out var id)) return false;
                value = id;
                return true;
        }

        var count = type - GraphValueType.Float + 1;
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() != count) return false;
        var parts = Vector4.Zero;
        for (var i = 0; i < count; i++)
        {
            if (json[i].ValueKind != JsonValueKind.Number || !json[i].TryGetSingle(out var part) || !float.IsFinite(part)) return false;
            parts[i] = part;
        }
        value = FromParts(type, parts);
        return true;
    }

    /// <summary>The JSON <see cref="TryRead" /> reads back.</summary>
    public JsonElement ToJson() => Type switch
    {
        GraphValueType.Bool => JsonSerializer.SerializeToElement(Bool, ScriptGraphJson.Default.Boolean),
        GraphValueType.Int => JsonSerializer.SerializeToElement(_int, ScriptGraphJson.Default.Int32),
        GraphValueType.Float => JsonSerializer.SerializeToElement(_vector.X, ScriptGraphJson.Default.Single),
        GraphValueType.String => JsonSerializer.SerializeToElement(String, ScriptGraphJson.Default.String),
        GraphValueType.Object => JsonSerializer.SerializeToElement(_id == Guid.Empty ? "" : _id.ToString(), ScriptGraphJson.Default.String),
        GraphValueType.Float2 => JsonSerializer.SerializeToElement([_vector.X, _vector.Y], ScriptGraphJson.Default.SingleArray),
        GraphValueType.Float3 => JsonSerializer.SerializeToElement([_vector.X, _vector.Y, _vector.Z], ScriptGraphJson.Default.SingleArray),
        _ => JsonSerializer.SerializeToElement([_vector.X, _vector.Y, _vector.Z, _vector.W], ScriptGraphJson.Default.SingleArray)
    };

    public bool Equals(GraphValue other) => Type == other.Type && Type switch
    {
        GraphValueType.String => String == other.String,
        GraphValueType.Object => _id == other._id,
        _ => Parts == other.Parts
    };

    public override bool Equals(object? obj) => obj is GraphValue other && Equals(other);

    public override int GetHashCode() => Type switch
    {
        GraphValueType.String => String.GetHashCode(),
        GraphValueType.Object => _id.GetHashCode(),
        _ => Parts.GetHashCode()
    };

    public override string ToString()
    {
        var text = CultureInfo.InvariantCulture;
        return Type switch
        {
            GraphValueType.Bool => Bool ? "true" : "false",
            GraphValueType.Int => _int.ToString(text),
            GraphValueType.Float => _vector.X.ToString("0.###", text),
            GraphValueType.Float2 => string.Create(text, $"{_vector.X:0.###}, {_vector.Y:0.###}"),
            GraphValueType.Float3 => string.Create(text, $"{_vector.X:0.###}, {_vector.Y:0.###}, {_vector.Z:0.###}"),
            GraphValueType.Float4 => string.Create(text, $"{_vector.X:0.###}, {_vector.Y:0.###}, {_vector.Z:0.###}, {_vector.W:0.###}"),
            GraphValueType.Object => _id == Guid.Empty ? "" : _id.ToString(),
            _ => _text ?? ""
        };
    }
}
