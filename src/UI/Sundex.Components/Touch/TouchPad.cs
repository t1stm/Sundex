using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Panels;
using Sundex.Engine.Input;

namespace Sundex.Components.Touch;

/// <summary>An area of the screen that turns the camera with the finger that drags across it.</summary>
[MarkupTag("touch-pad")]
public class TouchPad(UIContext context) : Panel(context)
{
    private int? _finger;
    private Vector2 _moved;

    public override string Tag => "touch-pad";

    /// <summary>The movement in logical pixels since the last call.</summary>
    public Vector2 TakeMovement()
    {
        var moved = _moved;
        _moved = Vector2.Zero;
        return moved;
    }

    public override bool HandleTouch(in TouchPoint point)
    {
        if (point.Phase == TouchPhase.Began) _finger ??= point.Id;
        if (_finger != point.Id) return true;
        _moved += point.Delta;
        if (point.IsOver) _finger = null;
        return true;
    }

    /// <summary>Lets go of it, for when the controls are taken off the screen.</summary>
    public void Release()
    {
        _finger = null;
        _moved = Vector2.Zero;
    }
}
