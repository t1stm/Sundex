using OpenTK.Mathematics;
using Sundex.Reactive;

namespace Sundex.Components.Abstractions.Values;

/// <summary>How a View Transition snapshot is sized inside its morphing group box.</summary>
public enum ViewTransitionFit
{
    /// <summary>Stretch the snapshot to fill the group's current box (CSS <c>object-fit: fill</c>).</summary>
    Stretch,

    /// <summary>Keep the snapshot at its captured size, top-left aligned inside the group (CSS <c>object-fit: none</c>).</summary>
    None,

    /// <summary>
    ///     Match the group's current width while preserving the snapshot's captured aspect ratio, top-aligned
    ///     (CSS View Transitions UA default <c>width: 100%; height: auto</c>).
    /// </summary>
    MatchWidth
}

/// <summary>Per-name animation and compositing rules for a shared-element transition group.</summary>
public sealed record ViewTransitionGroupOptions
{
    public static readonly ViewTransitionGroupOptions Default = new();

    /// <summary>Duration override in milliseconds; null inherits <see cref="ViewTransitionOptions.Milliseconds" />.</summary>
    public double? Milliseconds { get; init; }

    /// <summary>Easing curve override; null inherits <see cref="ViewTransitionOptions.Curve" />.</summary>
    public Func<double, double>? Curve { get; init; }

    /// <summary>Stacking order among active transition groups; higher draws on top.</summary>
    public int ZIndex { get; init; }

    /// <summary>Whether to scissor the group to its current interpolated box (CSS <c>overflow: clip</c>).</summary>
    public bool Clip { get; init; }

    /// <summary>How snapshots map into the morphing group box.</summary>
    public ViewTransitionFit Fit { get; init; } = ViewTransitionFit.Stretch;

    /// <summary>
    ///     Whether to draw the old snapshot when both old and new states exist. Set false to match
    ///     CSS <c>::view-transition-old { display: none }</c>.
    /// </summary>
    public bool ShowOld { get; init; } = true;

    /// <summary>
    ///     Whether old fades 1→0 and new fades 0→1 during the morph. Set false to draw snapshots at full
    ///     opacity (matching CSS <c>::view-transition-new { animation: none }</c> or sliding swaps).
    /// </summary>
    public bool Crossfade { get; init; } = true;

    /// <summary>Optional exit slide for the old snapshot when both states exist, as a fraction of group size.</summary>
    public Vector2 OldExitSlide { get; init; }

    /// <summary>Optional enter slide for the new snapshot when both states exist, as a fraction of group size.</summary>
    public Vector2 NewEnterSlide { get; init; }

    /// <summary>Optional enter slide when only the new state exists (<c>:only-child</c>), as a fraction of group size.</summary>
    public Vector2 OnlyNewEnterSlide { get; init; }

    /// <summary>Optional exit slide when only the old state exists (<c>:only-child</c>), as a fraction of group size.</summary>
    public Vector2 OnlyOldExitSlide { get; init; }

    /// <summary>Optional rounded corner radius in UI pixels clipped onto the snapshots.</summary>
    public float BorderRadius { get; init; }
}

/// <summary>Configuration for <see cref="UIContext.StartViewTransition" />.</summary>
public sealed record ViewTransitionOptions
{
    public static readonly ViewTransitionOptions Default = new();

    /// <summary>Default duration in milliseconds for every group without its own override.</summary>
    public double Milliseconds { get; init; } = 320;

    /// <summary>Default easing curve for every group without its own override.</summary>
    public Func<double, double> Curve { get; init; } = Ease.Bezier(0.2, 0.7, 0.3, 1);

    /// <summary>Per-<see cref="UIElement.ViewTransitionName" /> overrides.</summary>
    public IReadOnlyDictionary<string, ViewTransitionGroupOptions>? Groups { get; init; }

    /// <summary>Invoked when the transition completes or is cancelled.</summary>
    public Action? OnComplete { get; init; }

    internal ViewTransitionGroupOptions For(string name) =>
        Groups is not null && Groups.TryGetValue(name, out var options) ? options : ViewTransitionGroupOptions.Default;
}

/// <summary>Read-only state of one active View Transition group for inspection and testing.</summary>
public readonly record struct ViewTransitionGroupState(
    string Name,
    Vector4 CurrentRect,
    Vector4 OldRect,
    Vector4 NewRect,
    bool HasOld,
    bool HasNew,
    float OldOpacity,
    float NewOpacity,
    Vector2 OldOffset,
    Vector2 NewOffset,
    int ZIndex,
    bool Clip,
    ViewTransitionFit Fit,
    double Progress);
