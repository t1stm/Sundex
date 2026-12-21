using System.Globalization;
using Sundex.Style.DSL;
using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Abstractions.Values;

/// <summary>Evaluation context for CSS relative units and math functions (<c>vw</c>, <c>vh</c>, <c>dvh</c>, <c>cqh</c>, <c>cqi</c>, <c>rem</c>, <c>%</c>).</summary>
public readonly record struct StyleLengthContext(
    float PercentReference,
    float ViewportWidth,
    float ViewportHeight,
    float ContainerWidth,
    float ContainerHeight,
    float RootFontSize = 16f);

/// <summary>
///     Evaluates CSS relative units (<c>rem</c>, <c>vw</c>, <c>vh</c>, <c>dvh</c>, <c>vmin</c>, <c>vmax</c>,
///     <c>cqi</c>, <c>cqh</c>, <c>%</c>) and math functions (<c>clamp()</c>, <c>min()</c>, <c>max()</c>,
///     <c>calc()</c>) parsed by <see cref="StyleParser" /> (S8).
/// </summary>
public static class CssMath
{
    public static bool IsMathFunction(IStyleValue? value) =>
        value is FunctionValue fn && fn.Name.ToLowerInvariant() is "clamp" or "min" or "max" or "calc";

    public static bool IsRelativeUnit(string unit) => unit.ToLowerInvariant() is
        "rem" or "em" or "vw" or "vh" or "dvh" or "svh" or "lvh" or "vmin" or "vmax" or "cqi" or "cqw" or "cqh" or "cqb";

    public static bool UsesViewportUnits(IStyleValue? value) => value switch
    {
        NumberValue n => n.Unit.ToLowerInvariant() is "vw" or "vh" or "dvh" or "svh" or "lvh" or "vmin" or "vmax",
        FunctionValue fn => fn.Arguments.Any(UsesViewportUnits),
        ArrayValue arr => arr.Values.Any(UsesViewportUnits),
        _ => false
    };

    public static bool UsesContainerUnits(IStyleValue? value) => value switch
    {
        NumberValue n => n.Unit.ToLowerInvariant() is "cqi" or "cqw" or "cqh" or "cqb",
        FunctionValue fn => fn.Arguments.Any(UsesContainerUnits),
        ArrayValue arr => arr.Values.Any(UsesContainerUnits),
        _ => false
    };

    public static bool UsesPercentage(IStyleValue? value) => value switch
    {
        NumberValue n => n.Unit == "%",
        FunctionValue fn => fn.Arguments.Any(UsesPercentage),
        ArrayValue arr => arr.Values.Any(UsesPercentage),
        _ => false
    };

    public static bool CanEvaluate(IStyleValue? value) => value switch
    {
        NumberValue n => IsRelativeUnit(n.Unit) || n.Unit is "" or "px" or "%",
        FunctionValue fn => IsMathFunction(fn),
        _ => false
    };

    public static float Evaluate(IStyleValue value, in StyleLengthContext ctx)
    {
        switch (value)
        {
            case NumberValue num:
                return ResolveNumber(num, ctx);

            case FunctionValue fn:
                switch (fn.Name.ToLowerInvariant())
                {
                    case "calc":
                        return fn.Arguments.Count > 0 ? EvaluateExpression(fn.Arguments[0], ctx) : 0f;
                    case "clamp" when fn.Arguments.Count >= 3:
                    {
                        var minVal = EvaluateExpression(fn.Arguments[0], ctx);
                        var prefVal = EvaluateExpression(fn.Arguments[1], ctx);
                        var maxVal = EvaluateExpression(fn.Arguments[2], ctx);
                        return MathF.Max(minVal, MathF.Min(prefVal, maxVal));
                    }
                    case "min" when fn.Arguments.Count > 0:
                    {
                        var result = EvaluateExpression(fn.Arguments[0], ctx);
                        for (var i = 1; i < fn.Arguments.Count; i++)
                            result = MathF.Min(result, EvaluateExpression(fn.Arguments[i], ctx));
                        return result;
                    }
                    case "max" when fn.Arguments.Count > 0:
                    {
                        var result = EvaluateExpression(fn.Arguments[0], ctx);
                        for (var i = 1; i < fn.Arguments.Count; i++)
                            result = MathF.Max(result, EvaluateExpression(fn.Arguments[i], ctx));
                        return result;
                    }
                    default:
                        return 0f;
                }

            case ArrayValue arr:
                return EvaluateExpression(arr, ctx);

            case StringValue s:
                if (float.TryParse(s.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
                return 0f;

            default:
                return 0f;
        }
    }

    public static float EvaluateString(string expression, in StyleLengthContext ctx)
    {
        var parsed = StyleParser.Parse($"class _ {{ v = {expression}; }}").Classes["_"]["v"];
        return Evaluate(parsed, ctx);
    }

    private static float EvaluateExpression(IStyleValue expr, in StyleLengthContext ctx)
    {
        if (expr is not ArrayValue arr) return Evaluate(expr, ctx);
        var tokens = arr.Values;
        if (tokens.Count == 0) return 0f;
        if (tokens.Count == 1) return Evaluate(tokens[0], ctx);

        // Two-pass operator precedence: evaluate * and / first, then + and -.
        var values = new List<float>(tokens.Count);
        var ops = new List<char>(tokens.Count);
        var expectValue = true;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!expectValue && token is StringValue { Value: "+" or "-" or "*" or "/" } opToken)
            {
                ops.Add(opToken.Value[0]);
                expectValue = true;
                continue;
            }

            if (expectValue)
            {
                var sign = 1f;
                if (token is StringValue { Value: "-" })
                {
                    sign = -1f;
                    i++;
                    if (i >= tokens.Count) break;
                    token = tokens[i];
                }
                else if (token is StringValue { Value: "+" })
                {
                    i++;
                    if (i >= tokens.Count) break;
                    token = tokens[i];
                }

                values.Add(sign * Evaluate(token, ctx));
                expectValue = false;
            }
            else if (token is NumberValue neg && neg.Value < 0)
            {
                // Handles "100% -8px" where the lexer absorbed '-' into the negative number.
                ops.Add('+');
                values.Add(ResolveNumber(neg, ctx));
            }
        }

        if (values.Count == 0) return 0f;

        // Pass 1: * and /
        for (var i = 0; i < ops.Count && i + 1 < values.Count;)
        {
            if (ops[i] is '*' or '/')
            {
                values[i] = ops[i] == '*'
                    ? values[i] * values[i + 1]
                    : (MathF.Abs(values[i + 1]) > 1e-6f ? values[i] / values[i + 1] : 0f);
                values.RemoveAt(i + 1);
                ops.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }

        // Pass 2: + and -
        var acc = values[0];
        for (var i = 0; i < ops.Count && i + 1 < values.Count; i++)
            acc = ops[i] == '-' ? acc - values[i + 1] : acc + values[i + 1];

        return acc;
    }

    private static float ResolveNumber(NumberValue num, in StyleLengthContext ctx) =>
        num.Unit.ToLowerInvariant() switch
        {
            "" or "px" => num.Value,
            "rem" or "em" => num.Value * ctx.RootFontSize,
            "%" => ctx.PercentReference * (num.Value / 100f),
            "vw" => ctx.ViewportWidth * (num.Value / 100f),
            "vh" or "dvh" or "svh" or "lvh" => ctx.ViewportHeight * (num.Value / 100f),
            "vmin" => MathF.Min(ctx.ViewportWidth, ctx.ViewportHeight) * (num.Value / 100f),
            "vmax" => MathF.Max(ctx.ViewportWidth, ctx.ViewportHeight) * (num.Value / 100f),
            "cqi" or "cqw" => ctx.ContainerWidth * (num.Value / 100f),
            "cqh" or "cqb" => ctx.ContainerHeight * (num.Value / 100f),
            _ => num.Value
        };
}
