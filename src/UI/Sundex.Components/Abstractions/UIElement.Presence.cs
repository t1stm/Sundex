using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Components.Panels;
using Sundex.Reactive;

namespace Sundex.Components.Abstractions;

/// <summary>
///     Enter (<c>in</c>) and exit (<c>out</c>) transitions for <c>&lt;if&gt;</c> and <c>&lt;each&gt;</c>
///     children (Svelte's <c>transition:</c>). Writes directly to the shown render values so property
///     transitions on the same element do not fight the presence animation.
/// </summary>
public abstract partial class UIElement
{
    private PresenceRun? _presence;

    /// <summary>Transition played when this element is inserted by <c>&lt;if&gt;</c> or <c>&lt;each&gt;</c>.</summary>
    [NamedSetting("in")]
    public PresenceTransition? In { get; set; }

    /// <summary>Transition played when this element is removed by <c>&lt;if&gt;</c> or <c>&lt;each&gt;</c>.</summary>
    [NamedSetting("out")]
    public PresenceTransition? Out { get; set; }

    /// <summary>True while this element is playing its <see cref="Out" /> transition before disposal.</summary>
    public bool IsExiting { get; private set; }

    internal bool CanExit => Out is { } exit && exit.Milliseconds + exit.Delay > 0 && Drawn && !Context.ReducedMotion;

    /// <summary>Plays <see cref="In" /> if configured and reduced motion is off.</summary>
    public void PlayEnter()
    {
        if (In is not { } enter || Context.ReducedMotion || enter.Milliseconds + enter.Delay <= 0) return;

        _presence?.Cancel();
        IsExiting = false;

        var targetOpacity = Opacity;
        var targetScaleX = _scaleX;
        var targetScaleY = _scaleY;
        var targetTranslateX = TranslateX;
        var targetTranslateY = TranslateY;

        var slideOriginalMaxHeight = MaxHeight;
        var slideFlex = enter.Kind == PresenceKind.Slide ? this as FlexPanel : null;
        var slideOriginalOverflowY = slideFlex?.OverflowY ?? Overflow.Visible;
        if (slideFlex != null) slideFlex.OverflowY = Overflow.Hidden;

        float ResolveSlideHeight()
        {
            if (Computed.Height > 0) return Computed.Height;
            var parentWidth = Parent?.Computed.Width > 0 ? Parent.Computed.Width : Context.ViewportWidth;
            var parentHeight = Parent?.Computed.Height > 0 ? Parent.Computed.Height : Context.ViewportHeight;
            return Measure(parentWidth, parentHeight).height;
        }

        var slideHeight = enter.Kind == PresenceKind.Slide ? ResolveSlideHeight() : 0f;

        void Apply(float t)
        {
            switch (enter.Kind)
            {
                case PresenceKind.Fade:
                    SetShownOpacity(targetOpacity * t);
                    break;
                case PresenceKind.Scale:
                    SetShownOpacity(targetOpacity * t);
                    SetShownScale(
                        enter.StartScale + (targetScaleX - enter.StartScale) * t,
                        enter.StartScale + (targetScaleY - enter.StartScale) * t);
                    break;
                case PresenceKind.Fly:
                    var ox = enter.OffsetX.Resolve(Computed.Width);
                    var oy = enter.OffsetY.Resolve(Computed.Height);
                    SetShownOpacity(targetOpacity * (enter.StartOpacity + (1f - enter.StartOpacity) * t));
                    SetShownTranslate(targetTranslateX + ox * (1f - t), targetTranslateY + oy * (1f - t));
                    break;
                case PresenceKind.Slide:
                    MaxHeight = slideHeight * t;
                    SetShownOpacity(targetOpacity * t);
                    break;
            }
        }

        void Finish()
        {
            switch (enter.Kind)
            {
                case PresenceKind.Fade:
                    SetShownOpacity(Opacity);
                    break;
                case PresenceKind.Scale:
                    SetShownOpacity(Opacity);
                    SetShownScale(_scaleX, _scaleY);
                    break;
                case PresenceKind.Fly:
                    SetShownOpacity(Opacity);
                    SetShownTranslate(TranslateX, TranslateY);
                    break;
                case PresenceKind.Slide:
                    MaxHeight = slideOriginalMaxHeight;
                    if (slideFlex != null) slideFlex.OverflowY = slideOriginalOverflowY;
                    SetShownOpacity(Opacity);
                    break;
            }
        }

        Apply(0f);
        StartPresence(enter, Apply, Finish);
    }

    /// <summary>
    ///     Starts <see cref="Out" />, making this element inert until finished and calling
    ///     <paramref name="onComplete" /> when done. Returns false when no exit transition will run.
    /// </summary>
    public bool PlayExit(Action onComplete)
    {
        if (!CanExit || Out is not { } exit) return false;

        _presence?.Cancel();
        IsExiting = true;
        PointerEvents = PointerEvents.None;
        Context.NotifyDetached(this);

        var startOpacity = _opacityShown;
        var startScaleX = _scaleXShown;
        var startScaleY = _scaleYShown;
        var startTranslateX = _translateXShown;
        var startTranslateY = _translateYShown;

        var slideFlex = exit.Kind == PresenceKind.Slide ? this as FlexPanel : null;
        if (slideFlex != null) slideFlex.OverflowY = Overflow.Hidden;
        var slideHeight = Computed.Height;

        void Apply(float t)
        {
            var inv = 1f - t;
            switch (exit.Kind)
            {
                case PresenceKind.Fade:
                    SetShownOpacity(startOpacity * inv);
                    break;
                case PresenceKind.Scale:
                    SetShownOpacity(startOpacity * inv);
                    SetShownScale(
                        startScaleX + (exit.StartScale - startScaleX) * t,
                        startScaleY + (exit.StartScale - startScaleY) * t);
                    break;
                case PresenceKind.Fly:
                    var ox = exit.OffsetX.Resolve(Computed.Width);
                    var oy = exit.OffsetY.Resolve(Computed.Height);
                    SetShownOpacity(startOpacity * (inv + exit.StartOpacity * t));
                    SetShownTranslate(startTranslateX + ox * t, startTranslateY + oy * t);
                    break;
                case PresenceKind.Slide:
                    MaxHeight = slideHeight * inv;
                    SetShownOpacity(startOpacity * inv);
                    break;
            }
        }

        StartPresence(exit, Apply, onComplete);
        return true;
    }

    private void StartPresence(PresenceTransition spec, Action<float> apply, Action finish)
    {
        var run = new PresenceRun(spec, apply, finish);
        _presence = run;
        TransitionScope.Run(() => Frame.Tick(() =>
        {
            if (run.Cancelled || IsDisposed) return false;
            if (run.Step()) return true;
            if (ReferenceEquals(_presence, run)) _presence = null;
            return false;
        }));
    }

    private void SetShownOpacity(float value)
    {
        _opacityShown = value;
        UpdateEffectiveOpacity();
    }

    private void SetShownScale(float x, float y)
    {
        _scaleXShown = x;
        _scaleYShown = y;
        UpdateTransform();
    }

    private void SetShownTranslate(float x, float y)
    {
        if (MathF.Abs(_translateXShown - x) < 1e-4f && MathF.Abs(_translateYShown - y) < 1e-4f) return;
        _translateXShown = x;
        _translateYShown = y;
        InvalidateCoordinates();
    }

    private sealed class PresenceRun(PresenceTransition spec, Action<float> apply, Action finish)
    {
        private readonly double _start = Frame.AnimationNow;
        public bool Cancelled { get; private set; }

        public void Cancel() => Cancelled = true;

        public bool Step()
        {
            var elapsed = Frame.AnimationNow - _start - spec.Delay;
            if (elapsed < 0) return true;
            var progress = spec.Milliseconds <= 0 ? 1.0 : Math.Clamp(elapsed / spec.Milliseconds, 0, 1);
            if (progress >= 1.0)
            {
                apply(1f);
                finish();
                return false;
            }

            apply((float)spec.Curve(progress));
            return true;
        }
    }
}
