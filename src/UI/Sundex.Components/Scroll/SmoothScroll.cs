using Sundex.Reactive;

namespace Sundex.Components.Scroll;

/// <summary>CSS <c>scroll-behavior</c>: whether scrolling jumps or glides.</summary>
public enum ScrollBehavior
{
    Auto,

    /// <summary>A wheel notch, <c>CenterOn</c> and <c>ScrollIntoView</c> glide to where they go, on Chromium's curves.</summary>
    Smooth
}

/// <summary>
///     One axis of a smooth scroll, on Chromium's curves. A wheel notch eases in and out over 6 to 12 frames,
///     fewer the further it goes, and a notch that arrives part-way retargets the glide without losing its
///     speed. A programmatic scroll (<c>behavior: 'smooth'</c>) takes √distance frames on a quick start and a
///     long settle.
/// </summary>
internal sealed class SmoothScroll(Func<float> read, Action<float> write, Func<float> max)
{
    private const double FrameMs = 1000.0 / 60;
    private static readonly Func<double, double> Programmatic = Ease.Bezier(0.4, 0, 0, 1);

    private Func<double, double> _curve = Programmatic;
    private float _from, _target;
    private double _start, _duration;

    public bool Running { get; private set; }

    /// <summary>Where it is going: the target while easing, the position otherwise.</summary>
    public float Destination => Running ? _target : read();

    /// <summary>A wheel's glide to <paramref name="target" />.</summary>
    public void Wheel(float target) => Start(target, true);

    /// <summary>A programmatic glide to <paramref name="target" />.</summary>
    public void To(float target) => Start(target, false);

    /// <summary>Stops where it is: a direct write of the position, a drag of the thumb.</summary>
    public void Stop() => Running = false;

    private void Start(float target, bool wheel)
    {
        target = Math.Clamp(target, 0, max());
        var now = Frame.AnimationNow;
        var from = Running ? Position(now) : read();
        var delta = target - from;
        if (Math.Abs(delta) < 0.01f)
        {
            Running = false;
            write(target);
            return;
        }

        if (wheel)
        {
            _duration = Math.Clamp(14 - Math.Abs(delta) / 60, 6, 12) * FrameMs;
            // The new segment starts at the old one's speed: its first control point scaled to that slope.
            var slope = Running ? Math.Clamp(Velocity(now) * _duration / delta, -1000, 1000) : 0;
            _curve = Ease.Bezier(0.42, 0.42 * slope, 0.58, 1);
        }
        else
        {
            _duration = Math.Sqrt(Math.Abs(delta)) * FrameMs;
            _curve = Programmatic;
        }

        _from = from;
        _target = target;
        _start = now;
        if (Running) return;
        Running = true;
        Frame.Tick(Step);
    }

    private float Position(double now) => _from + (_target - _from) * (float)_curve(Math.Clamp((now - _start) / _duration, 0, 1));

    /// <summary>Pixels per ms.</summary>
    private double Velocity(double now) => (Position(now + 0.5) - Position(now - 0.5)) / 1.0;

    private bool Step()
    {
        if (!Running) return false;
        var now = Frame.AnimationNow;
        // The range can shrink under the scroll: the content reflowed.
        var limit = max();
        var end = Math.Clamp(_target, 0, limit);
        if (now - _start >= _duration)
        {
            Running = false;
            write(end);
            return false;
        }

        write(Math.Clamp(Position(now), 0, limit));
        return true;
    }

    /// <summary>A mouse wheel's notches come whole; a touchpad's fractional deltas go straight to the position, as browsers apply them.</summary>
    public static bool IsNotch(float delta) => delta != 0 && MathF.Abs(delta - MathF.Round(delta)) < 0.001f;
}
