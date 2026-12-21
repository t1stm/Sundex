using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;

namespace Sundex.Components.Abstractions;

/// <summary>
///     Render-time transforms (<c>scale</c>, <c>rotate</c>, <c>transform-origin</c>) applied to this element
///     and its whole subtree, hit-testing included, without disturbing layout.
/// </summary>
public abstract partial class UIElement
{
    private float _scaleX = 1f;
    private float _scaleY = 1f;
    private float _scaleXShown = 1f;
    private float _scaleYShown = 1f;
    private float _rotateShown;
    private Matrix4? _effectiveInverse;
    private bool _transformSingular;

    /// <summary>Uniform draw-time scale around <see cref="TransformOrigin" />. Does not change layout.</summary>
    [NamedSetting("scale")]
    public float Scale
    {
        get => _scaleX;
        set
        {
            if (MathF.Abs(_scaleX - value) < 1e-5f && MathF.Abs(_scaleY - value) < 1e-5f) return;
            _scaleX = _scaleY = value;
            Transit("scale", new Vector4(_scaleXShown, _scaleYShown, 0, 0), new Vector4(value, value, 0, 0), shown =>
            {
                _scaleXShown = shown.X;
                _scaleYShown = shown.Y;
                UpdateTransform();
            });
        }
    }

    /// <summary>Horizontal draw-time scale around <see cref="TransformOrigin" />.</summary>
    [NamedSetting("scale-x")]
    public float ScaleX
    {
        get => _scaleX;
        set
        {
            if (MathF.Abs(_scaleX - value) < 1e-5f) return;
            _scaleX = value;
            var property = Transition?.For("scale-x") is not null ? "scale-x" : "scale";
            Transit(property, _scaleXShown, value, shown =>
            {
                _scaleXShown = shown;
                UpdateTransform();
            });
        }
    }

    /// <summary>Vertical draw-time scale around <see cref="TransformOrigin" />.</summary>
    [NamedSetting("scale-y")]
    public float ScaleY
    {
        get => _scaleY;
        set
        {
            if (MathF.Abs(_scaleY - value) < 1e-5f) return;
            _scaleY = value;
            var property = Transition?.For("scale-y") is not null ? "scale-y" : "scale";
            Transit(property, _scaleYShown, value, shown =>
            {
                _scaleYShown = shown;
                UpdateTransform();
            });
        }
    }

    /// <summary>Clockwise draw-time rotation in degrees around <see cref="TransformOrigin" />.</summary>
    [NamedSetting("rotate")]
    public float Rotate
    {
        get;
        set
        {
            if (MathF.Abs(field - value) < 1e-5f) return;
            field = value;
            Transit("rotate", _rotateShown, value, shown =>
            {
                _rotateShown = shown;
                UpdateTransform();
            });
        }
    }

    /// <summary>Pivot for <see cref="Scale" /> and <see cref="Rotate" />, relative to this element's box. Defaults to center.</summary>
    [NamedSetting("transform-origin")]
    public TransformOrigin TransformOrigin
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateTransform();
        }
    } = TransformOrigin.Center;

    /// <summary>The horizontal scale currently drawn (part-way through a transition when easing).</summary>
    public float ShownScaleX => _scaleXShown;

    /// <summary>The vertical scale currently drawn (part-way through a transition when easing).</summary>
    public float ShownScaleY => _scaleYShown;

    /// <summary>The rotation in degrees currently drawn.</summary>
    public float ShownRotate => _rotateShown;

    /// <summary>Composed UI-space render transform including all ancestors; null for identity.</summary>
    public Matrix4? EffectiveTransform { get; private set; }

    /// <summary>True when a zero scale makes this element's render transform non-invertible.</summary>
    protected bool IsTransformSingular => _transformSingular;

    /// <summary>Maps a point in screen/UI coordinates back into this element's untransformed layout space.</summary>
    public (float X, float Y) ToLocalPoint(float x, float y) =>
        _effectiveInverse is { } inv ? TransformPoint(inv, x, y) : (x, y);

    internal void UpdateTransform()
    {
        var hasOwn = MathF.Abs(_scaleXShown - 1f) > 1e-5f ||
                     MathF.Abs(_scaleYShown - 1f) > 1e-5f ||
                     MathF.Abs(_rotateShown) > 1e-5f;

        Matrix4? local = null;
        if (hasOwn)
        {
            var ox = Computed.AbsoluteX + TransformOrigin.X.Resolve(Computed.Width);
            var oy = Computed.AbsoluteY + TransformOrigin.Y.Resolve(Computed.Height);
            var radians = MathHelper.DegreesToRadians(_rotateShown);
            local = Matrix4.CreateTranslation(-ox, -oy, 0) *
                    Matrix4.CreateScale(_scaleXShown, _scaleYShown, 1) *
                    Matrix4.CreateRotationZ(radians) *
                    Matrix4.CreateTranslation(ox, oy, 0);
        }

        var parentTransform = Parent?.EffectiveTransform;
        var effective = local is { } own
            ? (parentTransform is { } parent ? own * parent : own)
            : parentTransform;

        if (EffectiveTransform == effective) return;
        EffectiveTransform = effective;

        if (effective is { } matrix)
        {
            // 2D affine determinant (row-vector convention: [M11 M12; M21 M22]).
            var det = matrix.M11 * matrix.M22 - matrix.M12 * matrix.M21;
            if (MathF.Abs(det) > 1e-8f)
            {
                _effectiveInverse = matrix.Inverted();
                _transformSingular = false;
            }
            else
            {
                _effectiveInverse = null;
                _transformSingular = true;
            }
        }
        else
        {
            _effectiveInverse = null;
            _transformSingular = false;
        }

        OnTransformChanged();
    }

    /// <summary>Applies <see cref="EffectiveTransform" /> to this element's renderables and propagates to children.</summary>
    protected virtual void OnTransformChanged()
    {
    }

    private static (float X, float Y) TransformPoint(in Matrix4 matrix, float x, float y) =>
        (x * matrix.M11 + y * matrix.M21 + matrix.M41,
         x * matrix.M12 + y * matrix.M22 + matrix.M42);
}
