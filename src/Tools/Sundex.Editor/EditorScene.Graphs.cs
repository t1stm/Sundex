using System.Diagnostics;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Panels;
using Sundex.ECS;
using Sundex.Editor.Graphs;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Scripting;

namespace Sundex.Editor;

// The level's node graphs: the panel with the canvas, and making, renaming and deleting graphs.
public sealed partial class EditorScene
{
    private const float MinGraphHeight = 180f;
    private const double LiveSyncIntervalSeconds = 0.1;
    private static readonly IReadOnlyDictionary<string, string> NoLiveValues = new Dictionary<string, string>();

    // Where each graph was looked at, so switching between graphs and rebuilding the interface keep the place.
    private readonly Dictionary<string, (Vector2 Pan, float Zoom)> _graphViews = [];

    private string? _openGraph;
    private float _graphHeight = 360f;

    // What the canvas shows: the graph's text, which is a new one after every change, and the canvas it was given to.
    private (GraphCanvas Canvas, string Path, string Json)? _shownGraph;
    private bool _frameGraph;
    private bool _wasGraphMaximized;
    private List<GraphProblem> _graphProblems = [];
    private int _shownProblem = -1;
    private ScriptHost? _watchedHost;
    private GraphWatch? _watch;
    private long _lastLiveSync;

    /// <summary>The types of nodes, those of the loaded game assemblies too.</summary>
    internal NodeRegistry Nodes => field ??= CreateNodeRegistry();

    private NodeRegistry CreateNodeRegistry()
    {
        var registry = new NodeRegistry(_componentPlugins.Registry);
        registry.Attach(_componentPlugins);
        registry.Changed += () => _shownGraph = null;
        return registry;
    }

    private void WireGraphCallbacks()
    {
        var graphs = _state.Graphs;
        graphs.OnGraphMenu = anchor => ShowMenuBelow(anchor, GraphMenu());
        graphs.OnAddNode = () =>
        {
            if (graphs.Canvas is not { } canvas) return;
            var middle = new Vector2(canvas.Computed.AbsoluteX + canvas.Computed.Width * 0.5f, canvas.Computed.AbsoluteY + canvas.Computed.Height * 0.4f);
            ShowAddNodeMenu(new AddNodeRequest(middle, canvas.ToGraph(middle), null));
        };
        graphs.OnClose = CloseGraph;
        graphs.OnShowProblem = ShowNextProblem;
        graphs.OnAddVariable = () => EditOpenGraph("Add variable", g => GraphEdits.AddVariable(g, out _));
        graphs.OnRemoveVariable = name => EditOpenGraph($"Remove variable {name}", g => GraphEdits.SetVariable(g, name, null));
        graphs.OnToggleExposed = name => ChangeVariable(name, v => v with { Exposed = !v.Exposed });
        graphs.OnRenameVariable = RenameVariable;
        graphs.OnVariableType = (name, anchor) => ShowMenuBelow(anchor,
        [
            .. Enum.GetValues<GraphValueType>().Select(type => Item(GraphPanelState.TypeName(type),
                () => ChangeVariable(name, v => v with { Type = type, Value = GraphEdits.DefaultOf(type) })))
        ]);
        graphs.OnVariableValue = (name, text) => ChangeVariable(name, v =>
        {
            if (GraphEdits.TryRead(v.Type, text, out var value)) return v with { Value = value };
            _state.StatusMessage.Value = $"\"{text}\" isn't {GraphPanelState.TypeName(v.Type).ToLowerInvariant()}";
            _shownGraph = null;
            return v;
        });
        graphs.OnAddToObject = OpenAddGraphMenu;
    }

    // ---------------------------------------------------------------- panel

    /// <summary>Opens a graph of the level in the canvas.</summary>
    public void OpenGraph(string path)
    {
        if (!ActiveLevel.Graphs.ContainsKey(path)) return;
        KeepGraphView();
        _openGraph = path;
        _shownGraph = null;
        _frameGraph = !_graphViews.ContainsKey(path);
        _state.Graphs.Open.Value = true;
    }

    private void CloseGraph()
    {
        ClearGraphWatch();
        KeepGraphView();
        _openGraph = null;
        _shownGraph = null;
        _state.Graphs.Open.Value = false;
    }

    private void KeepGraphView()
    {
        if (_shownGraph is { } shown) _graphViews[shown.Path] = (shown.Canvas.Pan, shown.Canvas.Zoom);
    }

    /// <summary>Shows the open graph as it is in the level now, whoever changed it. Runs each frame after the layout.</summary>
    private void UpdateGraphPanel()
    {
        var graphs = _state.Graphs;
        SyncObjectGraphsHost();
        if (_openGraph is not { } path)
        {
            ClearGraphWatch();
            return;
        }
        if (!ActiveLevel.Graphs.TryGetValue(path, out var json))
        {
            CloseGraph();
            return;
        }
        graphs.Height.Value = graphs.Maximized.Peek ? GraphRoom : Math.Clamp(_graphHeight, MinGraphHeight, GraphRoom);
        if (graphs.ResizeEdge is { OnDrag: null } edge) edge.OnDrag = ResizeGraphPanel;
        if (_wasGraphMaximized != graphs.Maximized.Peek)
        {
            // The canvas has its new size in the next frame.
            _wasGraphMaximized = graphs.Maximized.Peek;
            _frameGraph = true;
            return;
        }
        if (graphs.Canvas is not { } canvas || canvas.Computed.Width <= 0f) return;

        if (_shownGraph is not { } shown || !ReferenceEquals(shown.Canvas, canvas) || shown.Path != path || !ReferenceEquals(shown.Json, json))
        {
            var isNew = _shownGraph is not { } last || !ReferenceEquals(last.Canvas, canvas) || last.Path != path;
            ShowGraph(canvas, path, json);
            if (isNew)
            {
                if (_graphViews.TryGetValue(path, out var view)) canvas.SetView(view.Pan, view.Zoom);
                canvas.Focus();
            }
        }
        if (_frameGraph) canvas.Frame();
        _frameGraph = false;
        UpdateGraphWatch(canvas, path);
        canvas.Refresh();
        _graphViews[path] = (canvas.Pan, canvas.Zoom);
    }

    private void UpdateGraphWatch(GraphCanvas canvas, string path)
    {
        var graphIndex = -1;
        if (Scripts is not null && ActiveObject is { } active)
            for (var i = 0; i < active.Graphs.Count; i++)
                if (active.Graphs[i].Enabled && active.Graphs[i].Graph == path)
                {
                    graphIndex = i;
                    break;
                }
        if (Scripts is not { } host || ActiveObject is not { } obj || graphIndex < 0)
        {
            ClearGraphWatch();
            return;
        }
        if (!ReferenceEquals(_watchedHost, host) || _watch is null || _watch.ObjectId != obj.Id || _watch.GraphIndex != graphIndex)
        {
            _watchedHost?.StopWatching();
            _watchedHost = host;
            _watch = host.Watch(obj.Id, graphIndex);
            canvas.SecondsSinceRun = _watch.SecondsSinceRun;
            _lastLiveSync = 0;
        }
        else if (canvas.SecondsSinceRun is null)
        {
            canvas.SecondsSinceRun = _watch.SecondsSinceRun;
        }
        if (_lastLiveSync != 0 && Stopwatch.GetElapsedTime(_lastLiveSync).TotalSeconds < LiveSyncIntervalSeconds) return;
        _lastLiveSync = Stopwatch.GetTimestamp();

        var graphs = _state.Graphs;
        graphs.Running.Value = _watch.Error is not null ? $"stopped on {obj.Name}" : _watch.IsRunning ? $"on {obj.Name}" : "";
        if (canvas.Graph is not { Variables.Count: > 0 } graph || (!_watch.IsRunning && _watch.Error is null))
        {
            if (graphs.LiveValues.Peek.Count > 0) graphs.LiveValues.Value = NoLiveValues;
            return;
        }
        var current = graphs.LiveValues.Peek;
        var changed = current.Count != graph.Variables.Count;
        Dictionary<string, string>? next = null;
        foreach (var variable in graph.Variables)
        {
            if (_watch.Variable(variable.Name) is not { } live) continue;
            var shown = variable.Type == GraphValueType.Object ? ObjectLabel(live.ToString()) : live.ToString();
            if (!changed && (!current.TryGetValue(variable.Name, out var had) || had != shown)) changed = true;
            if (!changed) continue;
            if (next is null)
            {
                next = new Dictionary<string, string>(graph.Variables.Count, StringComparer.Ordinal);
                foreach (var earlier in graph.Variables)
                {
                    if (earlier.Name == variable.Name) break;
                    if (current.TryGetValue(earlier.Name, out var kept)) next[earlier.Name] = kept;
                }
            }
            next[variable.Name] = shown;
        }
        if (changed) graphs.LiveValues.Value = next ?? NoLiveValues;
    }

    private void ClearGraphWatch()
    {
        if (_watchedHost is not null)
        {
            _watchedHost.StopWatching();
            _watchedHost = null;
        }
        _watch = null;
        _lastLiveSync = 0;
        if (_state.Graphs.Canvas is { } canvas) canvas.SecondsSinceRun = null;
        if (_state.Graphs.Running.Peek.Length > 0) _state.Graphs.Running.Value = "";
        if (_state.Graphs.LiveValues.Peek.Count > 0) _state.Graphs.LiveValues.Value = NoLiveValues;
    }

    // The height between the title bar and the status bar.
    private float GraphRoom => Runtime.ClientSize.Y - 54f - 42f;

    private void ResizeGraphPanel(float by)
    {
        // Not a change to frame the graph for, as the edge follows the pointer.
        _state.Graphs.Maximized.Value = _wasGraphMaximized = false;
        _graphHeight = Math.Clamp(_state.Graphs.Height.Peek - by, MinGraphHeight, GraphRoom);
    }

    private void ShowGraph(GraphCanvas canvas, string path, string json)
    {
        var graphs = _state.Graphs;
        ScriptGraph graph;
        try
        {
            graph = LevelGraphs.Read(ActiveLevel, path)!;
        }
        catch (JsonException ex)
        {
            _state.StatusMessage.Value = $"{GraphName(path)} can't be read: {ex.Message}";
            CloseGraph();
            return;
        }
        if (canvas.OnEdit is null) WireCanvas(canvas);
        _graphProblems = GraphValidator.Validate(graph, Nodes);
        _shownGraph = (canvas, path, json);
        canvas.Show(graph, _graphProblems);

        var errors = _graphProblems.Count(p => p.IsError);
        graphs.Title.Value = GraphName(path);
        graphs.HasErrors.Value = errors > 0;
        graphs.Problems.Value = _graphProblems.Count switch
        {
            0 => "",
            1 => "1 problem",
            var count => $"{count} problems"
        };
        graphs.Variables.Value =
        [
            .. graph.Variables.Select(v => new GraphVariableRow(v.Name, v.Type,
                v.Type == GraphValueType.Object ? ObjectLabel(GraphEdits.Shown(v.Value ?? default)) : GraphEdits.Shown(v.Value ?? GraphEdits.DefaultOf(v.Type)), v.Exposed))
        ];
    }

    private void WireCanvas(GraphCanvas canvas)
    {
        canvas.Registry = Nodes;
        canvas.ObjectName = ObjectLabel;
        canvas.OnEdit = (description, graph) => EditOpenGraph(description, _ => graph);
        canvas.OnAddRequested = ShowAddNodeMenu;
        canvas.OnPick = PickFieldValue;
        canvas.OnMenu = ShowCanvasMenu;
        canvas.OnRefused = why => ShowToast(why, ToastSeverity.Warning);
    }

    private void ShowNextProblem()
    {
        if (_graphProblems.Count == 0 || _state.Graphs.Canvas is not { } canvas) return;
        _shownProblem = (_shownProblem + 1) % _graphProblems.Count;
        var problem = _graphProblems[_shownProblem];
        if (problem.NodeId is { } id && canvas.Graph?.FindNode(id) is not null)
        {
            canvas.Select([id]);
            canvas.Frame();
        }
        else
        {
            ShowToast(problem.Message, problem.IsError ? ToastSeverity.Error : ToastSeverity.Warning);
        }
        canvas.Focus();
    }

    private void FocusGraphCanvas()
    {
        if (_openGraph is not null) _state.Graphs.Canvas?.Focus();
    }

    // ---------------------------------------------------------------- edits

    private void EditOpenGraph(string description, Func<ScriptGraph, ScriptGraph> edit)
    {
        if (_openGraph is not { } path || LevelGraphs.Read(ActiveLevel, path) is not { } graph) return;
        var next = edit(graph);
        if (ReferenceEquals(next, graph)) return;
        PushGraphEdit(PutGraph(path, description, next));
    }

    /// <summary>Puts a graph into the level and returns the step that undoes it.</summary>
    private GraphFileCommand PutGraph(string path, string description, ScriptGraph graph)
    {
        var before = ActiveLevel.Graphs.GetValueOrDefault(path);
        LevelGraphs.Write(ActiveLevel, path, graph);
        return new GraphFileCommand(_runtime, path, description, before, ActiveLevel.Graphs[path]);
    }

    private void PushGraphEdit(IUndoCommand command)
    {
        _undo.Push(command);
        SyncUndoAndChunksUi();
    }

    private void ChangeVariable(string name, Func<GraphVariable, GraphVariable> change) => EditOpenGraph($"Change variable {name}", graph =>
        graph.Variables.Find(v => v.Name == name) is { } variable && change(variable) is var next && !ReferenceEquals(next, variable)
            ? GraphEdits.SetVariable(graph, name, next)
            : graph);

    // Objects keep the values they gave the variable under its old name.
    private void RenameVariable(string name, string to)
    {
        to = to.Trim();
        if (to == name || _openGraph is not { } path || LevelGraphs.Read(ActiveLevel, path) is not { } graph) return;
        _shownGraph = null; // Puts the old name back into the field when this one can't be used.
        if (to.Length == 0 || graph.Variables.Exists(v => v.Name == to))
        {
            _state.StatusMessage.Value = to.Length == 0 ? "A variable needs a name" : $"There's already a variable {to}";
            return;
        }
        var description = $"Rename variable {name}";
        var edits = new List<IUndoCommand>
        {
            PutGraph(path, description, GraphEdits.SetVariable(graph, name, graph.Variables.Find(v => v.Name == name)! with { Name = to }))
        };
        RenameOnObjects(edits, description, path, name, to);
        PushGraphEdit(new CompositeUndoCommand(description, edits));
    }

    private void RenameOnObjects(List<IUndoCommand> edits, string description, string path, string name, string to) =>
        AddGraphRefEdit(edits, description, reference => reference.Graph != path || !reference.Variables.TryGetValue(name, out var value)
            ? reference
            : reference with { Variables = reference.Variables.Where(v => v.Key != name).Append(new KeyValuePair<string, JsonElement>(to, value)).ToDictionary() });

    /// <summary>Changes the graphs of every object, and adds the step that undoes it to <paramref name="edits" />. Null takes a graph off.</summary>
    private void AddGraphRefEdit(List<IUndoCommand> edits, string description, Func<LevelGraphRef, LevelGraphRef?> change)
    {
        var changes = new List<ObjectChange>();
        foreach (var obj in ActiveLevel.Objects.ToArray())
        {
            if (obj.Graphs.Count == 0) continue;
            var next = obj.Graphs.Select(change).OfType<LevelGraphRef>().ToArray();
            if (next.Length == obj.Graphs.Count && next.Zip(obj.Graphs).All(p => ReferenceEquals(p.First, p.Second))) continue;
            changes.Add(ApplyObjectGraphs(obj, next));
        }
        if (changes.Count > 0) edits.Add(new ObjectsEditCommand(_runtime, description, changes));
        RebuildObjectGraphs();
    }

    private ObjectChange ApplyObjectGraphs(LevelObject obj, IReadOnlyList<LevelGraphRef> graphs)
    {
        var updated = obj with { Graphs = graphs };
        _runtime.UpdateObject(updated);
        RecordPrefabOverrideIfLinked(updated);
        return new ObjectChange(obj.Id, obj, updated, _runtime.IndexOf(obj.Id));
    }

    // ---------------------------------------------------------------- graphs of the level

    /// <summary>A graph's name: its file's, which is unique in the level.</summary>
    internal static string GraphName(string path) =>
        path[(path.LastIndexOf('/') + 1)..].Replace(ScriptGraph.FileExtension, "", StringComparison.OrdinalIgnoreCase);

    /// <summary>The path for a graph with the name. Characters that a file name can't have become dashes.</summary>
    internal static string GraphPath(string name)
    {
        name = GraphName(name.Trim());
        var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' or '.' ? c : '-')).Trim(' ', '.');
        return $"{ScriptGraph.DirectoryName}/{(safe.Length == 0 ? "graph" : safe)}{ScriptGraph.FileExtension}";
    }

    /// <summary>Asks for a name and makes an empty graph with it.</summary>
    private void AskForNewGraph(Action<string> onMade) => EditorDialogs.ShowTextPrompt(_ui, _overlay, "New graph", "Name", FreeGraphName("graph"), "Create", name =>
    {
        var path = GraphPath(name);
        if (ActiveLevel.Graphs.ContainsKey(path))
        {
            ShowToast($"The level already has a graph {GraphName(path)}", ToastSeverity.Warning);
            return;
        }
        PushGraphEdit(PutGraph(path, $"Add graph {GraphName(path)}", new ScriptGraph { Name = GraphName(path) }));
        RefreshContentBrowser();
        onMade(path);
    });

    private string FreeGraphName(string name) => GraphEdits.FreeId([.. ActiveLevel.Graphs.Keys.Select(GraphName)], name);

    private void DuplicateGraph(string path)
    {
        if (LevelGraphs.Read(ActiveLevel, path) is not { } graph) return;
        var copy = GraphPath(FreeGraphName(GraphName(path)));
        PushGraphEdit(PutGraph(copy, $"Duplicate graph {GraphName(path)}", graph with { Name = GraphName(copy) }));
        RefreshContentBrowser();
        OpenGraph(copy);
    }

    private void AskToRenameGraph(string path) => EditorDialogs.ShowTextPrompt(_ui, _overlay, "Rename graph", "Name", GraphName(path), "Rename", name =>
    {
        var to = GraphPath(name);
        if (to == path) return;
        if (ActiveLevel.Graphs.ContainsKey(to))
        {
            ShowToast($"The level already has a graph {GraphName(to)}", ToastSeverity.Warning);
            return;
        }
        PushGraphEdit(RenameGraph(path, to));
        RefreshContentBrowser();
    });

    /// <summary>Moves a graph to another path and points the objects that run it there.</summary>
    private CompositeUndoCommand RenameGraph(string path, string to)
    {
        var description = $"Rename graph {GraphName(path)}";
        var graph = LevelGraphs.Read(ActiveLevel, path)!;
        var edits = new List<IUndoCommand> { PutGraph(to, description, graph with { Name = GraphName(to) }), RemoveGraph(path, description) };
        AddGraphRefEdit(edits, description, reference => reference.Graph == path ? reference with { Graph = to } : reference);
        if (_graphViews.Remove(path, out var view)) _graphViews[to] = view;
        if (_openGraph == path) _openGraph = to;
        return new CompositeUndoCommand(description, edits);
    }

    /// <summary>Deletes a graph and takes it off the objects that run it.</summary>
    private CompositeUndoCommand DeleteGraph(string path)
    {
        var description = $"Delete graph {GraphName(path)}";
        var edits = new List<IUndoCommand>();
        AddGraphRefEdit(edits, description, reference => reference.Graph == path ? null : reference);
        edits.Add(RemoveGraph(path, description));
        return new CompositeUndoCommand(description, edits);
    }

    private GraphFileCommand RemoveGraph(string path, string description)
    {
        ActiveLevel.Graphs.Remove(path, out var before);
        return new GraphFileCommand(_runtime, path, description, before, null);
    }

    private int GraphUsers(string path) => ActiveLevel.Objects.Count(o => o.Graphs.Any(g => g.Graph == path));

    private void AskToDeleteGraph(string path)
    {
        var users = GraphUsers(path);
        if (users == 0) Delete();
        else
            EditorDialogs.ShowChoice(_ui, _overlay, $"Delete {GraphName(path)}?",
                users == 1 ? "1 object runs it, and won't after this." : $"{users} objects run it, and won't after this.", "Delete", Delete, danger: true);

        void Delete()
        {
            PushGraphEdit(DeleteGraph(path));
            RefreshContentBrowser();
        }
    }

    private List<SearchItem> GraphItems(Action<string> onPick)
    {
        var items = new List<SearchItem>();
        foreach (var path in ActiveLevel.Graphs.Keys)
        {
            var users = GraphUsers(path);
            items.Add(new SearchItem(GraphName(path), () => onPick(path), Hint: DescribeGraph(path) is { Length: > 0 } text ? text
                : users == 1 ? "1 object runs it" : $"{users} objects run it"));
        }
        foreach (var path in LevelGraphs.BuiltIn)
            if (!ActiveLevel.Graphs.ContainsKey(path))
                items.Add(new SearchItem(GraphName(path), () =>
                {
                    LevelGraphs.AddBuiltIn(ActiveLevel, path);
                    PushGraphEdit(new GraphFileCommand(_runtime, path, $"Add graph {GraphName(path)}", null, ActiveLevel.Graphs[path]));
                    RefreshContentBrowser();
                    onPick(path);
                }, "Ready-made"));
        items.Add(new SearchItem("New graph…", () => AskForNewGraph(onPick), "New"));
        return items;
    }

    private string DescribeGraph(string path)
    {
        try
        {
            return LevelGraphs.Read(ActiveLevel, path)?.Description ?? "";
        }
        catch (JsonException)
        {
            return "This file can't be read";
        }
    }

    /// <summary>Lists the graphs to open, and makes new ones.</summary>
    private void ShowGraphList(Vector2 at) => SearchMenu.Show(_ui, _overlay, at, "Find a graph", GraphItems(OpenGraph));

    private IReadOnlyList<MenuItemSpec> GraphMenu(string? target = null)
    {
        var path = target ?? _openGraph!;
        var users = ActiveLevel.Objects.Where(o => o.Graphs.Any(g => g.Graph == path)).Select(o => o.Id).ToList();
        var items = new List<MenuItemSpec>
        {
            Item("Open another graph…", () => ShowGraphList(_lastPointer.Position)),
            Item("New graph…", () => AskForNewGraph(OpenGraph)),
            MenuItemSpec.Separator,
            Item("Rename…", () => AskToRenameGraph(path)),
            Item("Description…", () => EditorDialogs.ShowTextPrompt(_ui, _overlay, "What the graph does", "Description",
                LevelGraphs.Read(ActiveLevel, path)!.Description, "Save", text =>
                {
                    if (LevelGraphs.Read(ActiveLevel, path) is { } graph)
                        PushGraphEdit(PutGraph(path, "Describe graph", graph with { Description = text.Trim() }));
                })),
            Item("Duplicate", () => DuplicateGraph(path)),
            Item("Arrange nodes", ArrangeOpenGraph, enabled: path == _openGraph),
            Item("Delete…", () => AskToDeleteGraph(path)),
            MenuItemSpec.Separator,
            Item(users.Count == 1 ? "Select the object that runs it" : $"Select the {users.Count} objects that run it", () => SetSelection(users), enabled: users.Count > 0)
        };
        if (ActiveObject is { } active && active.Graphs.All(g => g.Graph != path))
            items.Add(Item($"Add to {active.Name}", () => AddGraphToSelection(path)));
        return items;
    }

    private void ArrangeOpenGraph()
    {
        if (_state.Graphs.Canvas is not { } canvas) return;
        EditOpenGraph("Arrange nodes", g => GraphEdits.Arrange(g, node => canvas.SizeOf(g, node)));
        canvas.Select([]);
        _frameGraph = true;
        KeepGraphView();
        _graphViews.Remove(_openGraph!);
        _shownGraph = null;
    }

    // ---------------------------------------------------------------- canvas menus

    private void ShowAddNodeMenu(AddNodeRequest request)
    {
        if (_openGraph is not { } path || LevelGraphs.Read(ActiveLevel, path) is not { } graph) return;
        var items = new List<SearchItem>();
        foreach (var definition in Nodes.Definitions)
        {
            var added = GraphEdits.Add(graph, definition, request.Position - new Vector2(0f, GraphNodeBox.HeaderHeight * 0.5f), out var id);
            if (request.From is { } from)
            {
                if (!GraphLinks.TryLinkNew(Nodes, added, from, id, out var linked)) continue;
                added = linked;
            }
            items.Add(new SearchItem(definition.DisplayName, () =>
            {
                EditOpenGraph($"Add {definition.DisplayName}", _ => added);
                _state.Graphs.Canvas?.Select([id]);
            }, definition.Category, definition.Description, definition.Type, GraphColors.OfCategory(definition.Type)));
        }
        SearchMenu.Show(_ui, _overlay, request.Pointer, request.From is null ? "Add a node" : "Add a linked node", items, FocusGraphCanvas);
    }

    private void ShowCanvasMenu(Vector2 at, string? node, GraphSocket? socket, GraphCanvas.Wire? wire)
    {
        if (_state.Graphs.Canvas is not { Graph: { } graph } canvas) return;
        if (wire is { } link)
        {
            ContextMenu.ShowAt(_ui, _overlay, at.X, at.Y,
            [
                Item("Cut link", () =>
                {
                    EditOpenGraph("Cut link", g => link.Flow
                        ? GraphEdits.Disconnect(g, link.From, link.Output, true, true)
                        : GraphEdits.Disconnect(g, link.To, link.Input, false, false));
                    canvas.Focus();
                })
            ]);
            return;
        }
        if (node is null) return;
        if (socket is { } end)
        {
            ContextMenu.ShowAt(_ui, _overlay, at.X, at.Y,
                [new MenuItemSpec("Cut links", () =>
                {
                    EditOpenGraph("Cut links", g => GraphEdits.Disconnect(g, node, end.Name, end.Flow, end.Output));
                    canvas.Focus();
                }, "Alt+click")]);
            return;
        }
        var comment = graph.FindNode(node)!.Comment;
        ContextMenu.ShowAt(_ui, _overlay, at.X, at.Y,
        [
            Item("Copy", () => { canvas.CopySelection(); canvas.Focus(); }, EditorKeys.Copy),
            Item("Duplicate", () => { canvas.DuplicateSelection(); canvas.Focus(); }, EditorKeys.Duplicate),
            Item("Delete", () => { canvas.DeleteSelection(); canvas.Focus(); }, EditorKeys.Delete),
            MenuItemSpec.Separator,
            Item(comment is null ? "Comment…" : "Change comment…", () => EditorDialogs.ShowTextPrompt(_ui, _overlay, "Comment", "Comment", comment ?? "", "Save",
                text => { EditOpenGraph("Comment node", g => GraphEdits.SetComment(g, node, text)); canvas.Focus(); })),
            Item("Remove comment", () => { EditOpenGraph("Remove comment", g => GraphEdits.SetComment(g, node, null)); canvas.Focus(); }, enabled: comment is not null)
        ]);
    }

    private void PickFieldValue(GraphNode node, GraphField field, Vector2 at)
    {
        if (_state.Graphs.Canvas is not { Graph: { } graph } canvas || Nodes.Resolve(graph, node) is not { } definition) return;
        if (field.Type == GraphValueType.Object)
        {
            PickObject(at, id => canvas.SetField(node.Id, field, GraphEdits.Text(id)));
            return;
        }

        IEnumerable<string>? choices = field.Option
            ? field.Name switch
            {
                GraphEdits.VariableOption => graph.Variables.Select(v => v.Name),
                "component" => ComponentRegistry.GetSortedSchemas().Select(s => s.TypeId),
                "field" => ComponentRegistry.GetSchema(GraphEdits.Shown(node.Config.GetValueOrDefault("component")))?.Fields.SelectMany(f => FieldPaths(f, "")) ?? [],
                _ => definition.Options.FirstOrDefault(o => o.Name == field.Name)?.Choices
            }
            : definition.Inputs.FirstOrDefault(s => s.Name == field.Name)?.Choices;
        var items = (choices ?? []).Select(choice => new SearchItem(choice, () => Set(choice))).ToList();
        if (field is { Option: true, Name: GraphEdits.VariableOption })
            items.Add(new SearchItem("New variable…", () => EditorDialogs.ShowTextPrompt(_ui, _overlay, "New variable", "Name", "value", "Create", name =>
                EditOpenGraph($"Add variable {name}", g =>
                {
                    name = GraphEdits.FreeId([.. g.Variables.Select(v => v.Name)], name.Trim());
                    var made = new GraphVariable { Name = name, Value = GraphEdits.DefaultOf(GraphValueType.Float), Exposed = true };
                    return GraphEdits.SetOption(g with { Variables = [.. g.Variables, made] }, node.Id, field.Name, GraphEdits.Text(name));
                })), "New"));
        // A few choices are quicker to read than to search.
        if (items.Count <= 8) ContextMenu.ShowAt(_ui, _overlay, at.X - 2f, at.Y, [.. items.Select(i => new MenuItemSpec(i.Label, () => { i.Pick(); canvas.Focus(); }))]);
        else SearchMenu.Show(_ui, _overlay, at, field.Label, items, FocusGraphCanvas);

        // The option may be a number whose choices are given as text.
        void Set(string choice) => canvas.SetField(node.Id, field, GraphEdits.TryRead(field.Type, choice, out var value) ? value : GraphEdits.Text(choice));
    }

    private static IEnumerable<string> FieldPaths(ComponentFieldSchema field, string prefix) =>
        field is { Kind: ComponentFieldKind.Struct, NestedFields: { } nested }
            ? nested.SelectMany(f => FieldPaths(f, $"{prefix}{field.JsonName}."))
            : [prefix + field.JsonName];

    /// <summary>Offers the object the graph is on, the selected ones, and then every one in the level.</summary>
    private void PickObject(Vector2 at, Action<string> onPick)
    {
        var items = new List<SearchItem> { new("This object", () => onPick(""), Hint: "The object that the graph is on") };
        foreach (var id in _selection)
            if (_runtime.FindObject(id) is { } live) items.Add(ForObject(live.Data.Id, live.Data.Name, "Selected"));
        foreach (var volume in ActiveLevel.Volumes) items.Add(ForObject(volume.Id, volume.Name, "Volumes"));
        foreach (var obj in ActiveLevel.Objects) items.Add(ForObject(obj.Id, obj.Name, "Objects"));
        SearchMenu.Show(_ui, _overlay, at, "Find an object", items);

        SearchItem ForObject(Guid id, string name, string group) => new(name, () => onPick(id.ToString()), group, Words: id.ToString());
    }

    private string ObjectLabel(string id)
    {
        if (id.Length == 0) return "This object";
        if (!Guid.TryParse(id, out var guid)) return id;
        return _runtime.FindObject(guid)?.Data.Name ?? ActiveLevel.FindVolume(guid)?.Name ?? "Missing object";
    }
}
