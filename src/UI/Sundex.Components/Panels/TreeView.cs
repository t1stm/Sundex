using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Core.Renderer.Planes;
using Sundex.Style.DSL;

namespace Sundex.Components.Panels;

/// <summary>One node inside a <see cref="TreeView" />.</summary>
public sealed record TreeNode(
    string Id,
    string Label,
    IReadOnlyList<TreeNode>? Children = null,
    string? Badge = null);

/// <summary>
///     Hierarchical tree control with expand/collapse disclosure buttons, indentation, single and multi-select,
///     and Up/Down/Left/Right keyboard navigation.
/// </summary>
[MarkupTag("tree-view")]
public sealed class TreeView : FlexPanel
{
    private sealed record VisibleRow(TreeNode Node, int Depth, bool HasChildren, bool Expanded);

    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly List<VisibleRow> _visible = [];
    private readonly List<UIElement> _rowElements = [];
    private string? _activeId;

    public TreeView(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Vertical;
        Gap = 2;
        Focusable = true;
    }

    public override string Tag => "tree-view";

    public float IndentPx { get; set; } = 14f;
    public bool AllowMultiSelect { get; set; } = true;

    public IReadOnlyList<TreeNode> Nodes
    {
        get;
        set
        {
            field = value;
            Rebuild();
        }
    } = [];

    public IReadOnlyCollection<string> SelectedIds => _selected;
    public string? ActiveId => _activeId;

    public Action<IReadOnlyCollection<string>>? OnSelectionChanged { get; set; }
    public Action<string>? OnNodeActivated { get; set; }

    public bool IsExpanded(string id) => _expanded.Contains(id);

    public void SetExpanded(string id, bool expanded)
    {
        var changed = expanded ? _expanded.Add(id) : _expanded.Remove(id);
        if (changed) Rebuild();
    }

    public void ExpandAll()
    {
        void Walk(IReadOnlyList<TreeNode> nodes)
        {
            foreach (var n in nodes)
            {
                if (n.Children is { Count: > 0 })
                {
                    _expanded.Add(n.Id);
                    Walk(n.Children);
                }
            }
        }
        Walk(Nodes);
        Rebuild();
    }

    public void Select(string id, bool additive = false)
    {
        if (!additive || !AllowMultiSelect) _selected.Clear();
        if (additive && _selected.Contains(id) && _selected.Count > 1)
            _selected.Remove(id);
        else
            _selected.Add(id);
        _activeId = id;
        Rebuild();
        OnSelectionChanged?.Invoke(_selected);
    }

    public override bool HandleKeyDown(KeyboardKeyEventArgs args)
    {
        if (_visible.Count == 0) return false;
        var idx = _activeId is null ? -1 : _visible.FindIndex(r => r.Node.Id == _activeId);

        switch (args.Key)
        {
            case Keys.Down:
                Select(_visible[Math.Clamp(idx + 1, 0, _visible.Count - 1)].Node.Id, additive: args.Shift);
                return true;
            case Keys.Up:
                Select(_visible[Math.Clamp(idx <= 0 ? 0 : idx - 1, 0, _visible.Count - 1)].Node.Id, additive: args.Shift);
                return true;
            case Keys.Right when idx >= 0 && _visible[idx].HasChildren:
                SetExpanded(_visible[idx].Node.Id, true);
                return true;
            case Keys.Left when idx >= 0 && _visible[idx].HasChildren && _visible[idx].Expanded:
                SetExpanded(_visible[idx].Node.Id, false);
                return true;
            case Keys.Enter when _activeId is not null:
                OnNodeActivated?.Invoke(_activeId);
                return true;
            default:
                return false;
        }
    }

    private void Rebuild()
    {
        foreach (var el in _rowElements)
        {
            RemoveChild(el);
            el.Dispose();
        }
        _rowElements.Clear();
        _visible.Clear();

        void Flatten(IReadOnlyList<TreeNode> list, int depth)
        {
            foreach (var node in list)
            {
                var hasKids = node.Children is { Count: > 0 };
                var expanded = hasKids && _expanded.Contains(node.Id);
                _visible.Add(new VisibleRow(node, depth, hasKids, expanded));
                if (expanded) Flatten(node.Children!, depth + 1);
            }
        }
        Flatten(Nodes, 0);

        foreach (var row in _visible)
        {
            var selected = _selected.Contains(row.Node.Id);
            var line = new FlexPanel(Context)
            {
                Direction = LayoutDirection.Horizontal,
                VerticalAlign = Align.Center,
                Gap = 4,
                Padding = 3,
                BorderRadius = 4,
                Background = selected ? new ColoredPlane { Color = new Vector4(0.20f, 0.36f, 0.56f, 0.9f) } : null
            };
            line.Classes.Add("tree-row");
            if (selected) line.Classes.Add("selected");

            if (row.Depth > 0)
                line.AddChild(new Panel(Context) { Width = row.Depth * IndentPx, Height = 1 });

            if (row.HasChildren)
            {
                var nodeId = row.Node.Id;
                var exp = row.Expanded;
                var toggle = new Button(Context, exp ? "v" : ">")
                {
                    Width = 18,
                    Height = 18,
                    OnClick = _ => SetExpanded(nodeId, !exp)
                };
                toggle.Classes.Add("tree-toggle");
                line.AddChild(toggle);
            }
            else
            {
                line.AddChild(new Panel(Context) { Width = 18, Height = 1 });
            }

            var id = row.Node.Id;
            var labelBtn = new Button(Context, row.Node.Label)
            {
                HorizontalAlign = Align.Start,
                OnClick = _ => Select(id, additive: false)
            };
            labelBtn.Classes.Add("tree-label");
            line.AddChild(labelBtn);

            if (!string.IsNullOrWhiteSpace(row.Node.Badge))
            {
                var badge = new Label(Context, row.Node.Badge) { FontSizePx = 10f };
                badge.Classes.Add("tree-badge");
                line.AddChild(badge);
            }

            if (StoredStyleSheet is { } sheet) line.ApplyStyleSheet(sheet);
            _rowElements.Add(line);
            AddChild(line);
            if (Drawn) line.DrawTo(Context);
        }
    }

    public override void ApplyStyleSheet(StyleSheet styleSheet)
    {
        base.ApplyStyleSheet(styleSheet);
        foreach (var el in _rowElements) el.ApplyStyleSheet(styleSheet);
    }
}
