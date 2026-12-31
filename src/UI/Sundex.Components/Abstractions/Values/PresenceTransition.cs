using System.Globalization;
using Sundex.Style.DSL;
using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Abstractions.Values;

/// <summary>Built-in enter/exit transition shapes (Svelte <c>in:</c>/<c>out:</c>).</summary>
public enum PresenceKind
{
    Fade,
    Slide,
    Scale,
    Fly
}

/// <summary>
///     An element's enter (<c>in</c>) or exit (<c>out</c>) transition: shape, optional offset or start
///     scale, duration, optional delay and easing curve. Examples:
///     <c>fade 150ms ease</c>, <c>scale 0.95 180ms ease-out</c>, <c>fly 0 16px 200ms cubic-bezier(0.2, 0.7, 0.3, 1)</c>,
///     <c>slide 180ms ease-out</c>. A <c>fly</c> fades from nothing unless a third number, before the
///     duration, gives the opacity it starts from: <c>fly 0 100% 1 200ms</c> only moves.
/// </summary>
public readonly record struct PresenceTransition(
    PresenceKind Kind,
    double Milliseconds,
    double Delay,
    Func<double, double> Curve,
    LiteralOrComputable OffsetX = default,
    LiteralOrComputable OffsetY = default,
    float StartScale = 0.95f,
    float StartOpacity = 0)
{
    private const double DefaultDurationMs = 200;

    /// <summary>Parses a markup attribute string using the same syntax as a stylesheet value.</summary>
    public static PresenceTransition Parse(string text)
    {
        var sheet = StyleParser.Parse($"class _ {{ v = {text}; }}");
        return Parse(sheet.Classes["_"]["v"]);
    }

    /// <summary>Parses a stylesheet value (sequence of kind, optional params, duration, curve and delay).</summary>
    public static PresenceTransition Parse(IStyleValue value)
    {
        var parts = value is ArrayValue array ? array.Values : [value];
        if (parts.Count == 0 || parts[0] is not StringValue { Value: var kindName } ||
            !Enum.TryParse<PresenceKind>(kindName, true, out var kind))
            throw new FormatException($"Expected a transition kind (fade, slide, scale, fly), got: {value}");

        double? duration = null;
        double delay = 0;
        Func<double, double>? curve = null;
        var numbers = new List<NumberValue>();

        for (var index = 1; index < parts.Count; index++)
            switch (parts[index])
            {
                case NumberValue { Unit: "ms" or "s" } time when duration is null:
                    duration = time.Unit == "s" ? time.Value * 1000 : time.Value;
                    break;
                case NumberValue { Unit: "ms" or "s" } time:
                    delay = time.Unit == "s" ? time.Value * 1000 : time.Value;
                    break;
                case NumberValue number:
                    numbers.Add(number);
                    break;
                default:
                    curve = Transitions.Curve(parts[index]);
                    break;
            }

        var offsetX = new LiteralOrComputable(0, false);
        var offsetY = new LiteralOrComputable(0, false);
        var startScale = 0.95f;
        var startOpacity = 0f;

        switch (kind)
        {
            case PresenceKind.Fly:
                if (numbers.Count >= 2)
                {
                    offsetX = ToLength(numbers[0]);
                    offsetY = ToLength(numbers[1]);
                    if (numbers.Count >= 3)
                    {
                        if (duration is null) duration = numbers[2].Value;
                        else startOpacity = numbers[2].Value;
                    }
                }
                else if (numbers.Count == 1)
                {
                    offsetY = ToLength(numbers[0]);
                }

                break;
            case PresenceKind.Scale:
                if (numbers.Count >= 1)
                {
                    startScale = numbers[0].Value;
                    if (duration is null && numbers.Count >= 2) duration = numbers[1].Value;
                }

                break;
            default:
                if (duration is null && numbers.Count >= 1) duration = numbers[0].Value;
                if (numbers.Count >= 2 && delay == 0) delay = numbers[1].Value;
                break;
        }

        curve ??= Transitions.Curve(new StringValue("ease"));
        return new PresenceTransition(kind, duration ?? DefaultDurationMs, delay, curve, offsetX, offsetY, startScale, startOpacity);
    }

    private static LiteralOrComputable ToLength(NumberValue number) => number.Unit switch
    {
        "%" => LiteralOrComputable.Percent(number.Value),
        "" or "px" => new LiteralOrComputable(number.Value, false),
        _ => throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"Not a fly offset: {number}"))
    };
}
