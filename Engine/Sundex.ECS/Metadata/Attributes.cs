namespace Sundex.ECS;

/// <summary>Optional 3D viewport gizmo shape drawn by the editor when an object with this component is selected.</summary>
public enum ComponentGizmo
{
    None = 0,
    Sphere = 1,
    Box = 2,
    Arrow = 3
}

/// <summary>UI widget hint for an <see cref="EditorFieldAttribute" />.</summary>
public enum FieldWidget
{
    Default = 0,
    Color = 1,
    AssetPath = 2
}

/// <summary>Marks a value-type struct as a Sundex ECS component with generated schema, JSON serialization, and editor support.</summary>
[AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class SundexComponentAttribute(string typeId) : Attribute
{
    public new string TypeId { get; } = typeId;
    public string? DisplayName { get; set; }
    public string Category { get; set; } = "Gameplay";
    public ComponentGizmo Gizmo { get; set; } = ComponentGizmo.None;
}

/// <summary>Exposes a public field or get/set property of a <see cref="SundexComponentAttribute" /> struct in the editor inspector and level JSON.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class EditorFieldAttribute : Attribute
{
    public string? Label { get; set; }
    public double Min { get; set; } = double.NaN;
    public double Max { get; set; } = double.NaN;
    public double Step { get; set; } = double.NaN;
    public string? Group { get; set; }
    public FieldWidget Widget { get; set; } = FieldWidget.Default;
    public string? AssetFilter { get; set; }
    public bool DrivesGizmoRadius { get; set; }
}

/// <summary>Assembly-level entry point emitted by <c>Sundex.ECS.Generator</c> so the editor and runtime discover all components in one call.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SundexComponentProviderAttribute(Type providerType) : Attribute
{
    public Type ProviderType { get; } = providerType;
}
