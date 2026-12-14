using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Core.Renderer.Planes;

namespace Sundex.Components.Panels;

/// <summary>
///     Two-pane resizable split container (horizontal or vertical) with a draggable gutter, min/max size clamps,
///     and optional collapse of the first pane. Place two child elements inside it; the gutter is managed internally.
/// </summary>
[MarkupTag("split-pane")]
public sealed class SplitPane : Panel
{
    private readonly GutterHandle _gutter;

    public SplitPane(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Horizontal;
        _gutter = new GutterHandle(context, this);
    }

    public override string Tag => "split-pane";

    /// <summary>Fraction of available size assigned to the first pane (0..1) when <see cref="FirstSize" /> is null.</summary>
    public float SplitRatio
    {
        get;
        set
        {
            var clamped = Math.Clamp(value, 0.05f, 0.95f);
            if (MathF.Abs(field - clamped) < 1e-4f) return;
            UpdateSetDirty(ref field, clamped);
            OnSplitChanged?.Invoke(this);
        }
    } = 0.25f;

    /// <summary>Optional explicit pixel size of the first pane (overrides <see cref="SplitRatio" /> when set).</summary>
    public float? FirstSize
    {
        get;
        set
        {
            if (field == value) return;
            UpdateSetDirty(ref field, value);
            OnSplitChanged?.Invoke(this);
        }
    }

    public float MinFirst { get; set; } = 80f;
    public float MinSecond { get; set; } = 80f;
    public float GutterSize { get; set; } = 5f;

    public bool Collapsed
    {
        get;
        set
        {
            if (field == value) return;
            UpdateSetDirty(ref field, value);
            OnSplitChanged?.Invoke(this);
        }
    }

    public Action<SplitPane>? OnSplitChanged { get; set; }

    public UIElement? FirstPane => Children.Count > 0 ? Children[0] : null;
    public UIElement? SecondPane => Children.Count > 1 ? Children[1] : null;

    protected override void DrawSelf(UIContext context)
    {
        base.DrawSelf(context);
        if (Children.Count >= 2 && !Collapsed)
            _gutter.DrawTo(context);
    }

    public override void StopRendering()
    {
        base.StopRendering();
        _gutter.StopRendering();
    }

    public override UIElement? HitTest(float x, float y)
    {
        if (!Visible || PointerEvents == PointerEvents.None) return null;
        if (Children.Count >= 2 && !Collapsed && _gutter.HitTest(x, y) is { } gHit)
            return gHit;
        return base.HitTest(x, y);
    }

    protected override void DoLayout()
    {
        base.DoLayout();
        if (Children.Count == 0) return;

        var totalW = MathF.Max(0f, Computed.Width);
        var totalH = MathF.Max(0f, Computed.Height);
        var horizontal = Direction == LayoutDirection.Horizontal;
        var primary = horizontal ? totalW : totalH;

        if (Children.Count == 1)
        {
            PlacePane(Children[0], 0, 0, totalW, totalH);
            return;
        }

        var first = Children[0];
        var second = Children[1];

        if (Collapsed)
        {
            first.Visible = false;
            second.Visible = true;
            PlacePane(second, 0, 0, totalW, totalH);
            return;
        }

        first.Visible = true;
        second.Visible = true;
        var usable = MathF.Max(0f, primary - GutterSize);
        var rawFirst = FirstSize ?? (usable * SplitRatio);
        var maxFirst = MathF.Max(MinFirst, usable - MinSecond);
        var firstExtent = Math.Clamp(rawFirst, MathF.Min(MinFirst, usable), MathF.Min(maxFirst, usable));
        var secondExtent = MathF.Max(0f, usable - firstExtent);

        if (horizontal)
        {
            PlacePane(first, 0, 0, firstExtent, totalH);
            PlaceGutter(firstExtent, 0, GutterSize, totalH);
            PlacePane(second, firstExtent + GutterSize, 0, secondExtent, totalH);
        }
        else
        {
            PlacePane(first, 0, 0, totalW, firstExtent);
            PlaceGutter(0, firstExtent, totalW, GutterSize);
            PlacePane(second, 0, firstExtent + GutterSize, totalW, secondExtent);
        }
    }

    private void PlacePane(UIElement pane, float x, float y, float w, float h)
    {
        pane.X = x;
        pane.Y = y;
        pane.ParentAssignedWidth = w;
        pane.ParentAssignedHeight = h;
        pane.InvalidateCoordinates();
        pane.Layout();
    }

    private void PlaceGutter(float x, float y, float w, float h)
    {
        _gutter.Parent = this;
        _gutter.Index = Index + 5;
        _gutter.X = x;
        _gutter.Y = y;
        _gutter.Width = w;
        _gutter.Height = h;
        _gutter.InvalidateCoordinates();
        _gutter.Layout();
    }

    internal void DragTo(float pointerX, float pointerY)
    {
        var horizontal = Direction == LayoutDirection.Horizontal;
        var origin = horizontal ? Computed.AbsoluteX : Computed.AbsoluteY;
        var total = horizontal ? Computed.Width : Computed.Height;
        var usable = MathF.Max(1f, total - GutterSize);
        var maxFirst = MathF.Max(MinFirst, usable - MinSecond);
        var next = Math.Clamp((horizontal ? pointerX : pointerY) - origin, MathF.Min(MinFirst, usable), MathF.Min(maxFirst, usable));
        if (FirstSize.HasValue)
            FirstSize = next;
        else
            SplitRatio = next / usable;
    }

    private sealed class GutterHandle : Panel
    {
        private readonly SplitPane _owner;

        public GutterHandle(UIContext context, SplitPane owner) : base(context)
        {
            _owner = owner;
            Background = new ColoredPlane { Color = new Vector4(0.24f, 0.28f, 0.36f, 0.85f) };
            UpdateCursorOnHover = true;
        }

        public override string Tag => "split-gutter";

        public override bool HandlePress(float x, float y)
        {
            _owner.DragTo(x, y);
            return true;
        }

        public override void HandlePointerDrag(float x, float y) => _owner.DragTo(x, y);
    }
}
