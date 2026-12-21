using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Core.Renderer.Planes;
using Sundex.Reactive;

namespace Sundex.Components.Panels;

/// <summary>
///     The box a panel draws: fill, a border per side, radius (<see cref="Panel.BorderRadius" />), a
///     radial glow and a frosted backdrop, on one <see cref="BoxPlane" />, faded by the panel's
///     opacity. The plane is made the first time any of these is set, so a panel that only
///     arranges its children costs no draw call.
/// </summary>
public partial class Panel
{
    private BoxPlane? _box;
    private Vector4 _fill, _fillShown, _borderColor, _borderColorShown, _glowColor, _glowColorShown;
    private Vector4 _glow = new(0.5f, 0.5f, 1, 1);
    private float _borderTop, _borderRight, _borderBottom, _borderLeft;
    private BackgroundBlur _blur;
    private BoxShadow _boxShadow;
    private float _outlineWidth;
    private float _outlineOffset;
    private Vector4 _outlineColor, _outlineColorShown;

    /// <summary>
    ///     The box's colour. Unlike <see cref="Panel.Background" />, which swaps in a plane of its
    ///     own, this takes the border, glow, opacity and pressed brightness with it.
    /// </summary>
    [NamedSetting("fill")]
    public Vector4 Fill
    {
        get => _fill;
        set
        {
            if (_fill == value) return;
            _fill = value;
            Transit("fill", _fillShown, value, shown =>
            {
                _fillShown = shown;
                RefreshBox();
            });
        }
    }

    [NamedSetting("border-color")]
    public Vector4 BorderColor
    {
        get => _borderColor;
        set
        {
            _borderColor = value;
            Transit("border-color", _borderColorShown, value, shown =>
            {
                _borderColorShown = shown;
                RefreshBox();
            });
        }
    }

    /// <summary>All four border widths at once.</summary>
    [NamedSetting("border-width")]
    public float BorderWidth
    {
        get => _borderTop;
        set
        {
            var resized = _borderTop != value || _borderRight != value || _borderBottom != value || _borderLeft != value;
            _borderTop = _borderRight = _borderBottom = _borderLeft = value;
            RefreshBox();
            // A flex panel lays its content out inside the border.
            if (resized) InvalidateMeasure();
        }
    }

    [NamedSetting("border-top")]
    public float BorderTop
    {
        get => _borderTop;
        set
        {
            var resized = _borderTop != value;
            _borderTop = value;
            RefreshBox();
            if (resized) InvalidateMeasure();
        }
    }

    [NamedSetting("border-right")]
    public float BorderRight
    {
        get => _borderRight;
        set
        {
            var resized = _borderRight != value;
            _borderRight = value;
            RefreshBox();
            if (resized) InvalidateMeasure();
        }
    }

    [NamedSetting("border-bottom")]
    public float BorderBottom
    {
        get => _borderBottom;
        set
        {
            var resized = _borderBottom != value;
            _borderBottom = value;
            RefreshBox();
            if (resized) InvalidateMeasure();
        }
    }

    [NamedSetting("border-left")]
    public float BorderLeft
    {
        get => _borderLeft;
        set
        {
            var resized = _borderLeft != value;
            _borderLeft = value;
            RefreshBox();
            if (resized) InvalidateMeasure();
        }
    }

    /// <summary>A radial glow inside the box, in this colour.</summary>
    [NamedSetting("glow-color")]
    public Vector4 GlowColor
    {
        get => _glowColor;
        set
        {
            _glowColor = value;
            Transit("glow-color", _glowColorShown, value, shown =>
            {
                _glowColorShown = shown;
                RefreshBox();
            });
        }
    }

    /// <summary>Where the glow sits and how far it reaches: centre x, centre y (0–1), radius x, radius y.</summary>
    [NamedSetting("glow")]
    public Vector4 Glow
    {
        get => _glow;
        set
        {
            _glow = value;
            RefreshBox();
        }
    }

    /// <summary>
    ///     Blurs what's behind the box (CSS <c>backdrop-filter: blur</c>), written
    ///     <c>{ method = dual_kawase; strength = 5; }</c>. Strength runs from 1 to 20 as in picom, and
    ///     both may be left out: the method is <c>dual_kawase</c>, the strength 5.
    /// </summary>
    [NamedSetting("background-blur")]
    public BackgroundBlur BackgroundBlur
    {
        get => _blur;
        set
        {
            _blur = value;
            RefreshBox();
        }
    }

    /// <summary>How much brighter the fill gets while pressed: 1 for no change.</summary>
    [NamedSetting("press-brightness")]
    public float PressBrightness
    {
        get;
        set
        {
            field = value;
            RefreshBox();
        }
    } = 1;

    /// <summary>Outer or inset box shadow drawn by the box plane (CSS <c>box-shadow</c>).</summary>
    [NamedSetting("box-shadow")]
    public BoxShadow BoxShadow
    {
        get => _boxShadow;
        set
        {
            if (_boxShadow == value) return;
            _boxShadow = value;
            RefreshBox();
        }
    }

    /// <summary>Focus ring / outline shorthand (<c>2px solid #fff</c> or <c>none</c>); does not affect layout.</summary>
    [NamedSetting("outline")]
    public OutlineSpec Outline
    {
        get => new(_outlineWidth, _outlineColor);
        set
        {
            _outlineWidth = value.Width;
            OutlineColor = value.Color;
            RefreshBox();
        }
    }

    /// <summary>Focus ring / outline width in logical pixels.</summary>
    [NamedSetting("outline-width")]
    public float OutlineWidth
    {
        get => _outlineWidth;
        set
        {
            var clamped = MathF.Max(0f, value);
            if (MathF.Abs(_outlineWidth - clamped) < 1e-4f) return;
            _outlineWidth = clamped;
            RefreshBox();
        }
    }

    /// <summary>Focus ring / outline colour, transitionable via <c>outline-color</c>.</summary>
    [NamedSetting("outline-color")]
    public Vector4 OutlineColor
    {
        get => _outlineColor;
        set
        {
            if (_outlineColor == value) return;
            _outlineColor = value;
            Transit("outline-color", _outlineColorShown, value, shown =>
            {
                _outlineColorShown = shown;
                RefreshBox();
            });
        }
    }

    /// <summary>Distance from the box border to the outline (positive = outside, negative = inside).</summary>
    [NamedSetting("outline-offset")]
    public float OutlineOffset
    {
        get => _outlineOffset;
        set
        {
            if (MathF.Abs(_outlineOffset - value) < 1e-4f) return;
            _outlineOffset = value;
            RefreshBox();
        }
    }

    private bool WantsBox => _fill.W > 0 || _fillShown.W > 0 ||
                             (Math.Max(_borderColor.W, _borderColorShown.W) > 0 &&
                              (_borderTop > 0 || _borderRight > 0 || _borderBottom > 0 || _borderLeft > 0)) ||
                             _glowColor.W > 0 || _glowColorShown.W > 0 || _blur.Strength > 0 ||
                             _boxShadow.IsVisible ||
                             (_outlineWidth > 0 && Math.Max(_outlineColor.W, _outlineColorShown.W) > 0);

    protected override void OnOpacityChanged()
    {
        base.OnOpacityChanged();
        RefreshBox();
        RefreshGradient();
        foreach (var child in Children) child.UpdateEffectiveOpacity();
    }

    public override void InvalidateStyle()
    {
        base.InvalidateStyle();
        if (PressBrightness != 1) RefreshBox();
    }

    private void RefreshBox()
    {
        if (_box == null)
        {
            if (!WantsBox) return;
            Background = _box = new BoxPlane();
            InvalidateLayout();
        }

        var alpha = EffectiveOpacity;
        var brightness = CurrentState == UIState.Pressed ? PressBrightness : 1;
        var fill = new Vector4(_fillShown.Xyz * brightness, _fillShown.W * alpha);
        _box.Color = fill;
        _box.BorderColor = _borderColorShown with { W = _borderColorShown.W * alpha };
        _box.BorderWidths = new Vector4(_borderTop, _borderRight, _borderBottom, _borderLeft);
        _box.GlowColor = _glowColorShown with { W = _glowColorShown.W * alpha };
        _box.Glow = _glow;
        _box.BackgroundBlur = _blur;
        _box.ShadowColor = _boxShadow.Color with { W = _boxShadow.Color.W * alpha };
        _box.ShadowParams = new Vector4(_boxShadow.OffsetX, _boxShadow.OffsetY, _boxShadow.Blur, _boxShadow.Spread);
        _box.ShadowInset = _boxShadow.Inset;
        _box.OutlineColor = _outlineColorShown with { W = _outlineColorShown.W * alpha };
        _box.OutlineWidth = _outlineWidth;
        _box.OutlineOffset = _outlineOffset;
        _box.PixelScale = Context.PixelScale;
        _box.IsVisible = WantsBox && alpha > 0;
    }
}
