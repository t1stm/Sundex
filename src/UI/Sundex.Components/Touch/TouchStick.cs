using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Panels;
using Sundex.Engine.Input;

namespace Sundex.Components.Touch;

/// <summary>
///     A movement stick for a touch screen. The element is the area that takes the finger. The stick is centred where
///     the finger comes down, and rests in the area's lower left corner. Style its parts with the classes
///     <c>touch-stick-ring</c> and <c>touch-stick-thumb</c>.
/// </summary>
[MarkupTag("touch-stick")]
public class TouchStick : Panel
{
    // How far past the ring the finger has to be for Pushed.
    private const float PushedReach = 1.45f;

    private readonly Panel _ring, _thumb;
    private int? _finger;
    private Vector2 _center, _offset;

    public TouchStick(UIContext context) : base(context)
    {
        _ring = new Panel(context) { PointerEvents = PointerEvents.None };
        _thumb = new Panel(context) { PointerEvents = PointerEvents.None };
        _ring.Classes.Add("touch-stick-ring");
        _thumb.Classes.Add("touch-stick-thumb");
        Children = [_ring, _thumb];
    }

    public override string Tag => "touch-stick";

    /// <summary>The distance from the middle at which the stick is all the way out, in logical pixels.</summary>
    [NamedSetting("stick-radius")]
    public float StickRadius { get; set; } = 56f;

    /// <summary>The distance from the area's lower left corner to the resting stick's middle, in logical pixels.</summary>
    [NamedSetting("stick-rest")]
    public float StickRest { get; set; } = 110f;

    /// <summary>Which way the stick points, with X to the right and Y up. Its length is 1 when it's all the way out.</summary>
    public Vector2 Value
    {
        get
        {
            if (_finger is null) return Vector2.Zero;
            var out1 = _offset / StickRadius;
            // Near the middle it's still, so that a resting thumb doesn't creep.
            var length = out1.Length;
            if (length < 0.12f) return Vector2.Zero;
            var scaled = Math.Min((length - 0.12f) / 0.88f, 1f) / length;
            return new Vector2(out1.X, -out1.Y) * scaled;
        }
    }

    /// <summary>Whether a finger is on it.</summary>
    public bool Held => _finger is not null;

    /// <summary>Whether the finger is well past the ring, such as to run.</summary>
    public bool Pushed => _finger is not null && _offset.Length > StickRadius * PushedReach;

    public override bool HandleTouch(in TouchPoint point)
    {
        if (point.Phase == TouchPhase.Began && _finger is null)
        {
            _finger = point.Id;
            _center = point.Position - new Vector2(Computed.AbsoluteX, Computed.AbsoluteY);
        }

        if (_finger != point.Id) return true;
        _offset = point.Position - new Vector2(Computed.AbsoluteX, Computed.AbsoluteY) - _center;
        if (point.IsOver) Release();
        InvalidateLayout();
        return true;
    }

    /// <summary>Lets go of it, for when the controls are taken off the screen.</summary>
    public void Release()
    {
        _finger = null;
        _offset = Vector2.Zero;
        InvalidateLayout();
    }

    protected override void DoLayout()
    {
        var center = _finger is null ? new Vector2(StickRest, Computed.Height - StickRest) : _center;
        var thumb = _offset.Length > StickRadius ? _offset * (StickRadius / _offset.Length) : _offset;
        Place(_ring, center);
        Place(_thumb, center + thumb);
        base.DoLayout();
    }

    private static void Place(Panel part, Vector2 center)
    {
        part.X = center.X - part.Width.Value * 0.5f;
        part.Y = center.Y - part.Height.Value * 0.5f;
    }
}
