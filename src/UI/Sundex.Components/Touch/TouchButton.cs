using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Engine.Input;

namespace Sundex.Components.Touch;

/// <summary>
///     A button for a game's touch controls. It works together with the other controls, each under its own finger, and
///     says whether it's held.
/// </summary>
[MarkupTag("touch-button")]
public class TouchButton : Button
{
    private int? _finger;

    public TouchButton(UIContext context) : base(context) => Focusable = false;

    public TouchButton(UIContext context, string label, string? font = null) : base(context, label, font: font) => Focusable = false;

    public override string Tag => "touch-button";

    /// <summary>Whether a finger is on it.</summary>
    public bool Held => _finger is not null;

    /// <summary>Called when a finger comes down on it, which is sooner than a click.</summary>
    public Action? OnPress { get; set; }

    public override bool HandleTouch(in TouchPoint point)
    {
        if (point.Phase == TouchPhase.Began)
        {
            if (_finger is not null) return true;
            _finger = point.Id;
            OnPress?.Invoke();
        }
        else if (point.IsOver && _finger == point.Id)
        {
            _finger = null;
        }

        IsPressed = Held;
        SyncPointerState();
        return true;
    }

    /// <summary>Lets go of it, for when the controls are taken off the screen.</summary>
    public void Release()
    {
        _finger = null;
        IsPressed = false;
        SyncPointerState();
    }
}
