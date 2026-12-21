using OpenTK.Mathematics;
using Sundex.Style.DSL;
using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Abstractions.Values;

/// <summary>CSS <c>box-shadow</c>: outer or inset shadow with offset, blur, spread and colour.</summary>
public readonly record struct BoxShadow(
    float OffsetX,
    float OffsetY,
    float Blur,
    float Spread,
    Vector4 Color,
    bool Inset = false)
{
    public static readonly BoxShadow None = default;

    public bool IsVisible => Color.W > 0;

    public static BoxShadow Parse(IStyleValue? value)
    {
        if (value is null) return None;
        if (value is StringValue s)
        {
            if (string.IsNullOrWhiteSpace(s.Value) || string.Equals(s.Value.Trim(), "none", StringComparison.OrdinalIgnoreCase))
                return None;
            var parsed = StyleParser.Parse($"class _ {{ v = {s.Value}; }}").Classes["_"]["v"];
            return Parse(parsed);
        }

        var tokens = value is ArrayValue arr ? arr.Values : [value];
        var inset = false;
        var color = Vector4.Zero;
        var hasColor = false;
        Span<float> lengths = stackalloc float[4];
        var lengthCount = 0;

        foreach (var token in tokens)
        {
            if (token is StringValue kw && string.Equals(kw.Value, "inset", StringComparison.OrdinalIgnoreCase))
            {
                inset = true;
                continue;
            }

            if (token is StringValue noneKw && string.Equals(noneKw.Value, "none", StringComparison.OrdinalIgnoreCase))
                return None;

            if (GradientSpec.TryParseColor(token, out var parsedColor))
            {
                color = parsedColor;
                hasColor = true;
                continue;
            }

            if (token is NumberValue num && lengthCount < 4)
            {
                lengths[lengthCount++] = num.Unit == "rem" ? num.Value * 16f : num.Value;
            }
        }

        if (!hasColor || color.W <= 0 || lengthCount < 2) return None;
        return new BoxShadow(
            lengths[0],
            lengths[1],
            lengthCount >= 3 ? MathF.Max(0f, lengths[2]) : 0f,
            lengthCount >= 4 ? lengths[3] : 0f,
            color,
            inset);
    }

    public static BoxShadow Parse(string text) => Parse(new StringValue(text));
}

/// <summary>CSS <c>outline</c>: width and colour drawn without affecting layout (focus rings).</summary>
public readonly record struct OutlineSpec(float Width, Vector4 Color)
{
    public static readonly OutlineSpec None = default;

    public bool IsVisible => Width > 0 && Color.W > 0;

    public static OutlineSpec Parse(IStyleValue? value)
    {
        if (value is null) return None;
        if (value is StringValue s)
        {
            if (string.IsNullOrWhiteSpace(s.Value) || string.Equals(s.Value.Trim(), "none", StringComparison.OrdinalIgnoreCase))
                return None;
            var parsed = StyleParser.Parse($"class _ {{ v = {s.Value}; }}").Classes["_"]["v"];
            return Parse(parsed);
        }

        var tokens = value is ArrayValue arr ? arr.Values : [value];
        float width = 0;
        var color = Vector4.Zero;

        foreach (var token in tokens)
        {
            if (token is StringValue kw && string.Equals(kw.Value, "none", StringComparison.OrdinalIgnoreCase))
                return None;

            if (GradientSpec.TryParseColor(token, out var parsedColor))
            {
                color = parsedColor;
                continue;
            }

            if (token is NumberValue num)
                width = MathF.Max(0f, num.Unit == "rem" ? num.Value * 16f : num.Value);
        }

        return width > 0 && color.W > 0 ? new OutlineSpec(width, color) : None;
    }

    public static OutlineSpec Parse(string text) => Parse(new StringValue(text));
}
