using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Core.Renderer.Planes;
using Sundex.Style.DSL;
using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Abstractions.Values;

public enum GradientKind
{
    Linear,
    Radial
}

/// <summary>
///     Position of a colour or alpha stop along a gradient line: either a fraction (0–1), a pixel offset from
///     the start, or a pixel offset back from the end (<c>calc(100% - 3rem)</c>).
/// </summary>
public readonly record struct GradientStopPosition(float? Fraction, float? Pixels, bool FromEnd = false)
{
    public float Resolve(float spanPx)
    {
        if (Pixels is { } px)
        {
            var resolved = FromEnd ? spanPx - px : px;
            return spanPx <= 1e-4f ? (FromEnd ? 1f : 0f) : Math.Clamp(resolved / spanPx, 0f, 1f);
        }

        return Math.Clamp(Fraction ?? 0f, 0f, 1f);
    }
}

public readonly record struct GradientStop(Vector4 Color, GradientStopPosition? Position = null);

/// <summary>Parsed CSS <c>linear-gradient(…)</c> or <c>radial-gradient(…)</c>.</summary>
public sealed record GradientSpec(
    GradientKind Kind,
    float AngleDegrees,
    Vector2 RadialCenter,
    Vector2 RadialRadii,
    IReadOnlyList<GradientStop> Stops)
{
    private const float RootEmPx = 16f;

    public static GradientSpec? Parse(IStyleValue? value) => value switch
    {
        FunctionValue fn => ParseFunction(fn),
        StringValue s => ParseString(s.Value),
        _ => null
    };

    public static GradientSpec? ParseString(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || string.Equals(text.Trim(), "none", StringComparison.OrdinalIgnoreCase))
            return null;
        var parsed = StyleParser.Parse($"class _ {{ v = {text}; }}").Classes["_"]["v"];
        return Parse(parsed);
    }

    public static bool IsGradientFunction(IStyleValue? value) =>
        value is FunctionValue fn &&
        (string.Equals(fn.Name, "linear-gradient", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(fn.Name, "radial-gradient", StringComparison.OrdinalIgnoreCase));

    /// <summary>Computes the CSS gradient line length for a box of size (<paramref name="width" />, <paramref name="height" />).</summary>
    public float GradientLineLength(float width, float height)
    {
        if (Kind == GradientKind.Linear)
        {
            var rad = MathHelper.DegreesToRadians(AngleDegrees);
            return MathF.Abs(width * MathF.Sin(rad)) + MathF.Abs(height * MathF.Cos(rad));
        }

        return MathF.Max(width * RadialRadii.X, height * RadialRadii.Y);
    }

    /// <summary>Resolves all stops into sorted 0–1 positions for a box of size (<paramref name="width" />, <paramref name="height" />).</summary>
    public (Vector4 Color, float Position)[] ResolveStops(float width, float height)
    {
        var count = Math.Min(Stops.Count, 8);
        if (count == 0) return [];
        var span = GradientLineLength(width, height);
        var positions = new float?[count];
        for (var i = 0; i < count; i++)
            positions[i] = Stops[i].Position?.Resolve(span);

        positions[0] ??= 0f;
        if (count > 1) positions[count - 1] ??= 1f;

        // Fill omitted stop positions by even interpolation between surrounding defined stops.
        var lastDefined = 0;
        for (var i = 1; i < count; i++)
        {
            if (positions[i] is null) continue;
            var gap = i - lastDefined;
            if (gap > 1)
            {
                var start = positions[lastDefined]!.Value;
                var end = positions[i]!.Value;
                for (var j = 1; j < gap; j++)
                    positions[lastDefined + j] = start + (end - start) * j / gap;
            }

            lastDefined = i;
        }

        var result = new (Vector4, float)[count];
        for (var i = 0; i < count; i++)
            result[i] = (Stops[i].Color, positions[i] ?? 0f);
        return result;
    }

    public void ApplyTo(GradientPlane plane, float width, float height, float opacity)
    {
        plane.GradientType = Kind == GradientKind.Linear ? GradientPlane.Type.Linear : GradientPlane.Type.Radial;
        plane.AngleDegrees = AngleDegrees;
        plane.RadialCenter = RadialCenter;
        plane.RadialRadii = RadialRadii;
        plane.Opacity = opacity;
        plane.GradientColors.Clear();
        plane.GradientStops.Clear();
        foreach (var (color, pos) in ResolveStops(width, height))
        {
            plane.GradientColors.Add(color);
            plane.GradientStops.Add(pos);
        }
    }

    public void ApplyMaskTo(MaskedPlane plane, float width, float height, float opacity)
    {
        plane.MaskType = Kind == GradientKind.Linear ? GradientPlane.Type.Linear : GradientPlane.Type.Radial;
        plane.AngleDegrees = AngleDegrees;
        plane.RadialCenter = RadialCenter;
        plane.RadialRadii = RadialRadii;
        plane.Opacity = opacity;
        plane.Stops.Clear();
        foreach (var (color, pos) in ResolveStops(width, height))
            plane.Stops.Add((pos, color.W));
    }

    private static GradientSpec? ParseFunction(FunctionValue fn)
    {
        var isLinear = string.Equals(fn.Name, "linear-gradient", StringComparison.OrdinalIgnoreCase);
        var isRadial = string.Equals(fn.Name, "radial-gradient", StringComparison.OrdinalIgnoreCase);
        if (!isLinear && !isRadial) return null;
        if (fn.Arguments.Count == 0) return null;

        var angle = 180f; // CSS default: to bottom
        var center = new Vector2(0.5f, 0.5f);
        var radii = new Vector2(0.5f, 0.5f);
        var startIndex = 0;

        if (isLinear && TryParseDirection(fn.Arguments[0], out var parsedAngle))
        {
            angle = parsedAngle;
            startIndex = 1;
        }
        else if (isRadial && TryParseRadialPrelude(fn.Arguments[0], out var parsedCenter, out var parsedRadii))
        {
            center = parsedCenter;
            radii = parsedRadii;
            startIndex = 1;
        }

        var stops = new List<GradientStop>();
        for (var i = startIndex; i < fn.Arguments.Count; i++)
        {
            if (TryParseStop(fn.Arguments[i], out var stop))
                stops.Add(stop);
        }

        if (stops.Count == 0) return null;
        return new GradientSpec(isLinear ? GradientKind.Linear : GradientKind.Radial, angle, center, radii, stops);
    }

    private static bool TryParseDirection(IStyleValue arg, out float angle)
    {
        angle = 180f;
        if (arg is NumberValue num && num.Unit is "deg" or "rad" or "turn")
        {
            angle = num.Unit switch
            {
                "rad" => MathHelper.RadiansToDegrees(num.Value),
                "turn" => num.Value * 360f,
                _ => num.Value
            };
            return true;
        }

        var tokens = Flatten(arg);
        if (tokens.Count >= 2 && tokens[0] is StringValue { Value: var kw } &&
            string.Equals(kw, "to", StringComparison.OrdinalIgnoreCase))
        {
            var dx = 0f;
            var dy = 0f;
            for (var i = 1; i < tokens.Count; i++)
            {
                if (tokens[i] is not StringValue s) continue;
                switch (s.Value.ToLowerInvariant())
                {
                    case "top": dy -= 1f; break;
                    case "bottom": dy += 1f; break;
                    case "right": dx += 1f; break;
                    case "left": dx -= 1f; break;
                }
            }

            if (dx != 0 || dy != 0)
            {
                // CSS angle: 0 = up (0, -1), 90 = right (1, 0), 180 = down (0, 1).
                angle = MathHelper.RadiansToDegrees(MathF.Atan2(dx, -dy));
                if (angle < 0) angle += 360f;
                return true;
            }
        }

        return false;
    }

    private static bool TryParseRadialPrelude(IStyleValue arg, out Vector2 center, out Vector2 radii)
    {
        center = new Vector2(0.5f, 0.5f);
        radii = new Vector2(0.5f, 0.5f);
        var tokens = Flatten(arg);
        // If the first token is a color, this argument is a stop, not a radial prelude.
        if (tokens.Count == 0 || TryParseColor(tokens[0], out _)) return false;

        var atIndex = -1;
        for (var i = 0; i < tokens.Count; i++)
            if (tokens[i] is StringValue s && string.Equals(s.Value, "at", StringComparison.OrdinalIgnoreCase))
            {
                atIndex = i;
                break;
            }

        var sizeEnd = atIndex >= 0 ? atIndex : tokens.Count;
        var sizeNumbers = new List<float>();
        for (var i = 0; i < sizeEnd; i++)
            if (tokens[i] is NumberValue n)
                sizeNumbers.Add(n.Unit == "%" ? n.Value / 100f : n.Value / 100f);

        if (sizeNumbers.Count == 1) radii = new Vector2(sizeNumbers[0], sizeNumbers[0]);
        else if (sizeNumbers.Count >= 2) radii = new Vector2(sizeNumbers[0], sizeNumbers[1]);

        if (atIndex >= 0)
        {
            var pos = new List<float>();
            for (var i = atIndex + 1; i < tokens.Count; i++)
            {
                if (tokens[i] is NumberValue n) pos.Add(n.Unit == "%" ? n.Value / 100f : n.Value);
                else if (tokens[i] is StringValue s)
                {
                    switch (s.Value.ToLowerInvariant())
                    {
                        case "left":
                        case "top": pos.Add(0f); break;
                        case "center": pos.Add(0.5f); break;
                        case "right":
                        case "bottom": pos.Add(1f); break;
                    }
                }
            }

            if (pos.Count >= 1) center.X = pos[0];
            if (pos.Count >= 2) center.Y = pos[1];
        }

        return true;
    }

    private static bool TryParseStop(IStyleValue arg, out GradientStop stop)
    {
        stop = default;
        var tokens = Flatten(arg);
        if (tokens.Count == 0 || !TryParseColor(tokens[0], out var color)) return false;

        GradientStopPosition? position = null;
        if (tokens.Count >= 2 && TryParsePosition(tokens[1], out var parsedPos))
            position = parsedPos;

        stop = new GradientStop(color, position);
        return true;
    }

    internal static bool TryParseColor(IStyleValue token, out Vector4 color)
    {
        color = default;
        switch (token)
        {
            case ColorValue c:
                color = c.Vector;
                return true;
            case StringValue s:
                switch (s.Value.ToLowerInvariant())
                {
                    case "transparent": color = Vector4.Zero; return true;
                    case "black": color = new Vector4(0, 0, 0, 1); return true;
                    case "white": color = Vector4.One; return true;
                }

                if (s.Value.StartsWith('#'))
                {
                    try
                    {
                        color = new ColorValue(s.Value).Vector;
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }

                return false;
            case FunctionValue fn when string.Equals(fn.Name, "rgba", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(fn.Name, "rgb", StringComparison.OrdinalIgnoreCase):
                if (fn.Arguments.Count < 3) return false;
                if (!TryNumber(fn.Arguments[0], out var r) ||
                    !TryNumber(fn.Arguments[1], out var g) ||
                    !TryNumber(fn.Arguments[2], out var b)) return false;
                var a = 1f;
                if (fn.Arguments.Count >= 4 && !TryNumber(fn.Arguments[3], out a)) return false;
                if (r > 1f || g > 1f || b > 1f)
                {
                    r /= 255f;
                    g /= 255f;
                    b /= 255f;
                }

                color = new Vector4(r, g, b, a);
                return true;
            default:
                return false;
        }
    }

    private static bool TryParsePosition(IStyleValue token, out GradientStopPosition pos)
    {
        pos = default;
        switch (token)
        {
            case NumberValue n:
                if (n.Unit == "%")
                {
                    pos = new GradientStopPosition(n.Value / 100f, null);
                    return true;
                }

                var px = n.Unit == "rem" ? n.Value * RootEmPx : n.Value;
                pos = new GradientStopPosition(null, px);
                return true;

            case FunctionValue fn when string.Equals(fn.Name, "calc", StringComparison.OrdinalIgnoreCase) &&
                                       fn.Arguments.Count == 1:
                // Supports calc(100% - 3rem), calc(100% - 48px), etc.
                var inner = Flatten(fn.Arguments[0]);
                if (inner.Count == 3 &&
                    inner[0] is NumberValue { Unit: "%", Value: var pct } &&
                    inner[1] is StringValue { Value: "-" or "+" } op &&
                    inner[2] is NumberValue rhs)
                {
                    var rhsPx = rhs.Unit == "rem" ? rhs.Value * RootEmPx : rhs.Value;
                    if (MathF.Abs(pct - 100f) < 0.01f && op.Value == "-")
                    {
                        pos = new GradientStopPosition(null, rhsPx, FromEnd: true);
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool TryNumber(IStyleValue value, out float result)
    {
        if (value is NumberValue n)
        {
            result = n.Unit == "%" ? n.Value / 100f : n.Value;
            return true;
        }

        if (value is StringValue s && float.TryParse(s.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
            return true;

        result = 0;
        return false;
    }

    private static List<IStyleValue> Flatten(IStyleValue value) =>
        value is ArrayValue arr ? arr.Values : [value];
}

/// <summary>Container alpha mask (CSS <c>mask-image</c>) backed by a <see cref="GradientSpec" />.</summary>
public sealed record AlphaMask(GradientSpec Gradient)
{
    public static AlphaMask? Parse(IStyleValue? value)
    {
        if (value is StringValue s && string.Equals(s.Value.Trim(), "none", StringComparison.OrdinalIgnoreCase))
            return null;
        return GradientSpec.Parse(value) is { } spec ? new AlphaMask(spec) : null;
    }

    public static AlphaMask? Parse(string text) =>
        GradientSpec.ParseString(text) is { } spec ? new AlphaMask(spec) : null;
}
