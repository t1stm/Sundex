using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Components.Inputs;

/// <summary>
///     HSV color picker control with a 2D saturation/value square, hue strip, swatch, hex input,
///     and linear/sRGB mode toggle. Reusable across Sundex desktop tools and Markup 2.0 layouts.
/// </summary>
[MarkupTag("color-picker")]
public sealed class ColorPicker : FlexPanel
{
    private const int SvSize = 32;
    private const int HueWidth = 180;

    private readonly Panel _swatch;
    private readonly ColoredPlane _swatchPlane;
    private readonly TextInput _hexInput;
    private readonly Button _spaceBtn;
    private readonly SvSquare _svSquare;
    private readonly HueStrip _hueStrip;

    private float _h; // 0..360
    private float _s; // 0..1
    private float _v; // 0..1
    private Vector3 _value;
    private bool _linearSpace = true;
    private bool _suppress;

    public ColorPicker(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Vertical;
        Gap = 4;

        _swatchPlane = new ColoredPlane { Color = new Vector4(0.5f, 0.5f, 0.5f, 1f) };
        _swatch = new Panel(context)
        {
            Width = 22,
            Height = 22,
            BorderRadius = 4,
            Background = _swatchPlane
        };

        _hexInput = new TextInput(context)
        {
            Value = "#808080",
            Height = 22,
            Grow = 1,
            OnCommit = input => ApplyHexText(input.Value)
        };

        var spacePlane = new ColoredPlane { Color = new Vector4(0.14f, 0.17f, 0.23f, 0.9f) };
        _spaceBtn = new Button(context, "Lin", spacePlane)
        {
            Height = 22,
            PaddingLeft = 6,
            PaddingRight = 6,
            BorderRadius = 4,
            FontSizePx = 11f,
            OnClick = _ =>
            {
                LinearSpace = !LinearSpace;
            }
        };

        var topRow = new FlexPanel(context)
        {
            Direction = LayoutDirection.Horizontal,
            VerticalAlign = Align.Center,
            Gap = 5,
            Width = new LiteralOrComputable(100, true),
            Children = [_swatch, _hexInput, _spaceBtn]
        };

        _svSquare = new SvSquare(context, (s, v) =>
        {
            _s = s;
            _v = v;
            CommitFromHsv(userInitiated: true);
        });

        _hueStrip = new HueStrip(context, h =>
        {
            _h = h;
            _svSquare.SetHue(_h);
            CommitFromHsv(userInitiated: true);
        });

        Children = [topRow, _svSquare, _hueStrip];
        SyncVisuals();
    }

    public override string Tag => "color-picker";

    /// <summary>When true (default), <see cref="Value" /> is linear RGB and converted to/from sRGB for display and hex.</summary>
    public bool LinearSpace
    {
        get => _linearSpace;
        set
        {
            if (_linearSpace == value) return;
            _linearSpace = value;
            _spaceBtn.Value = _linearSpace ? "Lin" : "sRGB";
            UpdateHsvFromValue();
            SyncVisuals();
        }
    }

    /// <summary>Current color in linear RGB (when <see cref="LinearSpace" /> is true) or sRGB (when false).</summary>
    public Vector3 Value
    {
        get => _value;
        set
        {
            var clamped = new Vector3(
                Math.Clamp(value.X, 0f, 1f),
                Math.Clamp(value.Y, 0f, 1f),
                Math.Clamp(value.Z, 0f, 1f));
            if ((clamped - _value).LengthSquared < 1e-8f) return;
            _value = clamped;
            UpdateHsvFromValue();
            SyncVisuals();
            if (!_suppress) OnValueChanged?.Invoke(this);
        }
    }

    /// <summary>Fires only when the user drags the SV square, hue strip, or commits a hex code.</summary>
    public Action<ColorPicker>? OnInput { get; set; }

    /// <summary>Fires on any change to <see cref="Value" />.</summary>
    public Action<ColorPicker>? OnValueChanged { get; set; }

    private void UpdateHsvFromValue()
    {
        var srgb = _linearSpace ? LinearToSrgb(_value) : _value;
        RgbToHsv(srgb, out var h, out var s, out var v);
        // Preserve current hue when color is achromatic (black/white/grey) so dragging out of grey keeps the hue.
        if (s > 1e-4f && v > 1e-4f) _h = h;
        _s = s;
        _v = v;
    }

    private void CommitFromHsv(bool userInitiated)
    {
        var srgb = HsvToRgb(_h, _s, _v);
        var next = _linearSpace ? SrgbToLinear(srgb) : srgb;
        _value = next;
        SyncVisuals();
        if (!_suppress)
        {
            OnValueChanged?.Invoke(this);
            if (userInitiated) OnInput?.Invoke(this);
        }
    }

    private void ApplyHexText(string text)
    {
        if (!TryParseHex(text, out var srgb))
        {
            SyncVisuals();
            return;
        }
        RgbToHsv(srgb, out var h, out var s, out var v);
        if (s > 1e-4f && v > 1e-4f) _h = h;
        _s = s;
        _v = v;
        _value = _linearSpace ? SrgbToLinear(srgb) : srgb;
        SyncVisuals();
        OnValueChanged?.Invoke(this);
        OnInput?.Invoke(this);
    }

    private void SyncVisuals()
    {
        _suppress = true;
        try
        {
            var srgb = _linearSpace ? LinearToSrgb(_value) : _value;
            _swatchPlane.Color = new Vector4(srgb.X, srgb.Y, srgb.Z, 1f);
            _hexInput.Value = SrgbToHex(srgb);
            _svSquare.SetHue(_h);
            _svSquare.SetCursor(_s, _v);
            _hueStrip.SetHue(_h);
        }
        finally
        {
            _suppress = false;
        }
    }

    public static Vector3 LinearToSrgb(Vector3 linear) => new(
        MathF.Pow(Math.Clamp(linear.X, 0f, 1f), 1f / 2.2f),
        MathF.Pow(Math.Clamp(linear.Y, 0f, 1f), 1f / 2.2f),
        MathF.Pow(Math.Clamp(linear.Z, 0f, 1f), 1f / 2.2f));

    public static Vector3 SrgbToLinear(Vector3 srgb) => new(
        MathF.Pow(Math.Clamp(srgb.X, 0f, 1f), 2.2f),
        MathF.Pow(Math.Clamp(srgb.Y, 0f, 1f), 2.2f),
        MathF.Pow(Math.Clamp(srgb.Z, 0f, 1f), 2.2f));

    public static void RgbToHsv(Vector3 rgb, out float h, out float s, out float v)
    {
        var r = Math.Clamp(rgb.X, 0f, 1f);
        var g = Math.Clamp(rgb.Y, 0f, 1f);
        var b = Math.Clamp(rgb.Z, 0f, 1f);
        var max = MathF.Max(r, MathF.Max(g, b));
        var min = MathF.Min(r, MathF.Min(g, b));
        var delta = max - min;

        v = max;
        s = max > 1e-6f ? delta / max : 0f;
        if (delta <= 1e-6f)
        {
            h = 0f;
            return;
        }

        if (max == r) h = 60f * (((g - b) / delta) % 6f);
        else if (max == g) h = 60f * ((b - r) / delta + 2f);
        else h = 60f * ((r - g) / delta + 4f);
        if (h < 0f) h += 360f;
    }

    public static Vector3 HsvToRgb(float h, float s, float v)
    {
        h = ((h % 360f) + 360f) % 360f;
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        var c = v * s;
        var x = c * (1f - MathF.Abs((h / 60f) % 2f - 1f));
        var m = v - c;
        float r, g, b;
        if (h < 60f) { r = c; g = x; b = 0f; }
        else if (h < 120f) { r = x; g = c; b = 0f; }
        else if (h < 180f) { r = 0f; g = c; b = x; }
        else if (h < 240f) { r = 0f; g = x; b = c; }
        else if (h < 300f) { r = x; g = 0f; b = c; }
        else { r = c; g = 0f; b = x; }
        return new Vector3(r + m, g + m, b + m);
    }

    public static string SrgbToHex(Vector3 srgb)
    {
        var r = (byte)Math.Clamp(MathF.Round(srgb.X * 255f), 0f, 255f);
        var g = (byte)Math.Clamp(MathF.Round(srgb.Y * 255f), 0f, 255f);
        var b = (byte)Math.Clamp(MathF.Round(srgb.Z * 255f), 0f, 255f);
        return string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
    }

    public static bool TryParseHex(string? text, out Vector3 srgb)
    {
        srgb = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return false;
        srgb = new Vector3(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f);
        return true;
    }

    private sealed class SvSquare : Panel
    {
        private readonly Action<float, float> _onDrag;
        private readonly GPUTexture _texture;
        private readonly byte[] _pixels = new byte[SvSize * SvSize * 4];
        private readonly Panel _reticle;
        private float _lastHue = -1f;
        private float _sat;
        private float _val;

        public SvSquare(UIContext context, Action<float, float> onDrag) : base(context)
        {
            _onDrag = onDrag;
            Width = new LiteralOrComputable(100, true);
            Height = 76;
            BorderRadius = 4;
            UpdateCursorOnHover = true;

            _texture = new GPUTexture
            {
                Width = SvSize,
                Height = SvSize,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            Background = new TexturedPlane { Texture = _texture };

            _reticle = new Panel(context)
            {
                Width = 8,
                Height = 8,
                BorderRadius = 4,
                Background = new ColoredPlane { Color = Vector4.One },
                PointerEvents = PointerEvents.None
            };
            Children = [_reticle];
            SetHue(0f);
        }

        public void SetHue(float hue)
        {
            if (MathF.Abs(hue - _lastHue) < 0.25f) return;
            _lastHue = hue;
            var k = 0;
            for (var y = 0; y < SvSize; y++)
            {
                var v = 1f - y / (float)(SvSize - 1);
                for (var x = 0; x < SvSize; x++)
                {
                    var s = x / (float)(SvSize - 1);
                    var rgb = HsvToRgb(hue, s, v);
                    _pixels[k++] = (byte)Math.Clamp(MathF.Round(rgb.X * 255f), 0f, 255f);
                    _pixels[k++] = (byte)Math.Clamp(MathF.Round(rgb.Y * 255f), 0f, 255f);
                    _pixels[k++] = (byte)Math.Clamp(MathF.Round(rgb.Z * 255f), 0f, 255f);
                    _pixels[k++] = 255;
                }
            }
            _texture.QueueUpload(0, 0, _pixels);
        }

        public void SetCursor(float s, float v)
        {
            _sat = Math.Clamp(s, 0f, 1f);
            _val = Math.Clamp(v, 0f, 1f);
            InvalidateLayout();
        }

        public override bool HandlePress(float x, float y)
        {
            Pick(x, y);
            return true;
        }

        public override void HandlePointerDrag(float x, float y) => Pick(x, y);

        private void Pick(float x, float y)
        {
            var w = Computed.Width;
            var h = Computed.Height;
            if (w <= 0 || h <= 0) return;
            var s = Math.Clamp((x - Computed.AbsoluteX) / w, 0f, 1f);
            var v = 1f - Math.Clamp((y - Computed.AbsoluteY) / h, 0f, 1f);
            _onDrag(s, v);
        }

        protected override void DoLayout()
        {
            base.DoLayout();
            _reticle.X = _sat * Computed.Width - 4f;
            _reticle.Y = (1f - _val) * Computed.Height - 4f;
            _reticle.InvalidateCoordinates();
            _reticle.Layout();
        }

        protected override void OnDispose()
        {
            _texture.Dispose();
            base.OnDispose();
        }
    }

    private sealed class HueStrip : Panel
    {
        private readonly Action<float> _onDrag;
        private readonly GPUTexture _texture;
        private readonly Panel _thumb;
        private float _hue;

        public HueStrip(UIContext context, Action<float> onDrag) : base(context)
        {
            _onDrag = onDrag;
            Width = new LiteralOrComputable(100, true);
            Height = 14;
            BorderRadius = 4;
            UpdateCursorOnHover = true;

            _texture = new GPUTexture
            {
                Width = HueWidth,
                Height = 1,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            var pixels = new byte[HueWidth * 4];
            for (var x = 0; x < HueWidth; x++)
            {
                var rgb = HsvToRgb(x * 360f / (HueWidth - 1), 1f, 1f);
                pixels[x * 4 + 0] = (byte)Math.Clamp(MathF.Round(rgb.X * 255f), 0f, 255f);
                pixels[x * 4 + 1] = (byte)Math.Clamp(MathF.Round(rgb.Y * 255f), 0f, 255f);
                pixels[x * 4 + 2] = (byte)Math.Clamp(MathF.Round(rgb.Z * 255f), 0f, 255f);
                pixels[x * 4 + 3] = 255;
            }
            _texture.QueueUpload(0, 0, pixels);
            Background = new TexturedPlane { Texture = _texture };

            _thumb = new Panel(context)
            {
                Width = 4,
                Height = 14,
                BorderRadius = 2,
                Background = new ColoredPlane { Color = Vector4.One },
                PointerEvents = PointerEvents.None
            };
            Children = [_thumb];
        }

        public void SetHue(float hue)
        {
            _hue = ((hue % 360f) + 360f) % 360f;
            InvalidateLayout();
        }

        public override bool HandlePress(float x, float y)
        {
            Pick(x);
            return true;
        }

        public override void HandlePointerDrag(float x, float y) => Pick(x);

        private void Pick(float x)
        {
            var w = Computed.Width;
            if (w <= 0) return;
            var t = Math.Clamp((x - Computed.AbsoluteX) / w, 0f, 1f);
            _onDrag(t * 360f);
        }

        protected override void DoLayout()
        {
            base.DoLayout();
            _thumb.X = (_hue / 360f) * Computed.Width - 2f;
            _thumb.Y = 0f;
            _thumb.InvalidateCoordinates();
            _thumb.Layout();
        }

        protected override void OnDispose()
        {
            _texture.Dispose();
            base.OnDispose();
        }
    }
}
