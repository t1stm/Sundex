using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Core.Renderer.Planes;
using Sundex.Engine.Renderer.Abstract;

namespace Sundex.Components.Panels;

/// <summary>
///     Offscreen panel effects: element blur (S11, CSS <c>filter: blur()</c>), container alpha masks
///     (S10, CSS <c>mask-image</c>), and CSS gradient backgrounds (<c>linear-gradient()</c> /
///     <c>radial-gradient()</c>).
/// </summary>
public partial class Panel
{
    private float _blurRadius;
    private float _blurRadiusShown;
    private AlphaMask? _mask;
    private GradientSpec? _backgroundGradient;
    private GradientPlane? _gradientPlane;
    private TexturedPlane? _offscreenBlurPlane;
    private MaskedPlane? _offscreenMaskPlane;

    /// <summary>Last clip rectangle applied to this panel, used for offscreen effect culling and compositing.</summary>
    internal Vector4i? PanelClipRect { get; set; }

    /// <summary>
    ///     Blurs this panel and its whole subtree, as a Gaussian sigma in logical pixels (CSS
    ///     <c>filter: blur(sigma)</c>); 0 for none. <see cref="Image" /> overrides this to blur its decoded
    ///     bitmap on load.
    /// </summary>
    [NamedSetting("blur")]
    public virtual float Blur
    {
        get => _blurRadius;
        set
        {
            var clamped = MathF.Max(0f, value);
            if (MathF.Abs(_blurRadius - clamped) < 1e-4f) return;
            _blurRadius = clamped;
            Transit("blur", _blurRadiusShown, clamped, shown =>
            {
                _blurRadiusShown = shown;
                SyncOffscreenRegistration();
            });
        }
    }

    /// <summary>The blur sigma currently drawn (part-way through a transition when easing).</summary>
    public float ShownBlur => _blurRadiusShown;

    /// <summary>
    ///     Alpha mask applied across this panel and its children (CSS <c>mask-image: linear-gradient(…)</c>);
    ///     null for none.
    /// </summary>
    [NamedSetting("mask-image")]
    public AlphaMask? Mask
    {
        get => _mask;
        set
        {
            if (Equals(_mask, value)) return;
            _mask = value;
            SyncOffscreenRegistration();
        }
    }

    /// <summary>
    ///     CSS linear or radial gradient background (<c>background = linear-gradient(…)</c> or
    ///     <c>radial-gradient(…)</c>).
    /// </summary>
    [NamedSetting("background-gradient")]
    public GradientSpec? BackgroundGradient
    {
        get => _backgroundGradient;
        set
        {
            if (Equals(_backgroundGradient, value)) return;
            _backgroundGradient = value;
            if (value is null)
            {
                if (_gradientPlane is not null && ReferenceEquals(Background, _gradientPlane))
                    Background = null;
                _gradientPlane = null;
                return;
            }

            _gradientPlane ??= new GradientPlane();
            if (!ReferenceEquals(Background, _gradientPlane))
                Background = _gradientPlane;
            RefreshGradient();
            InvalidateLayout();
        }
    }

    /// <summary>True when this panel needs offscreen subtree capture for <see cref="Blur" /> or <see cref="Mask" />.</summary>
    internal bool HasOffscreenEffect => (_blurRadiusShown > 1e-3f && this is not Image) || _mask is not null;

    /// <summary>The premultiplied blur composite plane reused across frames.</summary>
    internal TexturedPlane GetOffscreenBlurPlane() => _offscreenBlurPlane ??= new TexturedPlane { Premultiplied = true };

    /// <summary>The premultiplied alpha-masked composite plane reused across frames.</summary>
    internal MaskedPlane GetOffscreenMaskPlane() => _offscreenMaskPlane ??= new MaskedPlane();

    internal void SyncOffscreenRegistration()
    {
        if (HasOffscreenEffect && Drawn && Visible && !IsDisposed)
            Context.RegisterOffscreenPanel(this);
        else
            Context.UnregisterOffscreenPanel(this);
    }

    private void RefreshGradient()
    {
        if (_gradientPlane is null || _backgroundGradient is null) return;
        _backgroundGradient.ApplyTo(_gradientPlane, Computed.Width, Computed.Height, EffectiveOpacity);
        _gradientPlane.IsVisible = EffectiveOpacity > 0;
    }
}
