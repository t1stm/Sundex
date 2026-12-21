using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Reactive;

namespace Sundex.Components.Abstractions;

/// <summary>
///     CSS transitions: a property named in <see cref="Transition" /> eases from what it shows to its new
///     value instead of jumping, whatever changed it: a state, a class, a binding or code. A property's
///     getter returns the value it was set to; what is drawn catches up over the transition. Nothing
///     eases before the element is first drawn, or while <see cref="UIContext.ReducedMotion" /> is on.
/// </summary>
public abstract partial class UIElement
{
    // Never ended. A value changes inside a style binding's effect, whose scope ends when the binding
    // next changes and would stop the transition part-way.
    private static readonly Scope TransitionScope = Scope.Root();

    private Dictionary<string, Tween>? _tweens;

    /// <summary>Which properties ease to a new value, and how: see <see cref="Transitions" />.</summary>
    [NamedSetting("transition")]
    public Transitions? Transition { get; set; }

    /// <summary>Whether <paramref name="property" /> is easing toward a value right now.</summary>
    public bool IsTransitioning(string property) => _tweens?.ContainsKey(property) == true;

    /// <summary>
    ///     Shows <paramref name="target" /> through <paramref name="show" />, at once or over
    ///     <paramref name="property" />'s transition, starting from <paramref name="shown" />: what is on
    ///     screen now, so a change part-way through a transition turns around from where it got to.
    /// </summary>
    protected void Transit(string property, Vector4 shown, Vector4 target, Action<Vector4> show)
    {
        var spec = Drawn && !Context.ReducedMotion ? Transition?.For(property) : null;
        if (spec is not { } transition || transition.Milliseconds + transition.Delay <= 0 || shown == target)
        {
            if (_tweens?.Remove(property, out var running) == true) running.Done = true;
            show(target);
            return;
        }

        _tweens ??= [];
        if (_tweens.TryGetValue(property, out var tween))
        {
            tween.Restart(shown, target, transition, show);
            return;
        }

        tween = new Tween(shown, target, transition, show);
        _tweens[property] = tween;
        TransitionScope.Run(() => Frame.Tick(() =>
        {
            if (tween.Done || IsDisposed) return false;
            if (tween.Step()) return true;
            _tweens.Remove(property);
            return false;
        }));
    }

    /// <inheritdoc cref="Transit(string, Vector4, Vector4, Action{Vector4})" />
    protected void Transit(string property, float shown, float target, Action<float> show) =>
        Transit(property, new Vector4(shown, 0, 0, 0), new Vector4(target, 0, 0, 0), value => show(value.X));

    private sealed class Tween(Vector4 from, Vector4 to, Transitions.Spec spec, Action<Vector4> show)
    {
        private Vector4 _from = from, _to = to;
        private Transitions.Spec _spec = spec;
        private Action<Vector4> _show = show;
        private double _start = Frame.AnimationNow;
        public bool Done;

        public void Restart(Vector4 from, Vector4 to, Transitions.Spec spec, Action<Vector4> show)
        {
            (_from, _to, _spec, _show, _start) = (from, to, spec, show, Frame.AnimationNow);
        }

        /// <summary>Shows the next frame's value; false once the target is shown.</summary>
        public bool Step()
        {
            var elapsed = Frame.AnimationNow - _start - _spec.Delay;
            if (elapsed < 0) return true;
            var progress = _spec.Milliseconds <= 0 ? 1 : Math.Clamp(elapsed / _spec.Milliseconds, 0, 1);
            _show(progress >= 1 ? _to : Vector4.Lerp(_from, _to, (float)_spec.Curve(progress)));
            return progress < 1;
        }
    }
}
