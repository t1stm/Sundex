using Sundex.Components.Panels;
using Sundex.Reactive;
using Sundex.Scripting;

namespace Sundex.Editor.Graphs;

public sealed record GraphVariableRow(string Name, GraphValueType Type, string Value, bool Exposed);

/// <summary>What the graph panel's markup shows and calls.</summary>
public sealed class GraphPanelState
{
    public State<bool> Open { get; } = Rx.State(false);
    public State<string> Title { get; } = Rx.State("");
    public State<float> Height { get; } = Rx.State(360f);
    public State<bool> Maximized { get; } = Rx.State(false);
    public State<string> Problems { get; } = Rx.State("");
    public State<bool> HasErrors { get; } = Rx.State(false);

    /// <summary>What the graph is running on, or empty.</summary>
    public State<string> Running { get; } = Rx.State("");

    public State<bool> ShowVariables { get; } = Rx.State(true);
    public State<IReadOnlyList<GraphVariableRow>> Variables { get; } = Rx.State<IReadOnlyList<GraphVariableRow>>([]);

    /// <summary>The variables' values on the object the graph runs on.</summary>
    public State<IReadOnlyDictionary<string, string>> LiveValues { get; } = Rx.State<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    /// <summary>The canvas, set by the markup each time it's built.</summary>
    public GraphCanvas? Canvas { get; set; }

    /// <summary>The Object inspector's list of graphs, set by the markup each time that part of the inspector is built.</summary>
    public Panel? ObjectGraphs { get; set; }

    /// <summary>The panel's top edge, set by the markup.</summary>
    public DragHandle? ResizeEdge { get; set; }

    public Action<object>? OnGraphMenu { get; set; }
    public Action? OnAddNode { get; set; }
    public Action? OnShowProblem { get; set; }
    public Action? OnClose { get; set; }
    public Action? OnAddVariable { get; set; }
    public Action<string, string>? OnRenameVariable { get; set; }
    public Action<string, object>? OnVariableType { get; set; }
    public Action<string, string>? OnVariableValue { get; set; }
    public Action<string>? OnToggleExposed { get; set; }
    public Action<string>? OnRemoveVariable { get; set; }
    public Action<object>? OnAddToObject { get; set; }

    public static string TypeName(GraphValueType type) => type switch
    {
        GraphValueType.Bool => "Yes or no",
        GraphValueType.Int => "Whole number",
        GraphValueType.Float => "Number",
        GraphValueType.Float2 => "2 numbers",
        GraphValueType.Float3 => "3 numbers",
        GraphValueType.Float4 => "4 numbers",
        GraphValueType.String => "Text",
        _ => "Object"
    };
}
