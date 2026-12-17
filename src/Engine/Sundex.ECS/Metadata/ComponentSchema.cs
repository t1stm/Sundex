using System.Text.Json;
using Arch.Core;

namespace Sundex.ECS;

/// <summary>Supported field kinds emitted into <see cref="ComponentFieldSchema" />.</summary>
public enum ComponentFieldKind
{
    Bool,
    Int,
    Float,
    Double,
    String,
    Vector2,
    Vector3,
    Vector4,
    Guid,
    Enum,
    Struct
}

/// <summary>Metadata describing one authored field on a <see cref="ComponentSchema" />.</summary>
public sealed record ComponentFieldSchema(
    string Name,
    string JsonName,
    string Label,
    string Group,
    ComponentFieldKind Kind,
    double Min = double.NaN,
    double Max = double.NaN,
    double Step = double.NaN,
    IReadOnlyList<string>? EnumNames = null,
    FieldWidget Widget = FieldWidget.Default,
    string? AssetFilter = null,
    bool DrivesGizmoRadius = false,
    string? DefaultValueJson = null,
    IReadOnlyList<ComponentFieldSchema>? NestedFields = null)
{
    public bool HasRange => !double.IsNaN(Min) && !double.IsNaN(Max) && Max > Min;
    public bool HasMin => !double.IsNaN(Min);
    public bool HasMax => !double.IsNaN(Max);
    public bool HasStep => !double.IsNaN(Step) && Step > 0.0;
}

/// <summary>Static schema descriptor for a component type discovered via <c>Sundex.ECS.Generator</c>.</summary>
public sealed record ComponentSchema(
    string TypeId,
    string DisplayName,
    string Category,
    ComponentGizmo Gizmo,
    IReadOnlyList<ComponentFieldSchema> Fields);

/// <summary>Runtime binding for a registered component type: schema plus reflection-free Arch attach/serialize/remove delegates.</summary>
public sealed class ComponentRegistration
{
    public ComponentRegistration(
        ComponentSchema schema,
        Func<JsonElement> createDefaultJson,
        Action<World, Entity, JsonElement> attachFromJson,
        Func<World, Entity, JsonElement?> serializeFromEntity,
        Action<World, Entity> removeFromEntity,
        Func<World, Entity, bool> hasOnEntity,
        Func<JsonElement, JsonElement>? normalizeJson = null)
    {
        Schema = schema;
        CreateDefaultJson = createDefaultJson;
        AttachFromJson = attachFromJson;
        SerializeFromEntity = serializeFromEntity;
        RemoveFromEntity = removeFromEntity;
        HasOnEntity = hasOnEntity;
        NormalizeJson = normalizeJson ?? (e => e.Clone());
    }

    public ComponentSchema Schema { get; }
    public Func<JsonElement> CreateDefaultJson { get; }
    public Action<World, Entity, JsonElement> AttachFromJson { get; }
    public Func<World, Entity, JsonElement?> SerializeFromEntity { get; }
    public Action<World, Entity> RemoveFromEntity { get; }
    public Func<World, Entity, bool> HasOnEntity { get; }
    public Func<JsonElement, JsonElement> NormalizeJson { get; }
}

/// <summary>Implemented by generated assembly providers referenced by <see cref="SundexComponentProviderAttribute" />.</summary>
public interface ISundexComponentProvider
{
    IReadOnlyList<ComponentRegistration> GetRegistrations();
}
