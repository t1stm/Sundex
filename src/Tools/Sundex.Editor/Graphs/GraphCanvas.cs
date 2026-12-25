using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Inputs;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Engine;
using Sundex.Engine.Input;
using Sundex.Engine.Text;
using Sundex.Scripting;

namespace Sundex.Editor.Graphs;

/// <summary>One end of a link that is being drawn.</summary>
public readonly record struct LinkEnd(string Node, string Socket, bool Flow, bool Output, GraphValueType Type);

/// <summary>Where a node is to be added: at <see cref="Position" /> in the graph, linked to <see cref="From" /> when a link was dropped there.</summary>
public readonly record struct AddNodeRequest(Vector2 Pointer, Vector2 Position, LinkEnd? From);

/// <summary>
///     Draws a node graph and turns the pointer and the keys into edits of it. The whole graph is a few batches in the
///     graph's own units: panning and zooming only move them, and they are filled again when the graph changes.
/// </summary>
[MarkupTag("graph-canvas")]
public sealed class GraphCanvas : Panel
{
    private const float MinZoom = 0.2f;
    private const float MinFrameZoom = 0.72f;
    private const float MaxZoom = 2f;
    private const float DragSlop = 4f;
    private const float SocketReach = 13f;
    private const float CommentGap = 7f;
    private const float ProblemLineHeight = 14f;
    private const float ProblemGap = 4f;
    private const float MinProblemWidth = 180f;
    private const float GlowSeconds = 1.2f;
    private const float GridStep = 24f;

    private readonly ShapeBatch _grid = new();
    private readonly ShapeBatch _wireShapes = new();
    private readonly List<Layer> _layers = [];
    private readonly ShapeBatch _overlay = new();
    private readonly TextInput _editor;

    private readonly List<GraphNodeBox> _boxes = [];
    private readonly List<(Vector2 Min, Vector2 Max)> _extents = [];
    private readonly Dictionary<string, GraphNodeBox> _boxOf = [];
    private readonly Dictionary<GraphNode, GraphNodeBox> _boxCache = new(ReferenceEqualityComparer.Instance);
    private List<GraphVariable>? _boxCacheVariables;
    private readonly List<int> _layerOf = [];
    private readonly List<Wire> _wires = [];
    private readonly HashSet<(string Node, string Socket, bool Flow, bool Output)> _linkedSockets = [];
    private readonly ILookup<string, GraphProblem> _none = Array.Empty<GraphProblem>().ToLookup(p => "");
    private ILookup<string, GraphProblem> _problems;

    // What is shown, which is ahead of the level's graph while nodes are dragged.
    private ScriptGraph? _graph;
    private HashSet<string> _selection = [];
    private bool _stale;
    private bool _moved;
    private Vector4i? _outerClip;
    private (float X, float Y, float Width, float Height) _placedAt;

    private Gesture _gesture;
    private Vector2 _pressedAt;
    private Vector2 _pointer;
    private ScriptGraph? _beforeGesture;
    private string? _pressedNode;
    private GraphField? _pressedField;
    private bool _dragged;
    private LinkEnd _linkFrom;
    private int _rightPress = -1;
    private bool _rightPanned;
    private bool _panning;
    private KeyboardInput _keys;
    private (string Node, GraphField Field)? _editing;

    public GraphCanvas(UIContext context) : base(context)
    {
        _problems = _none;
        Focusable = true;
        _editor = new TextInput(context) { Classes = ["graph-field"], Visible = false };
        _editor.OnCommit = _ => CommitField();
        _editor.OnBlur = _ => CommitField();
        _editor.OnKey = args =>
        {
            if (args.Key is Keys.Enter or Keys.KeyPadEnter)
            {
                CommitField();
                Context.Focus(this);
                return true;
            }
            if (args.Key != Keys.Escape) return false;
            _editing = null;
            Context.Focus(this);
            _editor.Visible = false;
            return true;
        };
        Children = [_editor];
    }

    private enum Gesture : byte
    {
        None,
        Node,
        Box,
        Link
    }

    public override string Tag => "graph-canvas";

    public NodeRegistry? Registry { get; set; }

    /// <summary>What to show for an object's id.</summary>
    public Func<string, string> ObjectName { get; set; } = id => id.Length == 0 ? "This object" : id;

    /// <summary>An edit made on the canvas, with what to call it in the undo history.</summary>
    public Action<string, ScriptGraph>? OnEdit { get; set; }

    public Action<AddNodeRequest>? OnAddRequested { get; set; }

    /// <summary>A click on a value that is picked from a list.</summary>
    internal Action<GraphNode, GraphField, Vector2>? OnPick { get; set; }

    /// <summary>A right click on a node, a socket or a link.</summary>
    internal Action<Vector2, string?, GraphSocket?, Wire?>? OnMenu { get; set; }

    /// <summary>How long ago a node of the running graph ran, or null.</summary>
    public Func<string, float?>? SecondsSinceRun { get; set; }

    /// <summary>What an edit couldn't do and why.</summary>
    public Action<string>? OnRefused { get; set; }

    public IReadOnlySet<string> Selection => _selection;
    public ScriptGraph? Graph => _graph;
    public float Zoom { get; private set; } = 1f;

    /// <summary>Where the graph's origin is, from the canvas's top left corner.</summary>
    public Vector2 Pan { get; private set; }

    private Vector2 Origin => new(Computed.AbsoluteX, Computed.AbsoluteY);
    private bool Shift => _keys.IsKeyDown(Keys.LeftShift) || _keys.IsKeyDown(Keys.RightShift);
    private bool Control => _keys.IsKeyDown(Keys.LeftControl) || _keys.IsKeyDown(Keys.RightControl);
    private bool Alt => _keys.IsKeyDown(Keys.LeftAlt) || _keys.IsKeyDown(Keys.RightAlt);

    public Vector2 ToGraph(Vector2 screen) => (screen - Origin - Pan) / Zoom;
    public Vector2 ToScreen(Vector2 point) => Origin + Pan + point * Zoom;

    /// <summary>Shows a graph, or the changed one. The selection and the view stay.</summary>
    public void Show(ScriptGraph? graph, IReadOnlyList<GraphProblem> problems)
    {
        // An undo while nodes are dragged ends the drag.
        if (_gesture is Gesture.Node or Gesture.Link && !ReferenceEquals(graph, _graph)) _gesture = Gesture.None;
        if (!ReferenceEquals(graph, _graph)) _boxCache.Clear();
        _graph = graph;
        _problems = problems.Count == 0 ? _none : problems.ToLookup(p => p.NodeId ?? "");
        _selection.RemoveWhere(id => graph?.FindNode(id) is null);
        _stale = true;
    }

    public void SetView(Vector2 pan, float zoom)
    {
        CloseField();
        (Pan, Zoom) = (pan, Math.Clamp(zoom, MinZoom, MaxZoom));
        _moved = true;
    }

    public void Select(IEnumerable<string> ids)
    {
        _selection = [.. ids];
        _stale = true;
    }

    public void Focus() => Context.Focus(this);

    /// <summary>Shows the selected nodes, or the whole graph when none is.</summary>
    public void Frame()
    {
        if (_stale) Rebuild();
        if (_boxes.Count == 0 || Computed.Width <= 0f)
        {
            SetView(new Vector2(40f, 40f), 1f);
            return;
        }
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var box in _boxes)
        {
            if (_selection.Count > 0 && !_selection.Contains(box.Node.Id)) continue;
            var (boxMin, boxMax) = Extent(box);
            min = Vector2.ComponentMin(min, boxMin);
            max = Vector2.ComponentMax(max, boxMax);
        }
        var room = new Vector2(Computed.Width, Computed.Height);
        var size = Vector2.ComponentMax(max - min, Vector2.One);
        var fit = MathF.Min((room.X - 60f) / size.X, (room.Y - 60f) / size.Y);
        var zoom = Math.Clamp(fit, MinFrameZoom, 1f);
        var pan = (room - (min + max) * zoom) * 0.5f;
        // When the graph doesn't fit at a readable size, show its start rather than cutting off both sides.
        if (size.X * zoom > room.X - 60f) pan.X = 30f - min.X * zoom;
        if (size.Y * zoom > room.Y - 60f) pan.Y = 30f - min.Y * zoom;
        SetView(pan, zoom);
    }

    /// <summary>The size a node has on the canvas.</summary>
    internal Vector2 SizeOf(ScriptGraph graph, GraphNode node) => BoxOf(graph, node).Size;

    private GraphNodeBox BoxOf(ScriptGraph graph, GraphNode node) =>
        _boxCache.TryGetValue(node, out var cached)
            ? cached
            : _boxCache[node] = GraphNodeBox.Build(node, Registry?.Resolve(graph, node), MeasureText, ObjectName);

    // ---------------------------------------------------------------- frame

    /// <summary>Follows the pointer for panning, which the interface's own pointer events don't cover.</summary>
    /// <param name="pointer">The pointer this update.</param>
    /// <param name="keys">The keys held.</param>
    public void Track(PointerInput pointer, KeyboardInput keys)
    {
        _keys = keys;
        _pointer = pointer.Position;
        var over = ReferenceEquals(Context.HoverTarget, this);
        if (pointer.IsButtonPressed(MouseButton.Middle) && over) _panning = true;
        if (!pointer.IsButtonDown(MouseButton.Middle)) _panning = false;
        if (_panning) SetView(Pan + pointer.Delta, Zoom);

        if (_rightPress < 0) return;
        if (pointer.IsButtonDown(MouseButton.Right))
        {
            if (!_rightPanned && (_pointer - _pressedAt).Length <= DragSlop) return;
            SetView(Pan + (_rightPanned ? pointer.Delta : _pointer - _pressedAt), Zoom);
            _rightPanned = true;
            return;
        }
        _rightPress = -1;
        if (!_rightPanned && _graph is not null) OpenMenu();
    }

    /// <summary>Redraws what changed since the last frame.</summary>
    public void Refresh()
    {
        var box = (Computed.AbsoluteX, Computed.AbsoluteY, Computed.Width, Computed.Height);
        if (box != _placedAt)
        {
            _placedAt = box;
            _moved = true;
        }
        if (_stale) Rebuild();
        if (_moved) PlaceView();
        DrawOverlay();
    }

    // Moves what is drawn to where the view is.
    private void PlaceView()
    {
        _moved = false;
        var matrix = Matrix4.CreateScale(Zoom, Zoom, 1f) *
                     Matrix4.CreateTranslation(MathF.Round(Origin.X + Pan.X), MathF.Round(Origin.Y + Pan.Y), 0f);
        var clip = Clip();
        foreach (var layer in _layers) layer.Place(matrix, clip);
        _wireShapes.RenderTransform = _overlay.RenderTransform = _grid.RenderTransform = matrix;
        _wireShapes.ClipRect = _overlay.ClipRect = _grid.ClipRect = clip;

        // Dots for a sense of place, further apart as the view goes out.
        _grid.Clear();
        var step = GridStep;
        while (step * Zoom < 18f) step *= 2f;
        var (min, max) = (ToGraph(Origin), ToGraph(Origin + new Vector2(Computed.Width, Computed.Height)));
        var half = 0.9f / Zoom;
        for (var y = MathF.Floor(min.Y / step) * step; y < max.Y; y += step)
            for (var x = MathF.Floor(min.X / step) * step; x < max.X; x += step)
                _grid.Box(new Vector2(x - half, y - half), new Vector2(x + half, y + half), GraphColors.Dot, half);
        _grid.Commit();
    }

    private Vector4i Clip()
    {
        var (x, y) = ((int)Computed.AbsoluteX, (int)Computed.AbsoluteY);
        return IntersectClip(new Vector4i(x, y, x + (int)Computed.Width, y + (int)Computed.Height), _outerClip);
    }

    private void Rebuild()
    {
        _stale = false;
        _moved = true;
        _boxes.Clear();
        _extents.Clear();
        _boxOf.Clear();
        _layerOf.Clear();
        _wires.Clear();
        _linkedSockets.Clear();
        if (_graph is { } graph)
        {
            // Keep cached node layouts while variables stay the same (e.g. moving, selecting or linking nodes).
            if (!ReferenceEquals(_boxCacheVariables, graph.Variables))
            {
                _boxCache.Clear();
                _boxCacheVariables = graph.Variables;
            }
            // What is selected lies on top, as what was just moved or pasted does.
            foreach (var node in graph.Nodes)
                if (!_selection.Contains(node.Id)) _boxes.Add(BoxOf(graph, node));
            foreach (var node in graph.Nodes)
                if (_selection.Contains(node.Id)) _boxes.Add(BoxOf(graph, node));
            if (_boxCache.Count > graph.Nodes.Count * 2) _boxCache.Clear();
            foreach (var box in _boxes) _boxOf[box.Node.Id] = box;
            foreach (var box in _boxes) AddWires(box);
            foreach (var box in _boxes) _extents.Add(Extent(box));
        }
        else
        {
            _boxCache.Clear();
            _boxCacheVariables = null;
        }

        _wireShapes.Clear();
        foreach (var wire in _wires) _wireShapes.Curve(wire.A, wire.B, wire.C, wire.D, wire.Color, wire.Flow ? 2.6f : 1.9f);
        _wireShapes.Commit();

        // A node over another one goes in a later layer, or the text of the one below would show through.
        // ponytail: compares every pair of cached extents, <0.1 ms for 500 nodes. A grid of cells if graphs get far larger.
        var layers = 0;
        for (var i = 0; i < _boxes.Count; i++)
        {
            var (min, max) = _extents[i];
            var layer = 0;
            for (var j = 0; j < i; j++)
            {
                if (_layerOf[j] < layer) continue;
                var (otherMin, otherMax) = _extents[j];
                if (min.X < otherMax.X && otherMin.X < max.X && min.Y < otherMax.Y && otherMin.Y < max.Y) layer = _layerOf[j] + 1;
            }
            _layerOf.Add(layer);
            layers = Math.Max(layers, layer + 1);
        }
        while (_layers.Count < layers)
        {
            _layers.Add(new Layer(Context));
            if (Drawn) QueueLayers();
        }
        foreach (var layer in _layers) layer.Clear();
        for (var i = 0; i < _boxes.Count; i++) DrawNode(_layers[_layerOf[i]], _boxes[i]);
        foreach (var layer in _layers) layer.Commit();
    }

    // The node with its comment above and its problems below.
    private (Vector2 Min, Vector2 Max) Extent(GraphNodeBox box)
    {
        var (min, max) = (box.Min - new Vector2(6f, 3f), box.Max + new Vector2(6f, 3f));
        if (box.Node.Comment is not null) min.Y -= CommentGap + 16f;
        var problemWidth = MathF.Max(box.Size.X, MinProblemWidth);
        var hasProblems = false;
        foreach (var problem in _problems[box.Node.Id])
        {
            hasProblems = true;
            max.Y += WrapText(problem.Message, 11f, problemWidth - 17f).Count * ProblemLineHeight + ProblemGap;
        }
        if (hasProblems) max.X = MathF.Max(max.X, box.Min.X + problemWidth + 6f);
        return (min, max);
    }

    private void AddWires(GraphNodeBox box)
    {
        foreach (var (output, link) in box.Node.Flows)
            if (_boxOf.TryGetValue(link.Node, out var target))
            {
                _wires.Add(Wire.Between(box.Node.Id, output, link.Node, link.Socket, true, box.Anchor(output, true, true),
                    target.Anchor(link.Socket, true, false), box.Find(output, true, true) is null || target.Find(link.Socket, true, false) is null
                        ? GraphColors.Danger
                        : GraphColors.Dim));
                _linkedSockets.Add((box.Node.Id, output, true, true));
                _linkedSockets.Add((link.Node, link.Socket, true, false));
            }
        foreach (var (input, given) in box.Node.Inputs)
            if (given.Link is { } link && _boxOf.TryGetValue(link.Node, out var source))
            {
                _wires.Add(Wire.Between(link.Node, link.Socket, box.Node.Id, input, false, source.Anchor(link.Socket, false, true),
                    box.Anchor(input, false, false), source.Find(link.Socket, false, true) is { } from && box.Find(input, false, false) is not null
                        ? GraphColors.Mix(GraphColors.Node, GraphColors.OfType(from.Type), 0.85f)
                        : GraphColors.Danger));
                _linkedSockets.Add((link.Node, link.Socket, false, true));
                _linkedSockets.Add((box.Node.Id, input, false, false));
            }
    }

    private void DrawNode(Layer layer, GraphNodeBox box)
    {
        var (min, max, id) = (box.Min, box.Max, box.Node.Id);
        var shapes = layer.Shapes;
        var selected = _selection.Contains(id);
        var problems = _problems[id];
        var color = GraphColors.OfCategory(box.Node.Type);
        var hasRows = box.Size.Y > GraphNodeBox.HeaderHeight;

        shapes.Box(min + new Vector2(-1f, 2f), max + new Vector2(1f, 5f), new Vector4(0f, 0f, 0f, 0.28f), 10f);
        shapes.Box(min, max, GraphColors.Node, 8f);
        var header = GraphColors.Mix(GraphColors.Node, color, 0.26f);
        shapes.Box(min, new Vector2(max.X, min.Y + GraphNodeBox.HeaderHeight), header, 8f);
        if (hasRows)
            shapes.Box(new Vector2(min.X, min.Y + GraphNodeBox.HeaderHeight - 9f), new Vector2(max.X, min.Y + GraphNodeBox.HeaderHeight), header);
        shapes.Box(min, max, problems.Any(p => p.IsError) ? GraphColors.Danger : selected ? GraphColors.Accent : GraphColors.NodeEdge, 8f, selected ? 2f : 1f);

        layer.Bold.Add(box.Title, min + new Vector2(GraphNodeBox.Margin, (GraphNodeBox.HeaderHeight - GraphNodeBox.TitleSize * 1.2f) * 0.5f),
            GraphNodeBox.TitleSize, box.Definition is null ? GraphColors.Danger : GraphColors.Mix(color, GraphColors.Ink, 0.6f));

        foreach (var socket in box.Sockets)
        {
            var at = min + socket.At;
            DrawSocket(shapes, at, socket, IsLinked(box.Node, socket));
            if (socket.Label.Length == 0) continue;
            var top = at.Y - GraphNodeBox.TextSize * 0.6f;
            var x = socket.Output ? max.X - GraphNodeBox.Margin - MeasureText(socket.Label, GraphNodeBox.TextSize) : min.X + GraphNodeBox.Margin;
            layer.Regular.Add(socket.Label, new Vector2(x, top), GraphNodeBox.TextSize, GraphColors.Dim);
        }

        foreach (var field in box.Fields)
        {
            var (from, to) = (min + field.Min, min + field.Max);
            var top = (from.Y + to.Y) * 0.5f - GraphNodeBox.TextSize * 0.6f;
            if (field.Option) layer.Regular.Add(field.Label, new Vector2(min.X + GraphNodeBox.Margin, top), GraphNodeBox.TextSize, GraphColors.Dim);
            shapes.Box(from, to, GraphColors.Field, 5f);
            shapes.Box(from, to, GraphColors.NodeEdge, 5f, 1f);
            if (field is { Type: GraphValueType.Bool, Menu: false })
            {
                if (field.Text == "true") layer.Icons.Add(EditorIcons.Check, from + new Vector2(2.5f, 2f), 13f, GraphColors.Ink);
                continue;
            }
            var room = to.X - from.X - (field.Menu ? 24f : 12f);
            layer.Regular.Add(Shorten(field.Text, GraphNodeBox.TextSize, room), new Vector2(from.X + 6f, top), GraphNodeBox.TextSize, GraphColors.Ink);
            if (field.Menu) layer.Icons.Add(EditorIcons.ChevronDown, new Vector2(to.X - 16f, from.Y + 3f), 11f, GraphColors.Mute);
        }

        if (box.Node.Comment is { } comment)
            layer.Regular.Add(comment, new Vector2(min.X + 2f, min.Y - CommentGap - 14f), 12f, GraphColors.Lit);

        var y = max.Y + 4f;
        var problemRoom = MathF.Max(box.Size.X, MinProblemWidth) - 17f;
        foreach (var problem in problems)
        {
            var tone = problem.IsError ? GraphColors.Danger : GraphColors.Lit;
            layer.Icons.Add(EditorIcons.Warning, new Vector2(min.X + 2f, y + 1f), 11f, tone);
            foreach (var line in WrapText(problem.Message, 11f, problemRoom))
            {
                layer.Regular.Add(line, new Vector2(min.X + 17f, y), 11f, tone);
                y += ProblemLineHeight;
            }
            if (problem.Socket is { } name)
                foreach (var socket in box.Sockets)
                    if (socket.Name == name) shapes.Box(min + socket.At - new Vector2(8f), min + socket.At + new Vector2(8f), tone, 8f, 1.5f);
            y += ProblemGap;
        }
    }

    private static void DrawSocket(ShapeBatch shapes, Vector2 at, in GraphSocket socket, bool linked)
    {
        if (socket.Flow)
        {
            // An arrow of three lines, filled by a dot in its middle when something is linked.
            var color = GraphColors.Ink;
            var (back, tip) = (at.X - 3.5f, at.X + 4.5f);
            shapes.Box(at - new Vector2(7.5f), at + new Vector2(7.5f), GraphColors.Node, 7.5f);
            shapes.Line(new Vector2(back, at.Y - 4.5f), new Vector2(tip, at.Y), color, 1.8f);
            shapes.Line(new Vector2(back, at.Y + 4.5f), new Vector2(tip, at.Y), color, 1.8f);
            shapes.Line(new Vector2(back, at.Y - 4.5f), new Vector2(back, at.Y + 4.5f), color, 1.8f);
            if (linked) shapes.Line(new Vector2(back + 1.5f, at.Y), new Vector2(back + 3f, at.Y), color, 4f);
            return;
        }
        var type = GraphColors.OfType(socket.Type);
        shapes.Box(at - new Vector2(5.5f), at + new Vector2(5.5f), linked ? type : GraphColors.Node, 5.5f);
        if (!linked) shapes.Box(at - new Vector2(5.5f), at + new Vector2(5.5f), type, 5.5f, 2f);
    }

    private bool IsLinked(GraphNode node, in GraphSocket socket) =>
        _linkedSockets.Contains((node.Id, socket.Name, socket.Flow, socket.Output));

    // The link and the box being dragged, what the pointer is on, and the nodes that just ran.
    private void DrawOverlay()
    {
        _overlay.Clear();
        if (SecondsSinceRun is { } ran && _graph is not null)
        {
            foreach (var wire in _wires)
                if (wire.Flow && ran(wire.From) is { } first && ran(wire.To) is { } then && MathF.Max(first, then) < GlowSeconds)
                    _overlay.Curve(wire.A, wire.B, wire.C, wire.D, GraphColors.Mix(GraphColors.Lit, wire.Color, MathF.Max(first, then) / GlowSeconds), 3f);
            foreach (var box in _boxes)
                if (ran(box.Node.Id) is { } ago && ago < GlowSeconds)
                    _overlay.Box(box.Min - new Vector2(3f), box.Max + new Vector2(3f), GraphColors.Lit with { W = 1f - ago / GlowSeconds }, 11f, 2.5f);
        }

        var at = ToGraph(_pointer);
        switch (_gesture)
        {
            case Gesture.Box when _dragged:
            {
                var from = ToGraph(_pressedAt);
                var (min, max) = (Vector2.ComponentMin(from, at), Vector2.ComponentMax(from, at));
                _overlay.Box(min, max, GraphColors.AccentTint);
                _overlay.Box(min, max, GraphColors.Accent, 0f, 1f / Zoom);
                break;
            }
            case Gesture.Link when _boxOf.TryGetValue(_linkFrom.Node, out var box):
            {
                var from = box.Anchor(_linkFrom.Socket, _linkFrom.Flow, _linkFrom.Output);
                var target = LinkTarget(at);
                var to = target is { } end ? _boxOf[end.Node].Anchor(end.Socket, end.Flow, end.Output) : at;
                var color = _linkFrom.Flow ? GraphColors.Ink : GraphColors.OfType(_linkFrom.Type);
                var wire = _linkFrom.Output
                    ? Wire.Between("", "", "", "", _linkFrom.Flow, from, to, color)
                    : Wire.Between("", "", "", "", _linkFrom.Flow, to, from, color);
                _overlay.Curve(wire.A, wire.B, wire.C, wire.D, color, 2.6f);
                if (target is not null) _overlay.Box(to - new Vector2(9f), to + new Vector2(9f), color, 9f, 2f);
                break;
            }
            case Gesture.None when IsHovered && _editing is null:
                if (SocketAt(at) is { } over)
                {
                    var socket = _boxOf[over.Node].Anchor(over.Socket, over.Flow, over.Output);
                    _overlay.Box(socket - new Vector2(9f), socket + new Vector2(9f), GraphColors.Ink with { W = 0.55f }, 9f, 1.5f);
                }
                else if (NodeAt(at) is { } node && FieldAt(node, at) is { } field)
                {
                    _overlay.Box(node.Min + field.Min, node.Min + field.Max, GraphColors.Ink with { W = 0.45f }, 5f, 1f);
                }
                break;
        }
        _overlay.Commit();
    }

    // ---------------------------------------------------------------- finding

    private GraphNodeBox? NodeAt(Vector2 at)
    {
        for (var i = _boxes.Count - 1; i >= 0; i--)
        {
            var (min, max) = (_boxes[i].Min, _boxes[i].Max);
            if (at.X >= min.X && at.X <= max.X && at.Y >= min.Y && at.Y <= max.Y) return _boxes[i];
        }
        return null;
    }

    private static GraphField? FieldAt(GraphNodeBox box, Vector2 at)
    {
        at -= box.Min;
        foreach (var field in box.Fields)
            if (at.X >= field.Min.X && at.X <= field.Max.X && at.Y >= field.Min.Y && at.Y <= field.Max.Y) return field;
        return null;
    }

    private LinkEnd? SocketAt(Vector2 at, Func<LinkEnd, bool>? fits = null)
    {
        LinkEnd? found = null;
        // Easy to hit from afar too.
        var nearest = SocketReach / MathF.Min(Zoom, 1f);
        foreach (var box in _boxes)
        {
            if (at.X < box.Min.X - nearest || at.X > box.Max.X + nearest || at.Y < box.Min.Y - nearest || at.Y > box.Max.Y + nearest) continue;
            foreach (var socket in box.Sockets)
            {
                var distance = (box.Min + socket.At - at).Length;
                if (distance >= nearest) continue;
                var end = new LinkEnd(box.Node.Id, socket.Name, socket.Flow, socket.Output, socket.Type);
                if (fits is not null && !fits(end)) continue;
                (nearest, found) = (distance, end);
            }
        }
        return found;
    }

    // The socket under the pointer that the dragged link fits, or the first one that does on the node under it.
    private LinkEnd? LinkTarget(Vector2 at)
    {
        if (_graph is not { } graph || Registry is not { } registry) return null;
        if (SocketAt(at, Fits) is { } near) return near;
        if (NodeAt(at) is not { } box) return null;
        foreach (var socket in box.Sockets)
        {
            var end = new LinkEnd(box.Node.Id, socket.Name, socket.Flow, socket.Output, socket.Type);
            if (!IsLinked(box.Node, socket) && Fits(end)) return end;
        }
        return null;

        bool Fits(LinkEnd end) => GraphLinks.TryLink(registry, graph, _linkFrom, end, out _);
    }

    private Wire? WireAt(Vector2 at)
    {
        var reach = 8f / MathF.Min(Zoom, 1f);
        foreach (var wire in _wires)
        {
            var pieces = ShapeBatch.CurvePieces(wire.A, wire.B, wire.C, wire.D);
            for (var i = 0; i <= pieces; i++)
                if ((ShapeBatch.PointOnCurve(wire.A, wire.B, wire.C, wire.D, i / (float)pieces) - at).Length < reach) return wire;
        }
        return null;
    }

    // ---------------------------------------------------------------- pointer

    public override bool HandlePress(float x, float y)
    {
        CloseField();
        _pointer = _pressedAt = new Vector2(x, y);
        (_dragged, _pressedField, _pressedNode) = (false, null, null);
        if (_graph is not { } graph) return true;
        var at = ToGraph(_pressedAt);
        if (SocketAt(at) is { } socket)
        {
            if (Alt)
            {
                Edit("Cut links", GraphEdits.Disconnect(graph, socket.Node, socket.Socket, socket.Flow, socket.Output));
                return true;
            }
            _gesture = Gesture.Link;
            _beforeGesture = graph;
            _linkFrom = socket;
            // Dragging from an input that has a link takes that link's end along.
            foreach (var wire in _wires)
                if (!socket.Output && wire.Flow == socket.Flow && wire.To == socket.Node && wire.Input == socket.Socket &&
                    _boxOf[wire.From].Find(wire.Output, wire.Flow, true) is { } source)
                {
                    _linkFrom = new LinkEnd(wire.From, wire.Output, wire.Flow, true, source.Type);
                    Preview(GraphEdits.Disconnect(graph, wire.Flow ? wire.From : wire.To, wire.Flow ? wire.Output : wire.Input, wire.Flow, wire.Flow));
                    break;
                }
            return true;
        }

        if (NodeAt(at) is { } box)
        {
            _gesture = Gesture.Node;
            _beforeGesture = graph;
            _pressedNode = box.Node.Id;
            _pressedField = FieldAt(box, at);
            if (Shift || Control)
            {
                if (!_selection.Remove(box.Node.Id)) _selection.Add(box.Node.Id);
                _stale = true;
            }
            else if (!_selection.Contains(box.Node.Id))
            {
                Select([box.Node.Id]);
            }
            return true;
        }

        _gesture = Gesture.Box;
        return true;
    }

    public override void HandlePointerDrag(float x, float y)
    {
        _pointer = new Vector2(x, y);
        if (!_dragged && (_pointer - _pressedAt).Length <= DragSlop) return;
        _dragged = true;
        if (_gesture == Gesture.Node && _beforeGesture is { } before)
            Preview(GraphEdits.Move(before, _selection, (_pointer - _pressedAt) / Zoom));
    }

    public override bool HandlePointerRelease(float x, float y)
    {
        _pointer = new Vector2(x, y);
        var gesture = _gesture;
        _gesture = Gesture.None;
        if (_graph is not { } graph) return true;
        switch (gesture)
        {
            case Gesture.Node when _dragged:
                Edit(_selection.Count == 1 ? "Move node" : $"Move {_selection.Count} nodes", graph);
                break;
            case Gesture.Node when _pressedField is { } field && _pressedNode is { } id && !Shift && !Control:
                Open(graph.FindNode(id)!, field);
                break;
            case Gesture.Node when _pressedNode is { } id && !Shift && !Control:
                Select([id]);
                break;
            case Gesture.Box:
                SelectInBox();
                break;
            case Gesture.Link:
                DropLink(graph);
                break;
        }
        return true;
    }

    public override bool HandleDoublePress(float x, float y)
    {
        if (_graph is null || NodeAt(ToGraph(new Vector2(x, y))) is not null) return true;
        _gesture = Gesture.None;
        RequestNode(null);
        return true;
    }

    public override bool HandleRightPress(float x, float y)
    {
        if (_rightPress == Context.RightPressId) return true;
        _rightPress = Context.RightPressId;
        _rightPanned = false;
        _pointer = _pressedAt = new Vector2(x, y);
        Context.Focus(this);
        return true;
    }

    public override bool HandleScroll(Vector2 scroll)
    {
        ZoomAt(new Vector2(Context.PointerX, Context.PointerY), MathF.Pow(1.15f, scroll.Y));
        return true;
    }

    public void ZoomAt(Vector2 pointer, float factor)
    {
        var at = ToGraph(pointer);
        var zoom = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);
        SetView(pointer - Origin - at * zoom, zoom);
    }

    private void SelectInBox()
    {
        var (a, b) = (ToGraph(_pressedAt), ToGraph(_pointer));
        var (min, max) = (Vector2.ComponentMin(a, b), Vector2.ComponentMax(a, b));
        var inside = _dragged
            ? _boxes.Where(n => n.Min.X < max.X && n.Max.X > min.X && n.Min.Y < max.Y && n.Max.Y > min.Y).Select(n => n.Node.Id)
            : [];
        Select(Shift || Control ? [.. _selection, .. inside] : inside);
    }

    private void DropLink(ScriptGraph graph)
    {
        var at = ToGraph(_pointer);
        if (LinkTarget(at) is { } target && GraphLinks.TryLink(Registry!, graph, _linkFrom, target, out var linked))
        {
            Edit("Link nodes", linked);
            return;
        }
        // A link that was picked up and let go over nothing is cut.
        if (!ReferenceEquals(graph, _beforeGesture)) Edit("Cut link", graph);
        else if (_dragged && SocketAt(at) is { } wrong && wrong != _linkFrom)
            OnRefused?.Invoke(GraphLinks.WhyNot(_linkFrom, wrong));
        else if (_dragged && NodeAt(at) is null) RequestNode(_linkFrom);
    }

    private void RequestNode(LinkEnd? from) => OnAddRequested?.Invoke(new AddNodeRequest(_pointer, ToGraph(_pointer), from));

    private void OpenMenu()
    {
        var at = ToGraph(_pointer);
        if (SocketAt(at) is { } socket)
        {
            OnMenu?.Invoke(_pointer, socket.Node, _boxOf[socket.Node].Find(socket.Socket, socket.Flow, socket.Output), null);
        }
        else if (NodeAt(at) is { } box)
        {
            if (!_selection.Contains(box.Node.Id)) Select([box.Node.Id]);
            OnMenu?.Invoke(_pointer, box.Node.Id, null, null);
        }
        else if (WireAt(at) is { } wire)
        {
            OnMenu?.Invoke(_pointer, null, null, wire);
        }
        else
        {
            RequestNode(null);
        }
    }

    // ---------------------------------------------------------------- keys

    public override bool HandleKeyDown(KeyboardKeyEventArgs args)
    {
        if (_graph is not { } graph) return false;
        if (EditorKeys.Delete.Matches(args) || EditorKeys.DeleteAlt.Matches(args)) DeleteSelection();
        else if (args is { Control: true, Key: Keys.A }) Select(graph.Nodes.Select(n => n.Id));
        else if (EditorKeys.Copy.Matches(args)) CopySelection();
        else if (args is { Control: true, Key: Keys.X })
        {
            CopySelection();
            DeleteSelection();
        }
        else if (EditorKeys.Paste.Matches(args)) Paste();
        else if (EditorKeys.Duplicate.Matches(args)) DuplicateSelection();
        else if (EditorKeys.Frame.Matches(args)) Frame();
        else if (args.Key == Keys.Space && !args.Control)
        {
            _pointer = new Vector2(Context.PointerX, Context.PointerY);
            if (!ContainsPoint(_pointer.X, _pointer.Y))
                _pointer = Origin + new Vector2(Computed.Width * 0.5f, Computed.Height * 0.4f);
            RequestNode(null);
        }
        else if (args.Key == Keys.Escape && (_gesture != Gesture.None || _selection.Count > 0))
        {
            if (_gesture is Gesture.Node or Gesture.Link && _beforeGesture is { } before) Preview(before);
            else _selection.Clear();
            _gesture = Gesture.None;
            _stale = true;
        }
        else return false;
        return true;
    }

    public void DeleteSelection()
    {
        if (_graph is not { } graph || _selection.Count == 0) return;
        Edit(_selection.Count == 1 ? "Delete node" : $"Delete {_selection.Count} nodes", GraphEdits.Delete(graph, _selection));
    }

    public void CopySelection()
    {
        if (_graph is { } graph && _selection.Count > 0) Clipboard.Write(GraphEdits.Copy(graph, _selection));
    }

    /// <summary>Puts the copied nodes under the pointer, or in the middle when it's elsewhere.</summary>
    public void Paste()
    {
        if (_graph is not { } graph || !GraphEdits.TryReadCopy(Clipboard.Read(), out var nodes)) return;
        var pointer = new Vector2(Context.PointerX, Context.PointerY);
        if (!ContainsPoint(pointer.X, pointer.Y)) pointer = Origin + new Vector2(Computed.Width, Computed.Height) * 0.5f;
        var corner = nodes.Select(n => n.At()).Aggregate(Vector2.ComponentMin);
        AddCopies("Paste nodes", graph, nodes, ToGraph(pointer) - corner);
    }

    public void DuplicateSelection()
    {
        if (_graph is not { } graph || _selection.Count == 0) return;
        AddCopies("Duplicate nodes", graph, [.. graph.Nodes.Where(n => _selection.Contains(n.Id))], new Vector2(28f, 28f));
    }

    private void AddCopies(string description, ScriptGraph graph, IReadOnlyList<GraphNode> nodes, Vector2 by)
    {
        var pasted = GraphEdits.Paste(graph, nodes, by, out var added);
        _selection = added;
        Edit(description, pasted);
    }

    // ---------------------------------------------------------------- values

    private void Open(GraphNode node, GraphField field)
    {
        if (field.Menu)
        {
            OnPick?.Invoke(node, field, ToScreen(_boxOf[node.Id].Min + new Vector2(field.Min.X, field.Max.Y)));
            return;
        }
        if (field.Type == GraphValueType.Bool)
        {
            SetField(node.Id, field, JsonSerializer.SerializeToElement(field.Text != "true"));
            return;
        }

        var min = ToScreen(_boxOf[node.Id].Min + field.Min) - Origin;
        var size = (field.Max - field.Min) * Zoom;
        _editing = (node.Id, field);
        _editor.X = min.X;
        _editor.Y = min.Y;
        // Room to type when the canvas is zoomed out.
        _editor.Width = MathF.Max(size.X, 90f);
        _editor.Height = MathF.Max(size.Y, 20f);
        _editor.FontSizePx = Math.Clamp(GraphNodeBox.TextSize * Zoom, 11f, 20f);
        _editor.Value = field.Text;
        _editor.Visible = true;
        Context.Focus(_editor);
        _editor.SelectAll();
    }

    /// <summary>Gives a field of a node a value, as picking it from a menu does.</summary>
    internal void SetField(string node, GraphField field, JsonElement value)
    {
        if (_graph is not { } graph) return;
        Edit($"Set {field.Label.ToLowerInvariant()}", field.Option
            ? GraphEdits.SetOption(graph, node, field.Name, value)
            : GraphEdits.SetValue(graph, node, field.Name, value));
    }

    private void CloseField()
    {
        if (_editing is null) return;
        CommitField();
        Context.Focus(this);
    }

    private void CommitField()
    {
        if (_editing is not { } editing) return;
        _editing = null;
        _editor.Visible = false;
        var text = _editor.Value.ToString();
        if (text == editing.Field.Text) return;
        if (GraphEdits.TryRead(editing.Field.Type, text, out var value)) SetField(editing.Node, editing.Field, value);
        else OnRefused?.Invoke($"\"{text}\" isn't a value of type {editing.Field.Type.ToString().ToLowerInvariant()}");
    }

    // ---------------------------------------------------------------- pieces

    private void Preview(ScriptGraph graph)
    {
        _graph = graph;
        _stale = true;
    }

    private void Edit(string description, ScriptGraph graph)
    {
        _beforeGesture = null;
        Preview(graph);
        OnEdit?.Invoke(description, graph);
    }

    private float MeasureText(string text, float size) => TextPool.Measure(Context.GetTextProvider("Lato Regular"), text) * size;

    private string Shorten(string text, float size, float room)
    {
        if (MeasureText(text, size) <= room) return text;
        var length = text.Length;
        while (length > 0 && MeasureText(text[..length], size) > room - size * 0.7f) length--;
        return text[..length] + "…";
    }

    private List<string> WrapText(string text, float size, float room)
    {
        var lines = new List<string>();
        if (text.Length == 0 || MeasureText(text, size) <= room)
        {
            lines.Add(text);
            return lines;
        }
        var line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = line.Length == 0 ? word : $"{line} {word}";
            if (line.Length > 0 && MeasureText(next, size) > room)
            {
                lines.Add(line);
                line = word;
            }
            else line = next;
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }

    protected override void DrawSelf(UIContext ctx)
    {
        base.DrawSelf(ctx);
        ctx.QueueRender(_grid, Index);
        ctx.QueueRender(_wireShapes, Index);
        QueueLayers();
    }

    // Later in the same queue is on top, and the overlay is on top of every node.
    private void QueueLayers()
    {
        foreach (var layer in _layers) layer.Queue(Context, Index);
        Context.DequeueRender(_overlay, Index);
        Context.QueueRender(_overlay, Index);
    }

    public override void StopRendering()
    {
        base.StopRendering();
        Context.DequeueRender(_grid, Index);
        Context.DequeueRender(_wireShapes, Index);
        foreach (var layer in _layers) layer.Dequeue(Context, Index);
        Context.DequeueRender(_overlay, Index);
    }

    public override void ApplyClip(Vector4i? clip)
    {
        base.ApplyClip(clip);
        _outerClip = clip;
        _moved = true;
    }

    protected override void OnDispose()
    {
        base.OnDispose();
        foreach (var layer in _layers) layer.Dispose();
        _grid.Dispose();
        _wireShapes.Dispose();
        _overlay.Dispose();
    }

    /// <summary>A link between two nodes as the curve it's drawn with.</summary>
    internal readonly record struct Wire(string From, string Output, string To, string Input, bool Flow, Vector2 A, Vector2 B, Vector2 C, Vector2 D, Vector4 Color)
    {
        public static Wire Between(string from, string output, string to, string input, bool flow, Vector2 start, Vector2 end, Vector4 color)
        {
            var reach = end.X >= start.X
                ? MathF.Min((end - start).Length * 0.5f, 90f)
                : MathF.Min(40f + (start.X - end.X) * 0.4f, 160f);
            return new Wire(from, output, to, input, flow, start, start + new Vector2(reach, 0f), end - new Vector2(reach, 0f), end, color);
        }
    }

    /// <summary>Nodes that don't overlap one another: their shapes, then their text.</summary>
    private sealed class Layer(UIContext context) : IDisposable
    {
        public readonly ShapeBatch Shapes = new();
        public readonly TextPool Regular = new(context.GetTextProvider("Lato Regular"));
        public readonly TextPool Bold = new(context.GetTextProvider("Lato Bold"));
        public readonly TextPool Icons = new(context.GetTextProvider("Lucide"));

        public void Clear()
        {
            Shapes.Clear();
            Regular.Clear();
            Bold.Clear();
            Icons.Clear();
        }

        public void Commit() => Shapes.Commit();

        public void Place(Matrix4 matrix, Vector4i clip)
        {
            Shapes.RenderTransform = Regular.Buffer.RenderTransform = Bold.Buffer.RenderTransform = Icons.Buffer.RenderTransform = matrix;
            Shapes.ClipRect = Regular.Buffer.ClipRect = Bold.Buffer.ClipRect = Icons.Buffer.ClipRect = clip;
        }

        public void Queue(UIContext ui, int index)
        {
            ui.QueueRender(Shapes, index);
            ui.QueueRender(Regular.Buffer, index);
            ui.QueueRender(Bold.Buffer, index);
            ui.QueueRender(Icons.Buffer, index);
        }

        public void Dequeue(UIContext ui, int index)
        {
            ui.DequeueRender(Shapes, index);
            ui.DequeueRender(Regular.Buffer, index);
            ui.DequeueRender(Bold.Buffer, index);
            ui.DequeueRender(Icons.Buffer, index);
        }

        public void Dispose()
        {
            Shapes.Dispose();
            Regular.Buffer.Dispose();
            Bold.Buffer.Dispose();
            Icons.Buffer.Dispose();
        }
    }
}
