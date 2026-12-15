using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sundex.ECS.Generator;

internal enum GenFieldKind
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

internal sealed class DiagnosticInfo : IEquatable<DiagnosticInfo>
{
    public DiagnosticInfo(DiagnosticDescriptor descriptor, Location? location, params string[] args)
    {
        Descriptor = descriptor;
        Location = location;
        Args = args;
    }

    public DiagnosticDescriptor Descriptor { get; }
    public Location? Location { get; }
    public string[] Args { get; }

    public Diagnostic ToDiagnostic() => Diagnostic.Create(Descriptor, Location ?? Location.None, Args);

    public bool Equals(DiagnosticInfo? other) =>
        other is not null
        && Descriptor.Id == other.Descriptor.Id
        && Equals(Location, other.Location)
        && Args.SequenceEqual(other.Args);

    public override bool Equals(object? obj) => Equals(obj as DiagnosticInfo);

    public override int GetHashCode() => Descriptor.Id.GetHashCode();
}

internal sealed class FieldModel : IEquatable<FieldModel>
{
    public FieldModel(
        string name,
        string jsonName,
        string label,
        string group,
        GenFieldKind kind,
        string fullTypeName,
        bool isSystemNumericsVector,
        double min,
        double max,
        double step,
        ImmutableArray<string> enumNames,
        int widget,
        string? assetFilter,
        bool drivesGizmoRadius,
        ImmutableArray<FieldModel> nestedFields)
    {
        Name = name;
        JsonName = jsonName;
        Label = label;
        Group = group;
        Kind = kind;
        FullTypeName = fullTypeName;
        IsSystemNumericsVector = isSystemNumericsVector;
        Min = min;
        Max = max;
        Step = step;
        EnumNames = enumNames;
        Widget = widget;
        AssetFilter = assetFilter;
        DrivesGizmoRadius = drivesGizmoRadius;
        NestedFields = nestedFields;
    }

    public string Name { get; }
    public string JsonName { get; }
    public string Label { get; }
    public string Group { get; }
    public GenFieldKind Kind { get; }
    public string FullTypeName { get; }
    public bool IsSystemNumericsVector { get; }
    public double Min { get; }
    public double Max { get; }
    public double Step { get; }
    public ImmutableArray<string> EnumNames { get; }
    public int Widget { get; }
    public string? AssetFilter { get; }
    public bool DrivesGizmoRadius { get; }
    public ImmutableArray<FieldModel> NestedFields { get; }

    public bool Equals(FieldModel? other) =>
        other is not null
        && Name == other.Name
        && JsonName == other.JsonName
        && Label == other.Label
        && Group == other.Group
        && Kind == other.Kind
        && FullTypeName == other.FullTypeName
        && IsSystemNumericsVector == other.IsSystemNumericsVector
        && Min.Equals(other.Min)
        && Max.Equals(other.Max)
        && Step.Equals(other.Step)
        && EnumNames.SequenceEqual(other.EnumNames)
        && Widget == other.Widget
        && AssetFilter == other.AssetFilter
        && DrivesGizmoRadius == other.DrivesGizmoRadius
        && NestedFields.SequenceEqual(other.NestedFields);

    public override bool Equals(object? obj) => Equals(obj as FieldModel);
    public override int GetHashCode() => Name.GetHashCode();
}

internal sealed class ComponentModel : IEquatable<ComponentModel>
{
    public ComponentModel(
        string typeId,
        string displayName,
        string category,
        int gizmo,
        string fullTypeName,
        string safeIdentifier,
        Location? location,
        ImmutableArray<FieldModel> fields,
        ImmutableArray<DiagnosticInfo> diagnostics)
    {
        TypeId = typeId;
        DisplayName = displayName;
        Category = category;
        Gizmo = gizmo;
        FullTypeName = fullTypeName;
        SafeIdentifier = safeIdentifier;
        Location = location;
        Fields = fields;
        Diagnostics = diagnostics;
    }

    public string TypeId { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public int Gizmo { get; }
    public string FullTypeName { get; }
    public string SafeIdentifier { get; }
    public Location? Location { get; }
    public ImmutableArray<FieldModel> Fields { get; }
    public ImmutableArray<DiagnosticInfo> Diagnostics { get; }

    public bool IsValid => Diagnostics.IsDefaultOrEmpty && !string.IsNullOrWhiteSpace(TypeId) && !string.IsNullOrEmpty(FullTypeName);

    public bool Equals(ComponentModel? other) =>
        other is not null
        && TypeId == other.TypeId
        && DisplayName == other.DisplayName
        && Category == other.Category
        && Gizmo == other.Gizmo
        && FullTypeName == other.FullTypeName
        && SafeIdentifier == other.SafeIdentifier
        && Fields.SequenceEqual(other.Fields)
        && Diagnostics.SequenceEqual(other.Diagnostics);

    public override bool Equals(object? obj) => Equals(obj as ComponentModel);
    public override int GetHashCode() => FullTypeName.GetHashCode();
}
