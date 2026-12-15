using System.Buffers;
using System.Text.Json;
using Sundex.ECS;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>
///     Pure JSON and schema helpers for attaching, editing, removing, and resolving gizmo parameters of
///     <see cref="LevelObject.Components" />. Decoupled from UI controls so tests can exercise edits directly.
/// </summary>
public static class ComponentInspectorHelper
{
    /// <summary>Attaches a new component of <paramref name="typeId" /> with default JSON values if not already present.</summary>
    public static LevelObject AddComponent(LevelObject obj, ComponentRegistry registry, string typeId)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(registry);
        foreach (var existing in obj.Components)
            if (string.Equals(existing.Type, typeId, StringComparison.Ordinal))
                return obj;

        var defaultJson = registry.CreateDefaultJson(typeId);
        var list = new List<LevelComponentData>(obj.Components.Count + 1);
        list.AddRange(obj.Components);
        list.Add(new LevelComponentData(typeId, defaultJson));
        return obj with { Components = list };
    }

    /// <summary>Removes the component identified by <paramref name="typeId" /> from <paramref name="obj" />.</summary>
    public static LevelObject RemoveComponent(LevelObject obj, string typeId)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var list = new List<LevelComponentData>(obj.Components.Count);
        var removed = false;
        foreach (var comp in obj.Components)
        {
            if (string.Equals(comp.Type, typeId, StringComparison.Ordinal))
            {
                removed = true;
                continue;
            }
            list.Add(comp);
        }
        return removed ? obj with { Components = list } : obj;
    }

    /// <summary>
    ///     Updates one field (top-level or nested) inside component <paramref name="typeId" /> on <paramref name="obj" />,
    ///     normalizing through the generated serializer when registered.
    /// </summary>
    public static LevelObject UpdateComponentField(
        LevelObject obj,
        ComponentRegistry registry,
        string typeId,
        ReadOnlySpan<string> jsonPath,
        JsonElement newValue)
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(registry);
        if (jsonPath.IsEmpty) return obj;

        registry.TryGet(typeId, out var registration);
        var list = new List<LevelComponentData>(obj.Components.Count);
        var changed = false;

        foreach (var comp in obj.Components)
        {
            if (string.Equals(comp.Type, typeId, StringComparison.Ordinal))
            {
                var updatedData = SetFieldValue(registration, comp.Data, jsonPath, newValue);
                list.Add(new LevelComponentData(comp.Type, updatedData));
                changed = true;
            }
            else
            {
                list.Add(comp);
            }
        }

        return changed ? obj with { Components = list } : obj;
    }

    /// <summary>Reads a nested property at <paramref name="jsonPath" /> from a component's JSON payload.</summary>
    public static bool TryGetFieldValue(JsonElement root, ReadOnlySpan<string> jsonPath, out JsonElement value)
    {
        value = root;
        for (var i = 0; i < jsonPath.Length; i++)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(jsonPath[i], out var next))
            {
                value = default;
                return false;
            }
            value = next;
        }
        return value.ValueKind != JsonValueKind.Undefined;
    }

    /// <summary>Produces a new JSON object with <paramref name="jsonPath" /> set to <paramref name="newValue" />.</summary>
    public static JsonElement SetFieldValue(
        ComponentRegistration? registration,
        JsonElement currentData,
        ReadOnlySpan<string> jsonPath,
        JsonElement newValue)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WritePatchedObject(writer, currentData, jsonPath, newValue);
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        var patched = doc.RootElement.Clone();
        return registration is not null ? registration.NormalizeJson(patched) : patched;
    }

    /// <summary>Finds the first field marked <see cref="ComponentFieldSchema.DrivesGizmoRadius" /> and reads its radius value.</summary>
    public static float ResolveGizmoRadius(ComponentSchema schema, JsonElement data, float fallback = 1.5f)
    {
        if (TryResolveRadiusRecursive(schema.Fields, data, out var radius) && float.IsFinite(radius) && radius > 0f)
            return radius;
        return fallback;
    }

    private static bool TryResolveRadiusRecursive(IReadOnlyList<ComponentFieldSchema> fields, JsonElement current, out float radius)
    {
        radius = 0f;
        if (current.ValueKind != JsonValueKind.Object) return false;

        foreach (var field in fields)
        {
            if (field.DrivesGizmoRadius && current.TryGetProperty(field.JsonName, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out var val))
                {
                    radius = val;
                    return true;
                }
            }
            if (field.Kind == ComponentFieldKind.Struct && field.NestedFields is { Count: > 0 } nested
                && current.TryGetProperty(field.JsonName, out var child)
                && TryResolveRadiusRecursive(nested, child, out radius))
            {
                return true;
            }
        }
        return false;
    }

    private static void WritePatchedObject(
        Utf8JsonWriter writer,
        JsonElement current,
        ReadOnlySpan<string> path,
        JsonElement newValue)
    {
        var key = path[0];
        var isLeaf = path.Length == 1;
        writer.WriteStartObject();
        var wroteKey = false;

        if (current.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in current.EnumerateObject())
            {
                if (string.Equals(prop.Name, key, StringComparison.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    if (isLeaf) newValue.WriteTo(writer);
                    else WritePatchedObject(writer, prop.Value, path[1..], newValue);
                    wroteKey = true;
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }
        }

        if (!wroteKey)
        {
            writer.WritePropertyName(key);
            if (isLeaf) newValue.WriteTo(writer);
            else WritePatchedObject(writer, default, path[1..], newValue);
        }

        writer.WriteEndObject();
    }
}
