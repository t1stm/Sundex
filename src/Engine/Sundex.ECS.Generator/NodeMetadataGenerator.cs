using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sundex.ECS.Generator;

/// <summary>Writes the node definitions and calls for static methods with <c>[SundexNode]</c>.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class NodeMetadataGenerator : IIncrementalGenerator
{
    private const string Namespace = "Sundex.Scripting.";
    private const string Value = "global::Sundex.Scripting.GraphValueType.";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var nodes = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                Namespace + "SundexNodeAttribute",
                predicate: static (node, _) => node is MethodDeclarationSyntax,
                transform: static (ctx, _) => Analyze(ctx))
            .Collect();

        var assemblyName = context.CompilationProvider
            .Select(static (compilation, _) => Sanitize(compilation.AssemblyName ?? "Assembly"));

        context.RegisterSourceOutput(nodes.Combine(assemblyName), static (spc, input) => Execute(spc, input.Left, input.Right));
    }

    private static NodeModel Analyze(GeneratorAttributeSyntaxContext ctx)
    {
        var method = (IMethodSymbol)ctx.TargetSymbol;
        var location = ctx.TargetNode.GetLocation();
        var attribute = ctx.Attributes[0];
        var type = (attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null)?.Trim() ?? "";
        var name = method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);

        NodeModel Fail(DiagnosticDescriptor descriptor, params string[] args) =>
            new(type, "", location, new DiagnosticInfo(descriptor, location, args));

        if (type.Length == 0) return Fail(Diagnostics.InvalidNodeType, name);
        if (!method.IsStatic || method.IsGenericMethod || !IsReachable(method)) return Fail(Diagnostics.UnusableNodeMethod, name);

        var pure = Named(attribute, "Pure")?.Value is true;
        var flowInputs = Strings(Named(attribute, "FlowInputs"));
        var flows = Strings(Named(attribute, "Flows"));
        var returned = method.ReturnType;
        var overTime = returned is INamedTypeSymbol { IsGenericType: true } iterator
                       && iterator.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.IEnumerator<T>"
                       && iterator.TypeArguments[0].SpecialType == SpecialType.System_Single;
        var picksFlow = !pure && flows is not null && returned.SpecialType == SpecialType.System_Int32;

        var inputs = new List<string>();
        var outputs = new List<string>();
        var options = new List<string>();
        var arguments = new List<string>();
        var sets = new StringBuilder();

        if (!returned.ReturnsNothing() && !overTime && !picksFlow)
        {
            if (Classify(returned) is not { } kind) return Fail(Diagnostics.UnsupportedNodeType, name, "return value", returned.ToDisplayString());
            var socket = method.GetReturnTypeAttributes().FirstOrDefault(a => Is(a, "SocketAttribute"));
            outputs.Add(Socket(Named(socket, "Name")?.Value as string ?? "value", kind, null, socket));
            sets.Append(" c.Out(0, result);");
        }

        foreach (var parameter in method.Parameters)
        {
            if (parameter.Type.ToDisplayString() == Namespace + "NodeContext")
            {
                arguments.Add("c");
                continue;
            }

            if (Classify(parameter.Type) is not { } kind)
                return Fail(Diagnostics.UnsupportedNodeType, name, parameter.Name, parameter.Type.ToDisplayString());
            var attributes = parameter.GetAttributes();
            var socket = attributes.FirstOrDefault(a => Is(a, "SocketAttribute"));
            var defaultJson = Named(socket, "Default")?.Value as string
                              ?? (parameter.HasExplicitDefaultValue ? Json(parameter.ExplicitDefaultValue) : null);

            if (parameter.RefKind == RefKind.Out)
            {
                sets.Append($" c.Out({outputs.Count}, out{outputs.Count});");
                arguments.Add($"out var out{outputs.Count}");
                outputs.Add(Socket(Named(socket, "Name")?.Value as string ?? parameter.Name, kind, null, socket));
                continue;
            }

            if (parameter.RefKind != RefKind.None) return Fail(Diagnostics.UnsupportedNodeType, name, parameter.Name, "ref " + parameter.Type.ToDisplayString());

            if (attributes.FirstOrDefault(a => Is(a, "NodeChoiceAttribute")) is { } choice)
            {
                if (kind.Name is not ("String" or "Int" or "Float" or "Bool"))
                    return Fail(Diagnostics.UnsupportedNodeType, name, parameter.Name, parameter.Type.ToDisplayString());
                arguments.Add($"c.Option({options.Count}).{kind.Name}");
                options.Add(Option(parameter.Name, defaultJson ?? kind.EmptyJson, choice));
                continue;
            }

            arguments.Add($"c.In({inputs.Count})" + (kind.Generic ? "" : "." + kind.Name));
            inputs.Add(Socket(Named(socket, "Name")?.Value as string ?? parameter.Name, kind, defaultJson, socket));
        }

        foreach (var extra in method.GetAttributes())
        {
            if (Is(extra, "NodeOutputAttribute") && extra.ConstructorArguments[1].Value is byte outputType)
                outputs.Add($"new({Literal(extra.ConstructorArguments[0].Value as string)}, (global::Sundex.Scripting.GraphValueType){outputType}, null, {Literal(extra.ConstructorArguments[2].Value as string)})");
            else if (Is(extra, "NodeOptionAttribute"))
                options.Add(Option(extra.ConstructorArguments[0].Value as string ?? "", extra.ConstructorArguments[1].Value as string ?? "null", extra, 2));
        }

        var slash = type.LastIndexOf('/');
        var category = Named(attribute, "Category")?.Value as string
                       ?? (slash > 0 ? char.ToUpperInvariant(type[0]) + type.Substring(1, type.IndexOf('/') - 1) : "Game");
        var display = Named(attribute, "DisplayName")?.Value as string ?? Label(type.Substring(slash + 1));
        IEnumerable<string> flowsIn = pure ? [] : flowInputs ?? ["in"];
        IEnumerable<string> flowsOut = pure ? [] : overTime ? ["out", "done"] : flows ?? ["out"];

        var call = $"{method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.{method.Name}({string.Join(", ", arguments)})";
        var next = pure || flows is not null ? "-1" : "0";
        var code = overTime ? $"null, static c => {call}"
            : picksFlow ? $"static c => {{ var next = {call};{sets} return next; }}"
            : returned.ReturnsNothing() ? $"static c => {{ {call};{sets} return {next}; }}"
            : $"static c => {{ var result = {call};{sets} return {next}; }}";

        var source = $"""
                    new(new(
                        {Literal(type)}, {Literal(display)}, {Literal(category)}, global::Sundex.Scripting.NodeKind.{(pure ? "Pure" : "Action")},
                        {Literal(Named(attribute, "Description")?.Value as string)},
                        {List(flowsIn.Select(Literal))}, {List(flowsOut.Select(Literal))},
                        {List(inputs)},
                        {List(outputs)},
                        {List(options)}),
                        {code}),
            """;
        return new NodeModel(type, source, location, null);
    }

    private static void Execute(SourceProductionContext context, ImmutableArray<NodeModel> nodes, string assembly)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var body = new StringBuilder();
        foreach (var node in nodes)
        {
            if (node.Problem is { } problem) context.ReportDiagnostic(problem.ToDiagnostic());
            else if (!seen.Add(node.Type)) context.ReportDiagnostic(Diagnostic.Create(Diagnostics.DuplicateNodeType, node.Location, node.Type));
            else body.AppendLine(node.Source);
        }
        if (seen.Count == 0) return;

        var source = $$"""
            // <auto-generated/>
            #nullable enable

            [assembly: global::Sundex.Scripting.SundexNodeProviderAttribute(typeof(global::Sundex.Scripting.Generated.GeneratedNodeProvider_{{assembly}}))]

            namespace Sundex.Scripting.Generated;

            public sealed class GeneratedNodeProvider_{{assembly}} : global::Sundex.Scripting.INodeProvider
            {
                private static readonly global::Sundex.Scripting.NodeRegistration[] Nodes =
                [
            {{body}}
                ];

                public global::System.Collections.Generic.IReadOnlyList<global::Sundex.Scripting.NodeRegistration> GetNodes() => Nodes;
            }
            """;
        context.AddSource("SundexNodes.g.cs", SourceText.From(source, Encoding.UTF8));
    }

    /// <summary>The name of a <c>GraphValue</c> property and of a <c>GraphValueType</c>, which are the same.</summary>
    private sealed class ValueKind(string name, string emptyJson, bool generic = false)
    {
        public string Name { get; } = name;
        public string EmptyJson { get; } = emptyJson;
        public bool Generic { get; } = generic;
    }

    private static ValueKind? Classify(ITypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: return new ValueKind("Bool", "false");
            case SpecialType.System_Int32: return new ValueKind("Int", "0");
            case SpecialType.System_Single: return new ValueKind("Float", "0");
            case SpecialType.System_String: return new ValueKind("String", "\"\"");
        }
        return type.ToDisplayString() switch
        {
            "OpenTK.Mathematics.Vector2" => new ValueKind("Float2", "[0,0]"),
            "OpenTK.Mathematics.Vector3" => new ValueKind("Float3", "[0,0,0]"),
            "OpenTK.Mathematics.Vector4" => new ValueKind("Float4", "[0,0,0,0]"),
            "System.Guid" => new ValueKind("Object", "\"\""),
            Namespace + "GraphValue" => new ValueKind("Float", "0", generic: true),
            _ => null
        };
    }

    private static string Socket(string name, ValueKind kind, string? defaultJson, AttributeData? attribute)
    {
        var description = attribute is { ConstructorArguments.Length: > 0 } ? attribute.ConstructorArguments[0].Value as string : null;
        var choices = Strings(Named(attribute, "Choices"));
        return $"new({Literal(name)}, {Value}{kind.Name}, {(defaultJson is null ? "null" : Literal(defaultJson))}, {Literal(description)}, "
               + $"{(kind.Generic ? "true" : "false")}, {(choices is null ? "null" : List(choices.Select(Literal)))})";
    }

    private static string Option(string name, string defaultJson, AttributeData attribute, int descriptionAt = 0)
    {
        var description = attribute.ConstructorArguments.Length > descriptionAt ? attribute.ConstructorArguments[descriptionAt].Value as string : null;
        var choices = Strings(Named(attribute, "Choices"));
        return $"new({Literal(name)}, {Literal(defaultJson)}, {(choices is null ? "null" : List(choices.Select(Literal)))}, {Literal(description)})";
    }

    private static bool Is(AttributeData attribute, string name) => attribute.AttributeClass?.ToDisplayString() == Namespace + name;

    private static TypedConstant? Named(AttributeData? attribute, string name)
    {
        if (attribute is null) return null;
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == name && !argument.Value.IsNull)
                return argument.Value;
        return null;
    }

    private static string[]? Strings(TypedConstant? constant) =>
        constant is { Kind: TypedConstantKind.Array } array ? [.. array.Values.Select(v => v.Value as string ?? "")] : null;

    private static string? Json(object? value) => value switch
    {
        null => null,
        bool flag => flag ? "true" : "false",
        string text => Quote(text),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => "null"
    };

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";

    private static string Literal(string? text) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text ?? "", quote: true);

    private static string List(IEnumerable<string> items) => "[" + string.Join(", ", items) + "]";

    private static bool IsReachable(IMethodSymbol method)
    {
        if (!Visible(method.DeclaredAccessibility)) return false;
        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
            if (type.IsGenericType || !Visible(type.DeclaredAccessibility))
                return false;
        return true;

        static bool Visible(Accessibility accessibility) =>
            accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
    }

    private static string Label(string name)
    {
        var label = new StringBuilder(name.Length + 4);
        foreach (var letter in name)
        {
            if (label.Length == 0)
            {
                label.Append(char.ToUpperInvariant(letter));
                continue;
            }
            if (char.IsUpper(letter)) label.Append(' ');
            label.Append(char.ToLowerInvariant(letter));
        }
        return label.ToString();
    }

    private static string Sanitize(string text)
    {
        var name = new StringBuilder(text.Length);
        foreach (var letter in text) name.Append(char.IsLetterOrDigit(letter) ? letter : '_');
        return name.ToString();
    }

    private sealed class NodeModel(string type, string source, Location location, DiagnosticInfo? problem) : IEquatable<NodeModel>
    {
        public string Type { get; } = type;
        public string Source { get; } = source;
        public Location Location { get; } = location;
        public DiagnosticInfo? Problem { get; } = problem;

        public bool Equals(NodeModel? other) => other is not null && Type == other.Type && Source == other.Source && Equals(Problem, other.Problem);
        public override bool Equals(object? obj) => Equals(obj as NodeModel);
        public override int GetHashCode() => Type.GetHashCode();
    }
}

internal static class SymbolExtensions
{
    public static bool ReturnsNothing(this ITypeSymbol type) => type.SpecialType == SpecialType.System_Void;
}
