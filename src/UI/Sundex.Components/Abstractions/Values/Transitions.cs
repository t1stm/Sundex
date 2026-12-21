using System.Globalization;
using Sundex.Core.Animations;
using Sundex.Reactive;
using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Abstractions.Values;

/// <summary>
///     CSS <c>transition</c>: how long each property takes to reach a new value, along which curve and
///     after what delay. Written <c>transition = { fill = 150ms ease; scale = 200ms cubic-bezier(0.2, 0.7,
///     0.3, 1); }</c>, or <c>transition = 150ms ease</c> for every property. <c>all</c> names every
///     property not named on its own.
/// </summary>
public sealed class Transitions
{
    // CSS's own keyword curves, which differ from the stepping functions of the same names.
    private static readonly Dictionary<string, Func<double, double>> Keywords = new()
    {
        ["linear"] = progress => progress,
        ["ease"] = Ease.Bezier(0.25, 0.1, 0.25, 1),
        ["ease-in"] = Ease.Bezier(0.42, 0, 1, 1),
        ["ease-out"] = Ease.Bezier(0, 0, 0.58, 1),
        ["ease-in-out"] = Ease.Bezier(0.42, 0, 0.58, 1)
    };

    private readonly Dictionary<string, Spec> _specs;

    public Transitions(IReadOnlyDictionary<string, Spec> specs) => _specs = new Dictionary<string, Spec>(specs);

    public IReadOnlyDictionary<string, Spec> Specs => _specs;

    /// <summary>The transition for <paramref name="property" />, or for <c>all</c>; null for none.</summary>
    public Spec? For(string property) =>
        _specs.TryGetValue(property, out var spec) || _specs.TryGetValue("all", out spec) ? spec : null;

    /// <summary>A block of properties, or one transition (a number, or a number and a curve) for all of them.</summary>
    public static Transitions Parse(IStyleValue value)
    {
        if (value is BlockValue block)
            return new Transitions(block.Properties.ToDictionary(pair => pair.Key, pair => ParseSpec(pair.Value)));
        return new Transitions(new Dictionary<string, Spec> { ["all"] = ParseSpec(value) });
    }

    /// <summary>A duration, then a curve and a delay in either order, as CSS reads them. A bare number is milliseconds.</summary>
    public static Spec ParseSpec(IStyleValue value)
    {
        var parts = value is ArrayValue array ? array.Values : [value];
        double? duration = null;
        double delay = 0;
        var curve = Keywords["ease"];
        foreach (var part in parts)
            switch (part)
            {
                case NumberValue number when duration == null:
                    duration = Milliseconds(number);
                    break;
                case NumberValue number:
                    delay = Milliseconds(number);
                    break;
                default:
                    curve = Curve(part);
                    break;
            }

        return new Spec(duration ?? 0, delay, curve);
    }

    /// <summary>
    ///     A CSS curve (<c>linear</c>, <c>ease</c>, <c>ease-in</c>, <c>ease-out</c>, <c>ease-in-out</c>,
    ///     <c>cubic-bezier(…)</c>), or any other <see cref="SteppingFunctions" /> name.
    /// </summary>
    public static Func<double, double> Curve(IStyleValue value)
    {
        switch (value)
        {
            case FunctionValue { Name: "cubic-bezier", Arguments.Count: 4 } bezier:
            {
                var points = bezier.Arguments.Select(argument => argument is NumberValue number
                    ? number.Value
                    : throw new FormatException($"cubic-bezier takes numbers, not {argument}")).ToArray();
                return Ease.Bezier(points[0], points[1], points[2], points[3]);
            }
            case StringValue { Value: var name } when Keywords.TryGetValue(name, out var keyword):
                return keyword;
            case StringValue { Value: var name }:
            {
                var function = SteppingFunctions.ParseSteppingFunction(name);
                return progress => SteppingFunctions.Apply(function, (float)progress);
            }
            default:
                throw new FormatException($"Not a transition curve: {value}");
        }
    }

    private static double Milliseconds(NumberValue number) => number.Unit switch
    {
        "s" => number.Value * 1000,
        "" or "ms" => number.Value,
        _ => throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"Not a duration: {number}"))
    };

    /// <summary>One property's transition: how long, after what delay, along which curve (progress 0 to 1 in, 0 to 1 out).</summary>
    public readonly record struct Spec(double Milliseconds, double Delay, Func<double, double> Curve);
}
