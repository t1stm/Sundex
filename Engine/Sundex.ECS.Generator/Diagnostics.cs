using Microsoft.CodeAnalysis;

namespace Sundex.ECS.Generator;

internal static class Diagnostics
{
    private const string Category = "Sundex.ECS";

    public static readonly DiagnosticDescriptor MustBeStruct = new(
        id: "SNXECS001",
        title: "[SundexComponent] must be applied to a value-type struct",
        messageFormat: "Type '{0}' cannot use [SundexComponent]; only non-ref value-type structs are supported",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateTypeId = new(
        id: "SNXECS002",
        title: "Duplicate [SundexComponent] type ID",
        messageFormat: "Duplicate component type ID '{0}' on '{1}'; already declared by '{2}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedFieldType = new(
        id: "SNXECS003",
        title: "Unsupported [EditorField] member type",
        messageFormat: "Member '{0}.{1}' has unsupported [EditorField] type '{2}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NonPublicEditorField = new(
        id: "SNXECS004",
        title: "[EditorField] must be applied to a public mutable field or get/set property",
        messageFormat: "Member '{0}.{1}' decorated with [EditorField] must be a public writable field or public get/set property",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidTypeId = new(
        id: "SNXECS005",
        title: "Invalid [SundexComponent] type ID",
        messageFormat: "Component '{0}' has an empty or whitespace [SundexComponent] type ID",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InaccessibleOrGenericComponent = new(
        id: "SNXECS006",
        title: "[SundexComponent] struct must be non-generic and accessible",
        messageFormat: "Component struct '{0}' must be non-generic and public or internal to the assembly",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
