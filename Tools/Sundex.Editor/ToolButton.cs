using OpenTK.Mathematics;
using Sundex.Components;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Reactive;
using Sundex.Style.DSL;

namespace Sundex.Editor;

/// <summary>
///     A tool or mode button: an optional key chip, an icon, and the button's name folded away beside the icon.
///     The name opens out for a moment whenever the button is picked: clicked, made active by a key or by code,
///     picked again while active (<see cref="Pulse" />), or given new text as a toggle flips. Then it folds back.
///     <para>
///         The Thirty Dollar editor's Draw/Select switch, with its motion: the name opens over 0.22 s and fades in
///         over 0.18 s after 0.06 s, holds until 1.3 s after the pick, then closes over 0.26 s while fading out over
///         0.12 s. The styling stays in markup classes; this only adds the parts and the motion.
///     </para>
/// </summary>
[MarkupTag("tool-button")]
public sealed class ToolButton : Button
{
    private const float NameGap = 6f;
    private const float ChipGap = 6f;
    private const double HoldSeconds = 1.3;

    private static readonly Func<double, double> Opening = Ease.Bezier(0.2, 0.8, 0.2, 1);
    private static readonly Func<double, double> Closing = Ease.Bezier(0.4, 0, 0.2, 1);
    private static readonly Func<double, double> CssEase = Ease.Bezier(0.25, 0.1, 0.25, 1);

    private readonly FlexPanel _chip;
    private readonly Label _chipLabel;
    private readonly Panel _chipGap;
    private readonly Label _icon;
    private readonly Label _name;
    private readonly RevealPanel _reveal;
    private readonly Transition _open = new();
    private readonly Transition _fade = new();
    // The motion's own lifetime. A pick arrives inside the binding's effect, whose scope ends at the next pick and
    // would stop the ticker with the name still open.
    private readonly Scope _motion = Scope.Root();
    private string _iconClass = "icon-ink";
    private string _nameClass = "tool-name";
    private double? _closeAt;
    private bool _ticking;
    private bool _ready;

    public ToolButton(UIContext context) : base(context)
    {
        _chipLabel = new Label(context) { Classes = ["key-chip-label"] };
        _chip = new FlexPanel(context) { Classes = ["key-chip"], Children = [_chipLabel], Visible = false };
        _chipGap = new Panel(context) { Width = ChipGap, Height = 1, Visible = false };
        _icon = new Label(context) { Classes = [_iconClass] };
        _name = new Label(context) { Classes = [_nameClass] };
        // Hidden while folded: a flex child at a literal 0 width counts as unsized and would grow to the name.
        _reveal = new RevealPanel(context) { Width = 0, Height = 18, Visible = false, Children = [_name] };
        Children = [_chip, _chipGap, _icon, _reveal];
        // Bindings run while the markup builds the button; only changes after that are picks.
        Frame.Post(() => _ready = true);
    }

    /// <summary>The Lucide glyph.</summary>
    public string Icon
    {
        get => _icon.Value.ToString();
        set => _icon.Value = value;
    }

    /// <summary>The icon label's class: <c>icon-ink</c>, or the tool's own colour on the tool dock.</summary>
    public string IconClass
    {
        get => _iconClass;
        set
        {
            if (value == _iconClass) return;
            _icon.SetClass(_iconClass, false);
            _icon.SetClass(_iconClass = value, true);
        }
    }

    /// <summary>The name label's class: <c>tool-name</c>, or one that reads on a filled button.</summary>
    public string NameClass
    {
        get => _nameClass;
        set
        {
            if (value == _nameClass) return;
            _name.SetClass(_nameClass, false);
            _name.SetClass(_nameClass = value, true);
        }
    }

    /// <summary>The name that opens out. A new name on a live button is shown at once, as a toggle's new state.</summary>
    public string Text
    {
        get => _name.Value.ToString();
        set
        {
            if (_name.Value.SequenceEqual(value)) return;
            _name.Value = value;
            if (_ready) Open();
        }
    }

    /// <summary>The key chip's text; empty for no chip.</summary>
    public string Key
    {
        get => _chipLabel.Value.ToString();
        set
        {
            _chipLabel.Value = value;
            _chip.Visible = _chipGap.Visible = value.Length > 0;
        }
    }

    /// <summary>Whether this is the picked tool or mode. Becoming active opens the name.</summary>
    public bool Active
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value && _ready) Open();
            else if (!value) Close();
        }
    }

    /// <summary>A count the owner bumps on every pick; a change opens the name again if this button is active.</summary>
    public int Pulse
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (Active && _ready) Open();
        }
    }

    /// <summary>How wide the name shows right now, gap included. For tests.</summary>
    public float NameWidth => _reveal.Visible ? _reveal.Width.Value : 0f;

    public override void ApplyStyleSheet(StyleSheet styleSheet)
    {
        base.ApplyStyleSheet(styleSheet);
        // Built before the button met its sheet, so the parts take it here.
        foreach (var part in (UIElement[])[_chip, _chipLabel, _chipGap, _icon, _reveal, _name])
            part.ApplyStyleSheet(styleSheet);
    }

    /// <summary>Opens the name for a moment.</summary>
    public void Open()
    {
        var now = Now;
        _open.Set(1, now, 0.22, Opening);
        _fade.Set(1, now, 0.18, CssEase, 0.06);
        _closeAt = now + HoldSeconds;
        StartTicking();
    }

    private void Close()
    {
        var now = Now;
        _closeAt = null;
        _open.Set(0, now, 0.26, Closing);
        _fade.Set(0, now, 0.12, CssEase);
        StartTicking();
    }

    private static double Now => Frame.Now / 1000.0;

    private void StartTicking()
    {
        if (_ticking) return;
        _ticking = true;
        _motion.Run(() => Frame.Tick(() =>
        {
            _ticking = Animate(Now);
            return _ticking;
        }));
    }

    protected override void OnDispose()
    {
        _motion.Dispose();
        base.OnDispose();
    }

    // One frame of the motion; false once nothing moves or waits.
    private bool Animate(double now)
    {
        // From the moment the hold ran out, not this frame's, so a slow frame doesn't stretch it.
        if (_closeAt is { } at && now >= at)
        {
            _closeAt = null;
            _open.Set(0, at, 0.26, Closing);
            _fade.Set(0, at, 0.12, CssEase);
        }

        var open = (float)_open.Value(now);
        var (nameWidth, nameHeight) = _name.Measure(float.MaxValue, float.MaxValue);
        _reveal.Width = (NameGap + nameWidth) * open;
        _reveal.Height = MathF.Ceiling(nameHeight);
        _reveal.Visible = open > 0f;
        _name.X = NameGap * open;
        _name.Y = (_reveal.Height.Value - nameHeight) / 2f;
        // Not through the colour: a colour set by code beats the sheet, so the name would miss its next restyle.
        _name.Opacity = (float)_fade.Value(now);
        return _closeAt is not null || _open.Running(now) || _fade.Running(now);
    }

    /// <summary>One value eased the way a CSS transition runs it: a new target starts from wherever the value is.</summary>
    private sealed class Transition
    {
        private double _from, _to, _start, _duration, _delay;
        private Func<double, double> _curve = Ease.Linear;

        public void Set(double target, double now, double duration, Func<double, double> curve, double delay = 0)
        {
            if (Math.Abs(target - _to) < 1e-6) return;
            _from = Value(now);
            _to = target;
            _start = now;
            _duration = duration;
            _delay = delay;
            _curve = curve;
        }

        public double Value(double now)
        {
            var elapsed = now - _start - _delay;
            if (elapsed <= 0) return _from;
            if (elapsed >= _duration) return _to;
            return _from + (_to - _from) * _curve(elapsed / _duration);
        }

        public bool Running(double now) => now < _start + _delay + _duration;
    }

    /// <summary>A panel that clips its children to its own box: the folded name's window.</summary>
    private sealed class RevealPanel(UIContext context) : Panel(context)
    {
        protected override void DoLayout()
        {
            base.DoLayout();
            var x = (int)Computed.AbsoluteX;
            var y = (int)Computed.AbsoluteY;
            var box = new Vector4i(x, y, x + (int)Computed.Width, y + (int)Computed.Height);
            foreach (var child in Children) child.ApplyClip(box);
        }
    }
}
