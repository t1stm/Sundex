using System.Text;
using OpenTK.Mathematics;
using Sundex.Scripting;

namespace Sundex.Editor.Graphs;

/// <summary>Where a link starts or ends on a node. <see cref="At" /> is from the node's top left corner.</summary>
internal readonly record struct GraphSocket(string Name, string Label, bool Flow, bool Output, GraphValueType Type, Vector2 At);

/// <summary>A value on the node: an option of the node, or an input that no link gives a value.</summary>
/// <param name="Menu">Whether a click offers values to pick from and not a text field.</param>
internal readonly record struct GraphField(string Name, string Label, bool Option, GraphValueType Type, bool Menu, string Text, Vector2 Min, Vector2 Max);

/// <summary>What a node shows and where, in the graph's units.</summary>
internal sealed class GraphNodeBox
{
    public const float HeaderHeight = 26f;
    public const float RowHeight = 23f;
    public const float FieldHeight = 18f;
    public const float Margin = 11f;
    public const float TitleSize = 12f;
    public const float TextSize = 11.5f;
    private const float RowsPadding = 5f;
    private const float MinWidth = 128f;
    private const float MaxFieldWidth = 132f;

    public required GraphNode Node { get; init; }

    /// <summary>Null for a type that nothing registers. Its links go to the sides of the header.</summary>
    public required NodeDefinition? Definition { get; init; }

    public required string Title { get; init; }
    public required Vector2 Size { get; init; }
    public required IReadOnlyList<GraphSocket> Sockets { get; init; }
    public required IReadOnlyList<GraphField> Fields { get; init; }

    public Vector2 Min => Node.At();
    public Vector2 Max => Node.At() + Size;

    public GraphSocket? Find(string name, bool flow, bool output)
    {
        foreach (var socket in Sockets)
            if (socket.Name == name && socket.Flow == flow && socket.Output == output) return socket;
        return null;
    }

    /// <summary>Where a link meets the node: its socket, or the side of the header when the node has no such socket.</summary>
    public Vector2 Anchor(string name, bool flow, bool output) =>
        Min + (Find(name, flow, output)?.At ?? new Vector2(output ? Size.X : 0f, HeaderHeight * 0.5f));

    /// <param name="node">The node.</param>
    /// <param name="definition">Its type with the sockets that its options give it, or null when unknown.</param>
    /// <param name="measure">How wide a text is at a size.</param>
    /// <param name="objectName">What to show for an object's id.</param>
    public static GraphNodeBox Build(GraphNode node, NodeDefinition? definition, Func<string, float, float> measure, Func<string, string> objectName)
    {
        var title = definition?.DisplayName ?? node.Type;
        var titleWidth = measure(title, TitleSize) + 2f * Margin + 6f;
        if (definition is null)
            return new GraphNodeBox
            {
                Node = node, Definition = null, Title = title, Size = new Vector2(MathF.Max(MinWidth, titleWidth), HeaderHeight), Sockets = [], Fields = []
            };

        // The plain way in and out sits on the header, so most nodes need no rows for their flow.
        var flowsIn = definition.FlowInputs.Where(f => f != "in").ToList();
        var flowsOut = definition.FlowOutputs.Where(f => f != "out").ToList();
        var fields = new List<(string Name, string Label, bool Option, GraphValueType Type, bool Menu, string Text)>();
        foreach (var option in definition.Options)
        {
            var value = node.Config.TryGetValue(option.Name, out var set) ? set : GraphEdits.ParseJson(option.DefaultJson);
            fields.Add((option.Name, Humanize(option.Name), true, OptionType(option), option.Choices is not null || IsPicked(option.Name), GraphEdits.Shown(value)));
        }
        var optionCount = fields.Count;
        foreach (var input in definition.Inputs)
        {
            var given = node.Inputs.GetValueOrDefault(input.Name);
            var value = given?.Value is { } typed ? GraphEdits.Shown(typed) : input.DefaultJson is { } json ? GraphEdits.Shown(GraphEdits.ParseJson(json)) : "";
            fields.Add((input.Name, Humanize(input.Name), false, input.Type, input.Type == GraphValueType.Object || input.Choices is not null,
                input.Type == GraphValueType.Object ? objectName(value) : value));
        }

        // The labels take one column and the values the other, so the values line up.
        var (labels, values) = (0f, 0f);
        foreach (var field in fields)
        {
            labels = MathF.Max(labels, measure(field.Label, TextSize));
            if (field.Option || node.Inputs.GetValueOrDefault(field.Name)?.Link is null)
                values = MathF.Max(values, Math.Clamp(measure(field.Text, TextSize) + (field.Menu ? 28f : 14f), 44f, MaxFieldWidth));
        }
        var width = MathF.Max(MathF.Max(MinWidth, titleWidth), labels + values + 2f * Margin + 8f);
        foreach (var output in definition.Outputs) width = MathF.Max(width, measure(Humanize(output.Name), TextSize) + 2f * Margin);
        for (var i = 0; i < Math.Min(flowsIn.Count, flowsOut.Count); i++)
            width = MathF.Max(width, measure(Humanize(flowsIn[i]), TextSize) + measure(Humanize(flowsOut[i]), TextSize) + 2f * Margin + 12f);
        width = MathF.Ceiling(width);

        var sockets = new List<GraphSocket>();
        if (definition.FlowInputs.Contains("in")) sockets.Add(new GraphSocket("in", "", true, false, default, new Vector2(0f, HeaderHeight * 0.5f)));
        if (definition.FlowOutputs.Contains("out")) sockets.Add(new GraphSocket("out", "", true, true, default, new Vector2(width, HeaderHeight * 0.5f)));

        var y = HeaderHeight + RowsPadding;
        for (var i = 0; i < Math.Max(flowsIn.Count, flowsOut.Count); i++, y += RowHeight)
        {
            if (i < flowsIn.Count) sockets.Add(new GraphSocket(flowsIn[i], Humanize(flowsIn[i]), true, false, default, new Vector2(0f, y + RowHeight * 0.5f)));
            if (i < flowsOut.Count) sockets.Add(new GraphSocket(flowsOut[i], Humanize(flowsOut[i]), true, true, default, new Vector2(width, y + RowHeight * 0.5f)));
        }

        var placed = new List<GraphField>();
        for (var i = 0; i < optionCount; i++, y += RowHeight) Place(i);
        foreach (var output in definition.Outputs)
        {
            sockets.Add(new GraphSocket(output.Name, Humanize(output.Name), false, true, output.Type, new Vector2(width, y + RowHeight * 0.5f)));
            y += RowHeight;
        }
        for (var i = optionCount; i < fields.Count; i++, y += RowHeight)
        {
            sockets.Add(new GraphSocket(fields[i].Name, fields[i].Label, false, false, fields[i].Type, new Vector2(0f, y + RowHeight * 0.5f)));
            if (node.Inputs.GetValueOrDefault(fields[i].Name)?.Link is null) Place(i);
        }

        var hasRows = y > HeaderHeight + RowsPadding;
        return new GraphNodeBox
        {
            Node = node, Definition = definition, Title = title, Sockets = sockets, Fields = placed,
            Size = new Vector2(width, hasRows ? y + RowsPadding : HeaderHeight)
        };

        void Place(int i)
        {
            var field = fields[i];
            var top = y + (RowHeight - FieldHeight) * 0.5f;
            var left = field.Type == GraphValueType.Bool && !field.Menu ? width - Margin - FieldHeight : Margin + labels + 8f;
            placed.Add(new GraphField(field.Name, field.Label, field.Option, field.Type, field.Menu, field.Text,
                new Vector2(left, top), new Vector2(width - Margin, top + FieldHeight)));
        }
    }

    /// <summary>The options whose values come from the graph or the registered components.</summary>
    private static bool IsPicked(string option) => option is GraphEdits.VariableOption or "component" or "field";

    private static GraphValueType OptionType(NodeOption option) => option.DefaultJson switch
    {
        "true" or "false" => GraphValueType.Bool,
        ['"', ..] => GraphValueType.String,
        ['[', ..] => GraphValueType.Float3,
        var number => number.Contains('.') ? GraphValueType.Float : GraphValueType.Int
    };

    /// <summary>"openAngle" as "Open angle".</summary>
    public static string Humanize(string name)
    {
        if (name.Length == 0) return name;
        var text = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i == 0) text.Append(char.ToUpperInvariant(c));
            else if (char.IsUpper(c) && !char.IsUpper(name[i - 1])) text.Append(' ').Append(char.ToLowerInvariant(c));
            else text.Append(c);
        }
        return text.ToString();
    }
}
