using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;

namespace Sundex.Components.Panels;

/// <summary>
///     The children of a markup <c>&lt;if&gt;</c> or <c>&lt;each&gt;</c>. Inside a
///     <see cref="FlexPanel" /> it takes no space of its own: its children are laid out as that
///     panel's (CSS <c>display: contents</c>). Anywhere else it is an ordinary flex box.
/// </summary>
[MarkupTag("region")]
public class Region(UIContext context) : FlexPanel(context)
{
    public override string Tag => "region";

    /// <summary>Whether a flex parent is laying the children out, which leaves this nothing to do.</summary>
    public bool IsContents => Parent is FlexPanel;

    protected override void DoLayout()
    {
        if (!IsContents) base.DoLayout();
    }

    // The parent lays these children out right after placing the region, so they being marked
    // once the region's own pass is over is expected, not a reason for another pass.
    protected override bool ChildrenNeedLayout() => !IsContents && base.ChildrenNeedLayout();

    /// <summary>A region has no area of its own to click: only its children do.</summary>
    public override UIElement? HitTest(float x, float y)
    {
        if (!IsContents) return base.HitTest(x, y);
        if (!Visible || PointerEvents == PointerEvents.None) return null;
        return HitTestChildren(x, y);
    }

    /// <summary>Disposes every child: what a branch or a row built ends with it.</summary>
    public void Clear()
    {
        for (var index = Children.Count - 1; index >= 0; index--) Children[index].Dispose();
    }

    /// <summary>Whether any non-exiting child in this region has an active <c>out</c> transition.</summary>
    public bool HasActiveExit
    {
        get
        {
            if (Context.ReducedMotion) return false;
            foreach (var child in Children)
            {
                if (child.IsExiting) continue;
                if (child is Region nested && nested.HasActiveExit) return true;
                if (child.CanExit) return true;
            }

            return false;
        }
    }

    /// <summary>Starts <c>in</c> transitions on newly mounted children (walking through nested regions).</summary>
    public void PlayEnterChildren()
    {
        foreach (var child in Children)
        {
            if (child is Region nested) nested.PlayEnterChildren();
            else child.PlayEnter();
        }
    }

    /// <summary>
    ///     Starts <c>out</c> transitions on children that have one (leaving them drawn and inert until
    ///     finished), and disposes the rest immediately. Calls <paramref name="onAllDone" /> once every
    ///     child has finished and been disposed.
    /// </summary>
    public void Leave(Action? onAllDone = null)
    {
        var snapshot = Children.ToArray();
        var remaining = 0;

        void OneDone(UIElement child)
        {
            if (!child.IsDisposed) child.Dispose();
            if (--remaining == 0) onAllDone?.Invoke();
        }

        foreach (var child in snapshot)
        {
            if (child.IsExiting) continue;
            if (child is Region nested)
            {
                if (nested.HasActiveExit)
                {
                    remaining++;
                    nested.Leave(() => OneDone(nested));
                }
                else
                {
                    nested.Dispose();
                }
            }
            else if (child.PlayExit(() => OneDone(child)))
            {
                remaining++;
            }
            else
            {
                child.Dispose();
            }
        }

        if (remaining == 0) onAllDone?.Invoke();
    }

    /// <summary>Puts the children in the given order, keeping the ones already here.</summary>
    public void Order(IReadOnlyList<UIElement> order)
    {
        var same = order.Count == Children.Count;
        for (var index = 0; same && index < order.Count; index++) same = ReferenceEquals(order[index], Children[index]);
        if (same) return;
        Children.Clear();
        Children.AddRange(order);
        InvalidateMeasure();
    }
}
