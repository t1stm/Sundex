using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Abstractions.Values;

/// <summary>Pivot point of a render transform, relative to the element's box (CSS <c>transform-origin</c>).</summary>
public readonly record struct TransformOrigin(LiteralOrComputable X, LiteralOrComputable Y)
{
    public static readonly TransformOrigin Center = new(LiteralOrComputable.Percent(50), LiteralOrComputable.Percent(50));

    public static TransformOrigin Parse(IStyleValue value) => value switch
    {
        ArrayValue { Values: [var first] } => ParseSingle(first),
        ArrayValue { Values: [var first, var second, ..] } => ParsePair(first, second),
        VectorValue vec => new TransformOrigin(new LiteralOrComputable((float)vec.X, false),
            new LiteralOrComputable((float)vec.Y, false)),
        _ => ParseSingle(value)
    };

    private static TransformOrigin ParseSingle(IStyleValue item)
    {
        if (item is StringValue { Value: var word })
            switch (word.ToLowerInvariant())
            {
                case "top": return new TransformOrigin(LiteralOrComputable.Percent(50), LiteralOrComputable.Percent(0));
                case "bottom": return new TransformOrigin(LiteralOrComputable.Percent(50), LiteralOrComputable.Percent(100));
                case "left": return new TransformOrigin(LiteralOrComputable.Percent(0), LiteralOrComputable.Percent(50));
                case "right": return new TransformOrigin(LiteralOrComputable.Percent(100), LiteralOrComputable.Percent(50));
                case "center": return Center;
            }

        return new TransformOrigin(ParseAxis(item, true), LiteralOrComputable.Percent(50));
    }

    private static TransformOrigin ParsePair(IStyleValue first, IStyleValue second)
    {
        // CSS allows vertical keyword first ("top left"): swap to (X, Y) when written that way.
        if (first is StringValue { Value: var a } && IsVerticalKeyword(a) &&
            (second is not StringValue { Value: var b } || !IsVerticalKeyword(b)))
            return new TransformOrigin(ParseAxis(second, true), ParseAxis(first, false));

        return new TransformOrigin(ParseAxis(first, true), ParseAxis(second, false));
    }

    private static bool IsVerticalKeyword(string value) =>
        value.Equals("top", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("bottom", StringComparison.OrdinalIgnoreCase);

    private static LiteralOrComputable ParseAxis(IStyleValue value, bool horizontal) => value switch
    {
        NumberValue number => new LiteralOrComputable(number.Value, number.Unit is "%"),
        StringValue { Value: var word } => word.ToLowerInvariant() switch
        {
            "left" when horizontal => LiteralOrComputable.Percent(0),
            "right" when horizontal => LiteralOrComputable.Percent(100),
            "top" when !horizontal => LiteralOrComputable.Percent(0),
            "bottom" when !horizontal => LiteralOrComputable.Percent(100),
            "center" => LiteralOrComputable.Percent(50),
            _ => LiteralOrComputable.Parse(word)
        },
        _ => LiteralOrComputable.Percent(50)
    };
}
