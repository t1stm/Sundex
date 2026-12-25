using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Components.Panels;

namespace Sundex.Components.Scroll;

/// <summary>
///     Vertical scroll container: stacks its children top-to-bottom, offsets them by
///     <see cref="ScrollY" />, clips them to its bounds (scissor via <see cref="UIElement.ApplyClip" />),
///     handles wheel input, and hosts a draggable <see cref="ScrollBar" /> at its right edge.
///     The bar overlays the content's right edge and hides while the content fits. Its gutter
///     stays reserved either way, so rows don't reflow when it comes and goes.
/// </summary>
[MarkupTag("scroll-view")]
public class ScrollView : Panel
{
    // Breathing room on both sides: between the rightmost content and the bar
    // itself (on top of the bar's own width), mirrored on the left so content
    // isn't flush against one edge and gapped from the other.
    private const float ScrollBarGutter = 6f;

    private readonly ScrollBar _bar;
    private float[] _heightsCache = [];
    private Vector4i? _inheritedClip;
    private UIElement? _reveal;
    private float _scrollY;

    public ScrollView(UIContext context) : base(context)
    {
        SetInitialLayout(LayoutDirection.Vertical);
        _bar = new ScrollBar(context, this)
        {
            OnScrolled = bar => ScrollY = bar.Percentage * MaxScroll
        };
    }

    public override string Tag => "scroll-view";

    /// <summary>The width a child may fill: the box less the padding and the bar's reserved gutter.</summary>
    protected float InnerWidth => Math.Max(0, Computed.Width - 2 * Padding - _bar.Width.Value - 2 * ScrollBarGutter);

    /// <summary>Total stacked height of the children, computed during layout.</summary>
    public float ContentHeight { get; private set; }

    /// <summary>Maximum scroll offset; 0 when the content fits.</summary>
    public float MaxScroll { get; private set; }

    /// <summary>Pixels scrolled per wheel notch.</summary>
    public float WheelSpeed { get; set; } = 48;

    /// <summary>Whether a wheel notch glides or jumps.</summary>
    [NamedSetting("scroll-behavior")]
    public ScrollBehavior ScrollBehavior { get; set; }

    /// <summary>The scroll. Setting it jumps there, and stops a glide on the way.</summary>
    public float ScrollY
    {
        get => _scrollY;
        set
        {
            _smooth?.Stop();
            SetScrollY(value);
        }
    }

    private SmoothScroll? _smooth;

    private void SetScrollY(float value)
    {
        if (IsDisposed) return;
        var clamped = Math.Clamp(value, 0, MaxScroll);
        if (Math.Abs(_scrollY - clamped) < 0.0001f) return;
        _scrollY = clamped;
        InvalidateLayout();
    }

    /// <summary>
    ///     Scrolls just far enough to show <paramref name="child" /> whole. Applied on the next
    ///     layout, so it also works before the view's first one, when there is no scroll range yet.
    /// </summary>
    public void ScrollIntoView(UIElement child)
    {
        _reveal = child;
        InvalidateLayout();
    }

    public override bool CanPan(bool vertical) => vertical && MaxScroll > 0;

    public override void Pan(Vector2 by) => ScrollY -= by.Y;

    public override bool HandleScroll(Vector2 scrollDelta)
    {
        if (MaxScroll <= 0) return false;
        if (ScrollBehavior == ScrollBehavior.Smooth && SmoothScroll.IsNotch(scrollDelta.Y))
        {
            _smooth ??= new SmoothScroll(() => _scrollY, SetScrollY, () => MaxScroll);
            _smooth.Wheel(_smooth.Destination - scrollDelta.Y * WheelSpeed);
        }
        else
        {
            ScrollY -= scrollDelta.Y * WheelSpeed;
        }

        return true;
    }

    protected override void DoLayout()
    {
        var innerWidth = InnerWidth;
        var innerHeight = Math.Max(0, Computed.Height - 2 * Padding);

        // Measure once, then stack with the scroll offset applied.
        // Reused across layout passes - this runs every scroll frame.
        if (_heightsCache.Length < Children.Count)
            _heightsCache = new float[Children.Count];
        var heights = _heightsCache;
        ContentHeight = 0;
        for (var index = 0; index < Children.Count; index++)
        {
            heights[index] = Children[index].Measure(innerWidth, innerHeight).height;
            ContentHeight += heights[index] + (index > 0 ? Spacing : 0);
        }

        MaxScroll = Math.Max(0, ContentHeight - innerHeight);
        _scrollY = Math.Clamp(_scrollY, 0, MaxScroll);

        // A pending ScrollIntoView, kept until the view has a height to show the child in.
        if (_reveal != null && innerHeight > 0)
        {
            var index = Children.IndexOf(_reveal);
            var top = 0f;
            for (var row = 0; row < index; row++) top += heights[row] + Spacing;
            _scrollY = index switch
            {
                >= 0 when top < _scrollY => top,
                >= 0 when top + heights[index] > _scrollY + innerHeight =>
                    Math.Min(top + heights[index] - innerHeight, MaxScroll),
                _ => _scrollY
            };
            _reveal = null;
        }

        var offset = -_scrollY;
        for (var index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            child.X = ScrollBarGutter;
            child.Y = offset;
            // Percent-width rows fill this reserved (bar-inset) width instead of the
            // full box, so they don't render underneath the bar. Fixed-width children
            // (e.g. a centered dialog element) are left to their own declared width.
            child.ParentAssignedWidth = child.Width.IsPercentage ? innerWidth : null;
            offset += heights[index] + Spacing;
        }

        base.DoLayout(); // background + children layout

        _bar.Visible = MaxScroll > 0;
        _bar.Index = Index + 2; // above content rows for hit-testing/render order
        _bar.ScrollBlock.Height = LiteralOrComputable.Percent(
            ContentHeight > 0 ? Math.Clamp(100f * innerHeight / ContentHeight, 10, 100) : 100);
        _bar.SetPercentage(MaxScroll > 0 ? _scrollY / MaxScroll : 0);
        _bar.Layout();

        ApplyClip(_inheritedClip);
    }

    /// <summary>It scrolls what doesn't fit, so a column may squeeze it to nothing (CSS's min-height 0 for an overflow box).</summary>
    public override bool CanCollapseY => true;

    /// <summary>
    ///     With no height of its own, the view is as tall as its content, so a box sized to what it holds can hold
    ///     one; a column with a height to divide still squeezes it (<see cref="CanCollapseY" />).
    /// </summary>
    public override (float width, float height) Measure(float parentWidth, float parentHeight)
    {
        var (width, height) = base.Measure(parentWidth, parentHeight);
        if (!Height.Auto && (Height.Value != 0 || Height.IsPercentage)) return (width, height);

        var innerWidth = Math.Max(0, (width > 0 ? width : parentWidth) - 2 * Padding - _bar.Width.Value - 2 * ScrollBarGutter);
        var content = 0f;
        for (var index = 0; index < Children.Count; index++)
            content += Children[index].Measure(innerWidth, parentHeight).height + (index > 0 ? Spacing : 0);
        return (width, content + 2 * Padding);
    }

    /// <summary>Clips the content children to this view's bounds, intersected with any outer clip.</summary>
    public override void ApplyClip(Vector4i? clip)
    {
        _inheritedClip = clip;
        var x = (int)Computed.AbsoluteX;
        var y = (int)Computed.AbsoluteY;
        var own = IntersectClip(new Vector4i(x, y, x + (int)Computed.Width, y + (int)Computed.Height), clip);

        foreach (var child in Children) child.ApplyClip(own);
        if (Background != null) Background.ClipRect = clip;
        _bar.ApplyClip(clip);
    }

    protected override void OnTransformChanged()
    {
        base.OnTransformChanged();
        _bar.UpdateTransform();
    }

    public override UIElement? HitTest(float x, float y)
    {
        // Content is clipped to the bounds, so hits outside them must not reach the
        // (visually hidden) overflowing children.
        if (!Visible || !ContainsPoint(x, y)) return null;
        var best = base.HitTest(x, y);
        var bar = _bar.HitTest(x, y);
        return bar != null && (best == null || bar.Index >= best.Index) ? bar : best;
    }

    public override void DrawTo(UIContext ctx)
    {
        if (!Visible) return;
        base.DrawTo(ctx);
        _bar.DrawTo(ctx);
    }

    public override void Update(UIContext uiContext)
    {
        base.Update(uiContext);
        _bar.Update(uiContext);
    }

    public override void StopRendering()
    {
        base.StopRendering();
        _bar.StopRendering();
    }

    public override void InvalidateLayout()
    {
        base.InvalidateLayout();
        _bar.InvalidateLayout();
    }

    public override void InvalidateCoordinates()
    {
        base.InvalidateCoordinates();
        _bar.InvalidateCoordinates();
    }
}