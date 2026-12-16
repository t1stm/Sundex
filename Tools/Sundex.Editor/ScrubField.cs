using OpenTK.Mathematics;
using Sundex.Components;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Inputs;
using Sundex.Components.Panels;

namespace Sundex.Editor;

/// <summary>
///     The inspector's number field: drag across it to change the value, or click it to type one.
///     With a finite <see cref="NumericInput.Min" /> and <see cref="NumericInput.Max" />, a bar behind
///     the number shows where the value sits in that range, and a drag sets the value under the
///     pointer, as a slider does. Up and Down still step it while typing.
/// </summary>
[MarkupTag("scrub-field")]
public sealed class ScrubField : NumericInput
{
    /// <summary>How far a drag goes for one <see cref="NumericInput.Step" /> when the range is open.</summary>
    private const float PixelsPerStep = 4f;

    /// <summary>Movement under this is still a click.</summary>
    private const float DragThreshold = 3f;

    private readonly Panel _bar;
    private bool _pressed;
    private bool _scrubbing;
    private float _pressX;
    private double _pressValue;

    public ScrubField(UIContext context) : base(context)
    {
        DecrementButton.Visible = false;
        IncrementButton.Visible = false;
        _bar = new Panel(context) { PointerEvents = PointerEvents.None, Fill = new Vector4(1f, 0.36f, 0.54f, 0.25f) };
        Children = [_bar, .. Children];
        Cursor = CursorType.ResizeX;
    }

    public override string Tag => "scrub-field";

    /// <summary>The colour of the bar that shows the value's place in its range.</summary>
    [NamedSetting("bar-color")]
    public Vector4 BarColor
    {
        get => _bar.Fill;
        set => _bar.Fill = value;
    }

    private bool Ranged => Min > double.MinValue && Max < double.MaxValue && Max > Min;

    /// <summary>No step buttons: the text has the whole width, up to the unit.</summary>
    protected override float ReservedRightWidth => UnitWidth;

    public override bool HandlePress(float x, float y)
    {
        // Already typing: the press places the caret, as in any text field.
        if (IsFocused) return base.HandlePress(x, y);
        _pressed = true;
        _scrubbing = false;
        _pressX = x;
        _pressValue = Value ?? 0;
        return true;
    }

    public override void HandlePointerDrag(float x, float y)
    {
        if (!_pressed)
        {
            base.HandlePointerDrag(x, y);
            return;
        }

        if (!_scrubbing)
        {
            if (Math.Abs(x - _pressX) < DragThreshold) return;
            _scrubbing = true;
            // The press focused the field, but a drag isn't typing: no caret, and the bar shows.
            if (IsFocused) Context.Blur();
        }

        Value = ScrubbedValue(x);
    }

    public override bool HandlePointerRelease(float x, float y)
    {
        if (!_pressed) return base.HandlePointerRelease(x, y);
        _pressed = false;
        // A drag leaves the field; a click selects the number to type over it.
        if (_scrubbing) Context.Blur();
        else SelectAll();
        return true;
    }

    protected override void FocusGained()
    {
        base.FocusGained();
        Cursor = CursorType.Text;
    }

    protected override void FocusLost()
    {
        base.FocusLost();
        Cursor = CursorType.ResizeX;
    }

    /// <summary>The value the pointer at <paramref name="x" /> gives mid-drag, on the step grid.</summary>
    private double ScrubbedValue(float x)
    {
        var raw = Ranged && Computed.Width > 0
            ? Min + Math.Clamp((x - Computed.AbsoluteX) / Computed.Width, 0, 1) * (Max - Min)
            : _pressValue + (x - _pressX) * Step / PixelsPerStep;
        // ponytail: rounding twice keeps 0.1-steps from showing 0.30000000000000004.
        return Step > 0 ? Math.Round(Math.Round(raw / Step) * Step, 9) : raw;
    }

    protected override void DoLayout()
    {
        // While typing it's a plain text field: the bar would hide the selection.
        var fraction = Ranged && !IsFocused && Value is { } value
            ? Math.Clamp((float)((value - Min) / (Max - Min)), 0f, 1f)
            : 0f;
        _bar.X = -Padding;
        _bar.Y = -Padding;
        _bar.Width = Computed.Width * fraction;
        _bar.Height = Computed.Height;
        _bar.BorderRadius = BorderRadius;
        base.DoLayout();
    }
}
