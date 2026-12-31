using OpenTK.Mathematics;
using Sundex.Components.Abstractions;

namespace Sundex.Components.Panels;

/// <summary>What an off-screen box does with its contents (CSS <c>content-visibility</c>).</summary>
public enum ContentVisibility
{
    /// <summary>Lays them out like any others.</summary>
    Visible,

    /// <summary>Leaves them alone until the box is near the visible part of its scroller.</summary>
    Auto
}

public partial class FlexPanel
{
    /// <summary>
    ///     How far outside the window a box is still kept live, in logical pixels: enough that Tab and the
    ///     arrow keys always find the next row, and that a row is ready before it scrolls in.
    /// </summary>
    private const float SkipMargin = 256;

    private bool _placed;

    private bool CanSkip => ContentVisibility == ContentVisibility.Auto && Parent is FlexPanel && !IsExiting;

    private Vector4 VisiblePart(Vector4? outer)
    {
        var box = Computed;
        var own = new Vector4(box.AbsoluteX, box.AbsoluteY, box.AbsoluteX + box.Width, box.AbsoluteY + box.Height);
        return outer is not { } within
            ? own
            : new Vector4(Math.Max(own.X, within.X), Math.Max(own.Y, within.Y), Math.Min(own.Z, within.Z), Math.Min(own.W, within.W));
    }

    /// <summary>
    ///     Places this box, and nothing in it, when it lies outside the window its parent is laid out in.
    ///     Returns false when it has to be laid out in full, which <see cref="UIElement.PlaceChild" /> then does.
    /// </summary>
    internal bool PlaceSkipped(float x, float y, float width, float height)
    {
        _placed = true;
        if (!CanSkip || Parent is not { } parent || Context.LayoutWindow is not { } window || parent.EffectiveTransform != null)
            return false;

        var left = parent.Computed.AbsoluteX + x;
        var top = parent.Computed.AbsoluteY + y;
        if (left + width >= window.X - SkipMargin && left <= window.Z + SkipMargin &&
            top + height >= window.Y - SkipMargin && top <= window.W + SkipMargin)
            return false;

        IsSkipped = true;
        if (Drawn) StopRendering();
        PlaceBoxOnly(x, y, width, height);
        return true;
    }

    /// <summary>Lays the contents out again, wherever the box went meanwhile, and draws them.</summary>
    internal void PlaceUnskipped(float x, float y, float width, float height)
    {
        IsSkipped = false;
        InvalidateCoordinates();
        PlaceChild(this, x, y, width, height);
        if (Parent is { Drawn: true }) DrawTo(Context);
    }

    public override void DrawTo(UIContext ctx)
    {
        // Until its parent has placed it, a new row can't tell whether it is on screen. Most of a long list
        // isn't, so it waits for that rather than queue everything in it and take it out again.
        IsSkipped = CanSkip && (IsSkipped || !_placed);
        if (IsSkipped) return;
        base.DrawTo(ctx);
    }
}
