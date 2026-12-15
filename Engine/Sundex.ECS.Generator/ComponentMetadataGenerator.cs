using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sundex.ECS.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class ComponentMetadataGenerator : IIncrementalGenerator
{
    private const string ComponentAttributeMetadataName = "Sundex.ECS.SundexComponentAttribute";
    private const string EditorFieldAttributeMetadataName = "Sundex.ECS.EditorFieldAttribute";
    private const int MaxNestedStructDepth = 8;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var components = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ComponentAttributeMetadataName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => AnalyzeComponent(ctx))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();

        var assemblyName = context.CompilationProvider
            .Select(static (comp, _) => SanitizeIdentifier(comp.AssemblyName ?? "Assembly"));

        context.RegisterSourceOutput(
            components.Combine(assemblyName),
            static (spc, input) => Execute(spc, input.Left, input.Right));
    }

    private static ComponentModel? AnalyzeComponent(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return null;

        var location = ctx.TargetNode.GetLocation();
        var attr = ctx.Attributes.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ComponentAttributeMetadataName);
        if (attr is null) return null;

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var fullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var displayTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        // SNXECS001: Must be a non-ref struct
        if (typeSymbol.TypeKind != TypeKind.Struct || typeSymbol.IsRefLikeType)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.MustBeStruct, location, displayTypeName));
            return new ComponentModel("", "", "", 0, fullName, "", location, ImmutableArray<FieldModel>.Empty, diagnostics.ToImmutable());
        }

        // SNXECS006: Must be non-generic and accessible to generated registry in same assembly
        if (typeSymbol.IsGenericType || !IsAccessibleWithinAssembly(typeSymbol))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.InaccessibleOrGenericComponent, location, displayTypeName));
            return new ComponentModel("", "", "", 0, fullName, "", location, ImmutableArray<FieldModel>.Empty, diagnostics.ToImmutable());
        }

        // Extract [SundexComponent] arguments
        var typeId = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s ? s.Trim() : "";
        if (string.IsNullOrWhiteSpace(typeId))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.InvalidTypeId, location, displayTypeName));
            return new ComponentModel("", "", "", 0, fullName, "", location, ImmutableArray<FieldModel>.Empty, diagnostics.ToImmutable());
        }

        var displayName = ToDisplayLabel(typeSymbol.Name);
        var category = "Gameplay";
        var gizmo = 0;

        foreach (var named in attr.NamedArguments)
        {
            switch (named.Key)
            {
                case "DisplayName" when named.Value.Value is string dn && !string.IsNullOrWhiteSpace(dn):
                    displayName = dn;
                    break;
                case "Category" when named.Value.Value is string cat && !string.IsNullOrWhiteSpace(cat):
                    category = cat;
                    break;
                case "Gizmo" when named.Value.Value is int g:
                    gizmo = g;
                    break;
            }
        }

        var fields = CollectFields(typeSymbol, diagnostics, depth: 0);
        var safeId = SanitizeIdentifier(typeSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));

        return new ComponentModel(
            typeId,
            displayName,
            category,
            gizmo,
            fullName,
            safeId,
            location,
            fields,
            diagnostics.ToImmutable());
    }

    private static ImmutableArray<FieldModel> CollectFields(
        INamedTypeSymbol typeSymbol,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        int depth)
    {
        var fields = ImmutableArray.CreateBuilder<FieldModel>();
        var ownerDisplay = typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        foreach (var member in typeSymbol.GetMembers())
        {
            if (member.IsStatic || member.IsImplicitlyDeclared) continue;

            AttributeData? editorAttr = null;
            var ignored = false;
            foreach (var a in member.GetAttributes())
            {
                var attrName = a.AttributeClass?.ToDisplayString();
                if (attrName == EditorFieldAttributeMetadataName)
                    editorAttr = a;
                else if (attrName == "System.Text.Json.Serialization.JsonIgnoreAttribute"
                         || attrName == "System.NonSerializedAttribute")
                    ignored = true;
            }

            ITypeSymbol? memberType = null;
            bool isPublicWritable = false;

            if (member is IFieldSymbol field)
            {
                if (field.IsConst) continue;
                memberType = field.Type;
                isPublicWritable = field.DeclaredAccessibility == Accessibility.Public && !field.IsReadOnly;
            }
            else if (member is IPropertySymbol prop)
            {
                if (prop.IsIndexer) continue;
                memberType = prop.Type;
                isPublicWritable = prop.DeclaredAccessibility == Accessibility.Public
                                   && prop.GetMethod is { DeclaredAccessibility: Accessibility.Public }
                                   && prop.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
            }
            else
            {
                continue;
            }

            if (editorAttr is not null)
            {
                if (!isPublicWritable)
                {
                    diagnostics.Add(new DiagnosticInfo(
                        Diagnostics.NonPublicEditorField,
                        member.Locations.FirstOrDefault(),
                        ownerDisplay,
                        member.Name));
                    continue;
                }
            }
            else
            {
                if (ignored || !isPublicWritable)
                    continue;
            }

            if (!TryClassifyType(memberType, depth, diagnostics, out var kind, out var isSysNum, out var enumNames, out var nestedFields))
            {
                if (editorAttr is not null)
                {
                    diagnostics.Add(new DiagnosticInfo(
                        Diagnostics.UnsupportedFieldType,
                        member.Locations.FirstOrDefault(),
                        ownerDisplay,
                        member.Name,
                        memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                }
                continue;
            }

            var label = ToDisplayLabel(member.Name);
            var group = "";
            var min = double.NaN;
            var max = double.NaN;
            var step = double.NaN;
            var widget = 0;
            string? assetFilter = null;
            var drivesGizmoRadius = false;

            if (editorAttr is not null)
            {
                foreach (var named in editorAttr.NamedArguments)
                {
                    switch (named.Key)
                    {
                        case "Label" when named.Value.Value is string l && !string.IsNullOrWhiteSpace(l):
                            label = l;
                            break;
                        case "Group" when named.Value.Value is string g:
                            group = g;
                            break;
                        case "Min" when TryToDouble(named.Value.Value, out var mn):
                            min = mn;
                            break;
                        case "Max" when TryToDouble(named.Value.Value, out var mx):
                            max = mx;
                            break;
                        case "Step" when TryToDouble(named.Value.Value, out var st):
                            step = st;
                            break;
                        case "Widget" when named.Value.Value is int w:
                            widget = w;
                            break;
                        case "AssetFilter" when named.Value.Value is string af:
                            assetFilter = af;
                            break;
                        case "DrivesGizmoRadius" when named.Value.Value is bool dgr:
                            drivesGizmoRadius = dgr;
                            break;
                    }
                }
            }

            fields.Add(new FieldModel(
                name: member.Name,
                jsonName: ToCamelCase(member.Name),
                label: label,
                group: group,
                kind: kind,
                fullTypeName: memberType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                isSystemNumericsVector: isSysNum,
                min: min,
                max: max,
                step: step,
                enumNames: enumNames,
                widget: widget,
                assetFilter: assetFilter,
                drivesGizmoRadius: drivesGizmoRadius,
                nestedFields: nestedFields));
        }

        return fields.ToImmutable();
    }

    private static bool TryClassifyType(
        ITypeSymbol type,
        int depth,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        out GenFieldKind kind,
        out bool isSystemNumericsVector,
        out ImmutableArray<string> enumNames,
        out ImmutableArray<FieldModel> nestedFields)
    {
        isSystemNumericsVector = false;
        enumNames = ImmutableArray<string>.Empty;
        nestedFields = ImmutableArray<FieldModel>.Empty;

        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                kind = GenFieldKind.Bool;
                return true;
            case SpecialType.System_Int32:
                kind = GenFieldKind.Int;
                return true;
            case SpecialType.System_Single:
                kind = GenFieldKind.Float;
                return true;
            case SpecialType.System_Double:
                kind = GenFieldKind.Double;
                return true;
            case SpecialType.System_String:
                kind = GenFieldKind.String;
                return true;
        }

        var full = type.ToDisplayString();
        switch (full)
        {
            case "System.Guid":
                kind = GenFieldKind.Guid;
                return true;
            case "OpenTK.Mathematics.Vector2":
                kind = GenFieldKind.Vector2;
                return true;
            case "OpenTK.Mathematics.Vector3":
                kind = GenFieldKind.Vector3;
                return true;
            case "OpenTK.Mathematics.Vector4":
                kind = GenFieldKind.Vector4;
                return true;
            case "System.Numerics.Vector2":
                kind = GenFieldKind.Vector2;
                isSystemNumericsVector = true;
                return true;
            case "System.Numerics.Vector3":
                kind = GenFieldKind.Vector3;
                isSystemNumericsVector = true;
                return true;
            case "System.Numerics.Vector4":
                kind = GenFieldKind.Vector4;
                isSystemNumericsVector = true;
                return true;
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.TypeKind == TypeKind.Enum)
            {
                kind = GenFieldKind.Enum;
                var names = ImmutableArray.CreateBuilder<string>();
                foreach (var m in named.GetMembers())
                    if (m is IFieldSymbol f && f.HasConstantValue)
                        names.Add(f.Name);
                enumNames = names.ToImmutable();
                return true;
            }

            if (named.TypeKind == TypeKind.Struct
                && !named.IsRefLikeType
                && !named.IsGenericType
                && named.SpecialType == SpecialType.None
                && depth < MaxNestedStructDepth
                && IsAccessibleWithinAssembly(named))
            {
                // Avoid treating primitive/framework structs like DateTime/TimeSpan/Matrix4 as editable nested structs
                // unless they are declared in user code or explicitly decorated with [SundexComponent].
                var ns = named.ContainingNamespace?.ToDisplayString() ?? "";
                var isComponent = named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ComponentAttributeMetadataName);
                if (!isComponent && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)
                                     || ns == "OpenTK" || ns.StartsWith("OpenTK.", StringComparison.Ordinal)))
                {
                    kind = default;
                    return false;
                }

                var sub = CollectFields(named, diagnostics, depth + 1);
                if (sub.Length > 0 || isComponent)
                {
                    kind = GenFieldKind.Struct;
                    nestedFields = sub;
                    return true;
                }
            }
        }

        kind = default;
        return false;
    }

    private static void Execute(
        SourceProductionContext context,
        ImmutableArray<ComponentModel> models,
        string assemblySafeName)
    {
        if (models.IsDefaultOrEmpty)
            return;

        var valid = ImmutableArray.CreateBuilder<ComponentModel>();
        var seenTypeIds = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var model in models)
        {
            foreach (var diag in model.Diagnostics)
                context.ReportDiagnostic(diag.ToDiagnostic());

            if (!model.IsValid)
                continue;

            if (seenTypeIds.TryGetValue(model.TypeId, out var firstOwner))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Diagnostics.DuplicateTypeId,
                    model.Location ?? Location.None,
                    model.TypeId,
                    model.FullTypeName,
                    firstOwner));
                continue;
            }

            seenTypeIds[model.TypeId] = model.FullTypeName;
            valid.Add(model);
        }

        if (valid.Count == 0)
            return;

        var ordered = valid.ToImmutable().Sort(static (a, b) => StringComparer.Ordinal.Compare(a.TypeId, b.TypeId));
        var source = ComponentEmitter.Emit(assemblySafeName, ordered);
        context.AddSource("SundexComponentRegistry.g.cs", SourceText.From(source, Encoding.UTF8));
    }

    private static bool IsAccessibleWithinAssembly(INamedTypeSymbol symbol)
    {
        for (INamedTypeSymbol? cur = symbol; cur is not null; cur = cur.ContainingType)
        {
            if (cur.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return false;
        }
        return true;
    }

    private static bool TryToDouble(object? value, out double result)
    {
        switch (value)
        {
            case double d: result = d; return true;
            case float f: result = f; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            default: result = double.NaN; return false;
        }
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        if (char.IsLower(name[0])) return name;
        if (name.Length == 1) return name.ToLowerInvariant();
        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    private static string ToDisplayLabel(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string SanitizeIdentifier(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        if (sb.Length == 0 || char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }
}
