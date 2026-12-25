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

    public static readonly DiagnosticDescriptor InvalidNodeType = new(
        id: "SNXNODE001",
        title: "Invalid [SundexNode] type",
        messageFormat: "Method '{0}' has an empty [SundexNode] type",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnusableNodeMethod = new(
        id: "SNXNODE002",
        title: "[SundexNode] must be on a static method the assembly can call",
        messageFormat: "Method '{0}' must be static, not generic, and public or internal to the assembly",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedNodeType = new(
        id: "SNXNODE003",
        title: "Unsupported type in a [SundexNode] method",
        messageFormat: "Method '{0}' uses type '{2}' for '{1}', which a node socket can't have",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateNodeType = new(
        id: "SNXNODE004",
        title: "Duplicate [SundexNode] type",
        messageFormat: "Another node already has the type '{0}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
