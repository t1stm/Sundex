using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Editor.Graphs;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Scripting;

namespace Sundex.Editor;

// The Graphs section of the Object inspector: which graphs run on the object and with what start values.
public sealed partial class EditorScene
{
    // The host the cards were last built into, as for the components.
    private Panel? _objectGraphsBuiltInto;

    private void SyncObjectGraphsHost()
    {
        if (!ReferenceEquals(_state.Graphs.ObjectGraphs, _objectGraphsBuiltInto)) RebuildObjectGraphs();
    }

    private void OpenAddGraphMenu(object anchor)
    {
        if (ActiveObject is null || anchor is not UIElement element) return;
        SearchMenu.Show(_ui, _overlay, new Vector2(element.Computed.AbsoluteX, element.Computed.AbsoluteY + element.Computed.Height), "Add a graph",
            GraphItems(path =>
            {
                AddGraphToSelection(path);
                // A new graph has nothing in it yet, so it's opened to fill.
                if (LevelGraphs.Read(ActiveLevel, path) is { Nodes.Count: 0 }) OpenGraph(path);
            }));
    }

    // A graph dragged from the assets onto an object of the scene runs on it.
    private void DropGraph(string path, Vector2 pointer)
    {
        var (origin, direction) = EditorCamera.BuildPickRay(pointer, Runtime.ClientSize, _camera);
        if (!PickObject(origin, direction, out var id))
        {
            _state.StatusMessage.Value = "Drop a graph on the object that should run it";
            return;
        }
        if (!_selection.Contains(id)) SetSelection([id]);
        AddGraphToSelection(path);
    }

    private void AddGraphToSelection(string path)
    {
        var changes = new List<ObjectChange>();
        foreach (var id in _selection)
            if (_runtime.FindObject(id)?.Data is { } obj)
                changes.Add(ApplyObjectGraphs(obj, [.. obj.Graphs, new LevelGraphRef { Graph = path }]));
        PushObjectChanges(changes.Count == 1 ? $"Add graph {GraphName(path)}" : $"Add graph {GraphName(path)} to {changes.Count} objects", changes);
        RebuildObjectGraphs();
    }

    private void EditActiveGraphs(string description, Func<IReadOnlyList<LevelGraphRef>, IReadOnlyList<LevelGraphRef>> edit, bool rebuild = true)
    {
        if (ActiveObject is not { } obj) return;
        PushObjectChanges(description, [ApplyObjectGraphs(obj, edit(obj.Graphs))]);
        if (rebuild) RebuildObjectGraphs();
    }

    private void RebuildObjectGraphs()
    {
        var host = _objectGraphsBuiltInto = _state.Graphs.ObjectGraphs;
        if (host is null) return;
        while (host.Children.Count > 0) host.RemoveChild(host.Children[^1]);
        if (ActiveObject is { } obj)
            for (var i = 0; i < obj.Graphs.Count; i++) host.AddChild(BuildGraphCard(obj.Graphs, i));
        host.DrawTo(_ui);
        host.InvalidateMeasure();
    }

    private FlexPanel BuildGraphCard(IReadOnlyList<LevelGraphRef> graphs, int index)
    {
        var reference = graphs[index];
        var name = GraphName(reference.Graph);
        ScriptGraph? graph = null;
        var trouble = "";
        try
        {
            graph = LevelGraphs.Read(ActiveLevel, reference.Graph);
            if (graph is null) trouble = $"The level has no {reference.Graph}";
            else if (GraphValidator.Validate(graph, Nodes).Find(p => p.IsError) is { } problem) trouble = problem.Message;
        }
        catch (JsonException)
        {
            trouble = "The file can't be read";
        }

        var card = new FlexPanel(_ui) { Direction = LayoutDirection.Vertical, Classes = trouble.Length > 0 ? ["component-card", "component-card-unloaded"] : ["component-card"] };
        var open = new Button(_ui, new Label(_ui, name) { Classes = ["component-title"] })
        {
            Classes = ["graph-open"], Direction = LayoutDirection.Horizontal, OnClick = _ => OpenGraph(reference.Graph)
        };
        open.Children = [new Label(_ui, EditorIcons.Graph) { Classes = ["icon"] }, open.Label];
        var head = new FlexPanel(_ui) { Direction = LayoutDirection.Horizontal, Classes = ["component-head"], Children = [open] };
        if (index > 0) head.AddChild(CardButton(EditorIcons.Forward, () => EditActiveGraphs($"Reorder graph {name}", g => Moved(g, index, index - 1))));
        var enabled = new Switch(_ui) { Value = reference.Enabled };
        enabled.OnValueChanged = s => EditActiveGraphs(s.Value ? $"Switch on graph {name}" : $"Switch off graph {name}",
            g => With(g, index, g[index] with { Enabled = s.Value }));
        head.AddChild(enabled);
        head.AddChild(CardButton(EditorIcons.Close, () => EditActiveGraphs($"Remove graph {name}", g => [.. g.Where((_, i) => i != index)])));
        card.AddChild(head);

        if (trouble.Length > 0) card.AddChild(new Label(_ui, trouble) { Classes = ["hint"] });
        if (graph is null) return card;
        if (graph.Description.Length > 0) card.AddChild(new Label(_ui, graph.Description) { Classes = ["hint"] });
        foreach (var variable in graph.Variables)
            if (variable.Exposed) card.AddChild(BuildVariableRow(reference, index, name, variable));
        card.SetClass("graph-off", !reference.Enabled);
        return card;
    }

    private FlexPanel BuildVariableRow(LevelGraphRef reference, int index, string graphName, GraphVariable variable)
    {
        var isSet = reference.Variables.TryGetValue(variable.Name, out var own);
        var value = isSet ? own : variable.Value ?? GraphEdits.DefaultOf(variable.Type);
        UIElement control;
        switch (variable.Type)
        {
            case GraphValueType.Bool:
                control = new Switch(_ui) { Value = value.ValueKind == JsonValueKind.True, OnValueChanged = s => Set(JsonSerializer.SerializeToElement(s.Value)) };
                break;
            case GraphValueType.Int or GraphValueType.Float:
                control = new ScrubField(_ui)
                {
                    Step = variable.Type == GraphValueType.Int ? 1 : 0.1, Value = value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0, Classes = ["prop-num"],
                    OnValueChanged = n =>
                    {
                        if (n is not NumericInput { Value: { } number }) return;
                        Set(variable.Type == GraphValueType.Int
                            ? JsonSerializer.SerializeToElement((int)Math.Round(number))
                            : JsonSerializer.SerializeToElement((float)number), rebuild: false);
                    }
                };
                break;
            case GraphValueType.Object:
                control = new Button(_ui, ObjectLabel(GraphEdits.Shown(value)))
                {
                    Classes = ["prop-choice"],
                    OnClick = b => PickObject(new Vector2(b.Computed.AbsoluteX, b.Computed.AbsoluteY + b.Computed.Height), id => Set(GraphEdits.Text(id)))
                };
                break;
            default:
                control = new TextInput(_ui)
                {
                    Value = GraphEdits.Shown(value), Classes = ["prop-text"],
                    OnCommit = t =>
                    {
                        if (GraphEdits.TryRead(variable.Type, t.Value.ToString(), out var typed)) Set(typed);
                        else RebuildObjectGraphs();
                    }
                };
                break;
        }
        var row = FieldRow(GraphNodeBox.Humanize(variable.Name), control);
        if (isSet) row.AddChild(CardButton(EditorIcons.Undo, () => Set(null)));
        return row;

        void Set(JsonElement? next, bool rebuild = true) => EditActiveGraphs($"Set {variable.Name} of {graphName}", graphs =>
        {
            var variables = new Dictionary<string, JsonElement>(graphs[index].Variables);
            if (next is { } json) variables[variable.Name] = json;
            else variables.Remove(variable.Name);
            return With(graphs, index, graphs[index] with { Variables = variables });
        }, rebuild);
    }

    private Button CardButton(string icon, Action onClick) =>
        new(_ui, new Label(_ui, icon) { Classes = ["icon"] }) { Classes = ["tree-flag"], OnClick = _ => onClick() };

    private static LevelGraphRef[] With(IReadOnlyList<LevelGraphRef> graphs, int index, LevelGraphRef next) =>
        [.. graphs.Select((g, i) => i == index ? next : g)];

    private static List<LevelGraphRef> Moved(IReadOnlyList<LevelGraphRef> graphs, int from, int to)
    {
        var list = graphs.ToList();
        (list[from], list[to]) = (list[to], list[from]);
        return list;
    }
}
