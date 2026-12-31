using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Reactive;

namespace Sundex.Components.Panels;

/// <summary>
///     A flex list whose rows can be dragged into a new order. A row is a child in the flow (a
///     markup <c>&lt;each&gt;</c>'s rows count, regions being transparent). Pressing a row and moving
///     past a few pixels lifts it: it follows the pointer, carries the <c>dragging</c> class, and the
///     row it would land next to carries <c>drop-before</c> or <c>drop-after</c>. Letting go fires
///     <see cref="OnMove" /> with the rows' positions. A press that doesn't move is an ordinary click
///     on whatever was pressed, and a press on a button, a field or a slider inside a row stays theirs.
///     Near the top or the bottom of what scrolls the list, the row being carried scrolls it.
/// </summary>
[MarkupTag("reorder-list")]
public sealed class ReorderList : FlexPanel
{
    /// <summary>How far the pointer moves before a press becomes a drag.</summary>
    private const float Threshold = 6;

    // How deep the edges that scroll are, and how fast they do at the deepest, in pixels per millisecond.
    private const float Edge = 56, EdgeSpeed = 0.8f;

    private UIElement? _row, _pressed, _marked;
    private FlexPanel? _scroller;
    private float _downY, _y, _scrolledFrom, _scrollLimit;
    private double _scrolledAt;
    private bool _scrolls;
    private bool _dragging;
    private int _from, _to;

    public ReorderList(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Vertical;
    }

    public override string Tag => "reorder-list";

    /// <summary>A row moved from one position to another, both counted among the rows before the move.</summary>
    public Action<int, int>? OnMove { get; set; }

    /// <summary>Turns dragging off without taking the list apart: a read-only view of the same rows.</summary>
    [NamedSetting("reorderable")]
    public bool Reorderable { get; set; } = true;

    /// <summary>
    ///     The class of the part of a row that a finger lifts it by. The rest of the row is left to scroll the list. Empty,
    ///     the default, is the whole row. A mouse can take a row anywhere.
    /// </summary>
    [NamedSetting("grip")]
    public string Grip { get; set; } = "";

    /// <summary>The row was lifted, or passed another one.</summary>
    public Action? OnStep { get; set; }

    /// <summary>The rows, in order: children in the flow, with regions' children in their place.</summary>
    public List<UIElement> Rows()
    {
        var rows = new List<UIElement>();
        CollectRows(Children, rows);
        return rows;

        static void CollectRows(List<UIElement> children, List<UIElement> rows)
        {
            foreach (var child in children)
            {
                if (!child.Visible) continue;
                if (child is Region region) CollectRows(region.Children, rows);
                else if (child.Position == Placement.Flow) rows.Add(child);
            }
        }
    }

    public override bool TakesFingerDrag(UIElement hit, bool vertical) => Reorderable && OnMove != null && Grip != "" && InGrip(hit);

    private bool InGrip(UIElement? element)
    {
        for (; element != null && element != this; element = element.Parent)
            if (element.Classes.Contains(Grip)) return true;
        return false;
    }

    private bool HoldsGrip(UIElement element) =>
        Grip != "" && (element.Classes.Contains(Grip) || element is Panel panel && panel.Children.Any(HoldsGrip));

    public override bool HandlePress(float x, float y)
    {
        if (!Reorderable || OnMove == null) return false;
        if (Context.CoarsePointer && Grip != "" && !InGrip(Context.HoverTarget)) return false;
        var rows = Rows();
        var target = Context.HoverTarget;
        UIElement? row = null;
        for (var element = target; element != null && element != this; element = element.Parent)
        {
            if (rows.Contains(element))
            {
                row = element;
                break;
            }

            // A control inside the row keeps its own press. One around the grip is the row's own.
            if (element is Button or TextInput or Slider or Checkbox && !HoldsGrip(element)) return false;
        }

        if (row == null) return false;
        _row = row;
        _pressed = target;
        _downY = _y = y;
        _dragging = false;
        // The limit is from before the drag: the row being carried adds to what there is to scroll.
        for (UIElement? element = this; element != null; element = element.Parent)
            if (element is FlexPanel { ScrollsY: true } panel)
            {
                (_scroller, _scrolledFrom, _scrollLimit) = (panel, panel.ScrollY, panel.MaxScrollY);
                break;
            }

        _from = _to = rows.IndexOf(row);
        return true;
    }

    public override void HandlePointerDrag(float x, float y)
    {
        if (_row == null) return;
        _y = y;
        switch (_dragging)
        {
            case false when Math.Abs(y - _downY) < Threshold:
                return;
            case false:
                _dragging = true;
                _row.SetClass("dragging", true);
                _row.ZIndex = 1;
                OnStep?.Invoke();
                break;
        }

        Place();
        if (_scrolls || _scroller == null) return;
        _scrolls = true;
        _scrolledAt = Frame.Now;
        Frame.Tick(ScrollAtEdge);
    }

    // On its own ticks: a pointer held still at the edge goes on scrolling.
    private bool ScrollAtEdge()
    {
        _scrolls = false;
        if (!_dragging || _scroller is not { IsDisposed: false } scroller) return false;
        var now = Frame.Now;
        var step = SpeedAt(_y, scroller.Computed.AbsoluteY, scroller.Computed.AbsoluteY + scroller.Computed.Height) * (float)Math.Min(now - _scrolledAt, 100);
        _scrolledAt = now;
        var to = Math.Clamp(scroller.ScrollY + step, 0, _scrollLimit);
        if (to != scroller.ScrollY)
        {
            scroller.ScrollY = to;
            Place();
        }

        return _scrolls = step != 0;
    }

    /// <summary>Nothing in the middle, and faster the deeper <paramref name="y" /> is in either edge.</summary>
    internal static float SpeedAt(float y, float top, float bottom)
    {
        // A short list still has a middle to hold still in.
        var zone = Math.Min(Edge, (bottom - top) / 4);
        if (zone <= 0) return 0;
        var depth = y < top + zone ? y - top - zone : y > bottom - zone ? y - bottom + zone : 0;
        return Math.Clamp(depth / zone, -1, 1) * EdgeSpeed;
    }

    private void Place()
    {
        // The row moves with the list, so what the list has scrolled is put back.
        _row!.TranslateY = _y - _downY + (_scroller == null ? 0 : _scroller.ScrollY - _scrolledFrom);
        var rows = Rows();
        var to = Landing(rows, _y);
        if (to != _to) OnStep?.Invoke();
        _to = to;
        var marked = _to == _from ? null : rows[_to];
        if (ReferenceEquals(marked, _marked)) return;
        Unmark();
        _marked = marked;
        _marked?.SetClass(_to > _from ? "drop-after" : "drop-before", true);
    }

    /// <summary>Where a row let go at <paramref name="y" /> lands: past every row whose middle it crossed.</summary>
    private int Landing(List<UIElement> rows, float y)
    {
        for (var at = 0; at < _from; at++)
            if (y < Middle(rows[at]))
                return at;
        for (var at = rows.Count - 1; at > _from; at--)
            if (y > Middle(rows[at]))
                return at;
        return _from;

        float Middle(UIElement row) => row.Computed.AbsoluteY - (ReferenceEquals(row, _row) ? row.ShownTranslateY : 0) + row.Computed.Height / 2;
    }

    public override bool HandlePointerRelease(float x, float y)
    {
        var row = _row;
        var pressed = _pressed;
        var dragging = _dragging;
        _row = _pressed = null;
        _scroller = null;
        _dragging = false;
        if (row == null) return false;

        if (!dragging)
        {
            // Not a drag: the click the press would have been, on what was pressed.
            if (pressed == null || !pressed.ContainsPoint(x, y)) return true;
            for (var element = pressed; element != null; element = element.Parent)
                if (element.OnClick != null)
                {
                    if (!element.Disabled) element.OnClick(element);
                    break;
                }

            return true;
        }

        row.TranslateY = 0;
        row.ZIndex = 0;
        row.SetClass("dragging", false);
        Unmark();
        if (_to != _from) OnMove?.Invoke(_from, _to);
        return true;
    }

    private void Unmark()
    {
        if (_marked == null) return;
        _marked.SetClass("drop-before", false);
        _marked.SetClass("drop-after", false);
        _marked = null;
    }
}
