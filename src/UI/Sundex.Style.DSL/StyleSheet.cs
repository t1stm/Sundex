using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Core.Animations;
using Sundex.Reactive;
using Sundex.Style.DSL.Abstract;
using Sundex.Style.DSL.Abstract.Values;
using Sundex.Style.DSL.Abstract.Values.Keywords;

namespace Sundex.Style.DSL;

public class StyleSheet(StyleSheetHolder holder)
{
    public Dictionary<string, KeyframedAnimation> ComputedAnimations { get; } = ParseAnimations(holder);
    public Dictionary<string, Dictionary<string, IStyleValue>> Components { get; } = holder.Components;
    public Dictionary<string, Dictionary<string, IStyleValue>> Classes { get; } = holder.Classes;
    public Dictionary<string, Dictionary<string, IStyleValue>> IDTags { get; } = holder.IDTags;

    private static Dictionary<string, KeyframedAnimation> ParseAnimations(StyleSheetHolder holder)
    {
        var animations = new Dictionary<string, KeyframedAnimation>();

        foreach (var (animationName, values) in holder.Animations)
        {
            var keyframes = new List<Keyframe>();
            var keyframesValue = values.TryGetValue("keyframes", out var keyframesStyleValue)
                ? (KeyframesValue)keyframesStyleValue
                : null;

            if (keyframesValue is null) continue;

            var globalSteppingFunction = SteppingFunction.Linear;
            Func<double, double>? globalCurve = null;
            if (values.TryGetValue("timing-function", out var steppingFunctionValue))
                ParseTimingFunction(steppingFunctionValue, ref globalSteppingFunction, ref globalCurve);

            var globalLength = 0f;
            if (values.TryGetValue("duration", out var lengthValue) && lengthValue is NumberValue numberValue)
                globalLength = ParseDurationMs(numberValue);

            if (globalLength < 1)
                throw new ArgumentException("Keyframes length must be positive");

            var delayMs = 0f;
            if (values.TryGetValue("delay", out var delayValue) && delayValue is NumberValue delayNumber)
                delayMs = ParseDurationMs(delayNumber);

            Vector2? scaleOrigin = null;
            if ((values.TryGetValue("origin", out var originValue) ||
                 values.TryGetValue("scale-origin", out originValue) ||
                 values.TryGetValue("transform-origin", out originValue)))
                scaleOrigin = ParseOrigin(originValue);

            var globalLoop = AnimationLoopingMode.None;
            if (values.TryGetValue("loop", out var loopValue) && loopValue is StringValue loopName)
                globalLoop = ParseLoopMode(loopName.Value);

            var entries = keyframesValue.Keyframes.OrderBy(step => step.Percentage).ToList();
            for (var index = 0; index < entries.Count; index++)
            {
                var (percentage, propertiesBlock) = entries[index];
                var spanPct = index + 1 < entries.Count ? Math.Max(0, entries[index + 1].Percentage - percentage) : 0.0;

                var keyframe = new Keyframe
                {
                    SteppingFunction = globalSteppingFunction,
                    CustomCurve = globalCurve,
                    LengthMs = (float)(globalLength * spanPct)
                };

                foreach (var (property, value) in propertiesBlock)
                    ParseKeyframeProperties(property, value, ref keyframe);
                keyframes.Add(keyframe);
            }

            var keyframed = new KeyframedAnimation(keyframes)
            {
                DelayMs = delayMs,
                ScaleOrigin = scaleOrigin,
                LoopingMode = globalLoop
            };
            animations.Add(animationName, keyframed);
        }

        return animations;
    }

    private static float ParseDurationMs(NumberValue numberValue) => numberValue.Unit switch
    {
        "" or "ms" => numberValue.Value,
        "s" => numberValue.Value * 1000f,
        "m" => numberValue.Value * 60000f,
        _ => throw new ArgumentException($"Invalid length unit {numberValue.Unit}")
    };

    private static void ParseTimingFunction(IStyleValue value, ref SteppingFunction stepping, ref Func<double, double>? curve)
    {
        switch (value)
        {
            case FunctionValue { Name: "cubic-bezier", Arguments.Count: 4 } bezier:
                var pts = bezier.Arguments.Select(arg => arg is NumberValue num
                    ? (double)num.Value
                    : throw new ArgumentException($"cubic-bezier takes numbers, not {arg}")).ToArray();
                curve = Ease.Bezier(pts[0], pts[1], pts[2], pts[3]);
                break;
            case StringValue { Value: "ease" }:
                curve = Ease.Bezier(0.25, 0.1, 0.25, 1);
                break;
            case StringValue stringValue:
                stepping = SteppingFunctions.ParseSteppingFunction(stringValue.Value);
                curve = null;
                break;
        }
    }

    private static AnimationLoopingMode ParseLoopMode(string value) => value switch
    {
        "none" => AnimationLoopingMode.None,
        "invert" => AnimationLoopingMode.Invert,
        "loop-start" => AnimationLoopingMode.LoopStart,
        "reset" => AnimationLoopingMode.ResetToStart,
        _ => throw new ArgumentException("Invalid loop mode")
    };

    private static Vector2 ParseOrigin(IStyleValue value)
    {
        static float Axis(IStyleValue item, bool horizontal) => item switch
        {
            NumberValue num => num.Unit is "%" ? num.Value / 100f : num.Value,
            StringValue { Value: var s } => s.ToLowerInvariant() switch
            {
                "left" when horizontal => 0f,
                "right" when horizontal => 1f,
                "top" when !horizontal => 0f,
                "bottom" when !horizontal => 1f,
                "center" => 0.5f,
                _ => 0.5f
            },
            _ => 0.5f
        };

        return value switch
        {
            VectorValue vec => new Vector2((float)vec.X, (float)vec.Y),
            ArrayValue { Values: [var first] } => ParseSingleOrigin(first),
            ArrayValue { Values: [var first, var second, ..] } => new Vector2(Axis(first, true), Axis(second, false)),
            _ => ParseSingleOrigin(value)
        };

        static Vector2 ParseSingleOrigin(IStyleValue item) => item is StringValue { Value: var s }
            ? s.ToLowerInvariant() switch
            {
                "top" => new Vector2(0.5f, 0f),
                "bottom" => new Vector2(0.5f, 1f),
                "left" => new Vector2(0f, 0.5f),
                "right" => new Vector2(1f, 0.5f),
                _ => new Vector2(0.5f, 0.5f)
            }
            : new Vector2(Axis(item, true), 0.5f);
    }

    private static void ParseKeyframeProperties(string property, IStyleValue value, ref Keyframe keyframe)
    {
        switch (property)
        {
            case "timing-function":
            {
                ParseTimingFunction(value, ref keyframe.SteppingFunction, ref keyframe.CustomCurve);
                break;
            }

            case "transform" when value is VectorValue vectorValue:
            {
                keyframe.Position = vectorValue.Count switch
                {
                    2 => new Vector3((float)vectorValue.X, (float)vectorValue.Y, 0),
                    3 => new Vector3((float)vectorValue.X, (float)vectorValue.Y,
                        (float)(vectorValue.Z ?? 0)),
                    _ => throw new ArgumentException("Invalid vector count for transform property")
                };
                break;
            }

            case "translate":
            {
                var parts = value is ArrayValue array ? array.Values : [value];
                if (value is VectorValue vec)
                {
                    keyframe.Position = new Vector3((float)vec.X, (float)vec.Y, (float)(vec.Z ?? 0));
                }
                else
                {
                    if (parts.Count >= 1 && parts[0] is NumberValue nx) ApplyTranslateAxis(nx, true, ref keyframe);
                    if (parts.Count >= 2 && parts[1] is NumberValue ny) ApplyTranslateAxis(ny, false, ref keyframe);
                }

                break;
            }

            case "translate-x" when value is NumberValue tx:
            {
                ApplyTranslateAxis(tx, true, ref keyframe);
                break;
            }

            case "translate-y" when value is NumberValue ty:
            {
                ApplyTranslateAxis(ty, false, ref keyframe);
                break;
            }

            case "opacity" when value is NumberValue numberValue:
            {
                keyframe.Opacity = numberValue.Unit is "%" ? numberValue.Value / 100f : numberValue.Value;
                break;
            }

            case "color" or "fill" when value is ColorValue colorValue:
            {
                keyframe.Color = colorValue.Vector;
                break;
            }

            case "border-radius" when value is NumberValue radiusValue:
            {
                keyframe.BorderRadiusIsPercent = radiusValue.Unit is "%";
                keyframe.BorderRadius = radiusValue.Unit is "%" ? radiusValue.Value / 100f : radiusValue.Value;
                break;
            }

            case "blur" when value is NumberValue blurValue:
            {
                keyframe.Blur = blurValue.Value;
                break;
            }

            case "rotate" when value is NumberValue rotateValue:
            {
                keyframe.Rotation = rotateValue.Unit switch
                {
                    "rad" => rotateValue.Value,
                    "turn" => rotateValue.Value * MathF.Tau,
                    _ => MathHelper.DegreesToRadians(rotateValue.Value)
                };
                break;
            }

            case "loop" when value is StringValue loopString:
            {
                keyframe.LoopingMode = ParseLoopMode(loopString.Value);
                break;
            }

            case "scale" when value is NumberValue uniformScale:
            {
                keyframe.Scale = new Vector3(uniformScale.Value, uniformScale.Value, 1);
                break;
            }

            case "scale" when value is ArrayValue { Values: [NumberValue sx, NumberValue sy, ..] }:
            {
                keyframe.Scale = new Vector3(sx.Value, sy.Value, 1);
                break;
            }

            case "scale" when value is VectorValue vectorValue:
            {
                keyframe.Scale = vectorValue.Count switch
                {
                    2 => new Vector3((float)vectorValue.X, (float)vectorValue.Y, 1),
                    3 => new Vector3((float)vectorValue.X, (float)vectorValue.Y,
                        (float)(vectorValue.Z ?? 1)),
                    _ => throw new ArgumentException("Invalid scale vector length")
                };
                break;
            }
        }
    }

    private static void ApplyTranslateAxis(NumberValue number, bool horizontal, ref Keyframe keyframe)
    {
        if (number.Unit is "%")
        {
            if (horizontal) keyframe.TranslatePercent.X = number.Value / 100f;
            else keyframe.TranslatePercent.Y = number.Value / 100f;
        }
        else
        {
            if (horizontal) keyframe.Position.X = number.Value;
            else keyframe.Position.Y = number.Value;
        }
    }

    public IStyleValue? GetStyleValueForTag(string name, string property)
    {
        var ids = IDTags.GetAlternateLookup<ReadOnlySpan<char>>();
        var classes = Classes.GetAlternateLookup<ReadOnlySpan<char>>();
        var components = Components.GetAlternateLookup<ReadOnlySpan<char>>();

        if (ids.TryGetValue(name, out var idProps) && idProps.TryGetValue(property, out var idValue)) return idValue;
        if (classes.TryGetValue(name, out var classProps) && classProps.TryGetValue(property, out var classValue))
            return classValue;
        if (components.TryGetValue(name, out var componentProps) &&
            componentProps.TryGetValue(property, out var componentValue)) return componentValue;
        return null;
    }

    /// <summary>
    ///     Returns the property overrides for a given state on a tag (id, class, or component),
    ///     or null if no state block is defined for that tag/state combination.
    /// </summary>
    public Dictionary<string, IStyleValue>? GetStateOverrideForTag(string name, string state)
    {
        if (state.Length > 1024)
            throw new ArgumentException("State name is too long.");

        Span<char> keySpan = stackalloc char[state.Length + "state[]".Length];
        keySpan.TryWrite($"state[{state}]", out _);
        ReadOnlySpan<char> readonlyKeySpan = keySpan;

        var ids = IDTags.GetAlternateLookup<ReadOnlySpan<char>>();
        var classes = Classes.GetAlternateLookup<ReadOnlySpan<char>>();
        var components = Components.GetAlternateLookup<ReadOnlySpan<char>>();

        if (ids.TryGetValue(name, out var idProps) && idProps.GetAlternateLookup<ReadOnlySpan<char>>()
                .TryGetValue(readonlyKeySpan, out var idState) &&
            Block(idState) is { } idBlock) return idBlock.Properties;
        if (classes.TryGetValue(name, out var classProps) && classProps.GetAlternateLookup<ReadOnlySpan<char>>()
                .TryGetValue(readonlyKeySpan, out var classState) &&
            Block(classState) is { } classBlock) return classBlock.Properties;
        if (components.TryGetValue(name, out var componentProps) &&
            componentProps.GetAlternateLookup<ReadOnlySpan<char>>()
                .TryGetValue(readonlyKeySpan, out var componentState) &&
            Block(componentState) is { } componentBlock) return componentBlock.Properties;
        return null;
    }

    /// <summary>A state or media block, written plain or as <c>!override { … }</c>, which once went unread.</summary>
    private static BlockValue? Block(IStyleValue value) => value switch
    {
        BlockValue block => block,
        OverrideValue { Value: BlockValue block } => block,
        _ => null
    };

    private readonly Dictionary<string, MediaRule[]> _media = new(StringComparer.Ordinal);

    /// <summary>
    ///     The <c>media[…]</c> blocks of a tag, class or id, in the order written. Empty when it has none,
    ///     which is most of them, so this is cached per name.
    /// </summary>
    public MediaRule[] GetMediaRulesForTag(string name)
    {
        if (_media.TryGetValue(name, out var rules)) return rules;
        var found = new List<MediaRule>();
        foreach (var source in new[] { Components, Classes, IDTags })
            if (source.TryGetValue(name, out var properties))
                foreach (var (key, value) in properties)
                    if (key.StartsWith("media[", StringComparison.Ordinal) && Block(value) is { } block)
                        found.Add(new MediaRule(MediaCondition.Parse(key[6..^1]), block.Properties));
        return _media[name] = [.. found];
    }
}

/// <summary>A <c>media[…]</c> block: when its condition holds for the viewport, its properties apply.</summary>
public sealed record MediaRule(MediaCondition Condition, Dictionary<string, IStyleValue> Properties);

/// <summary>
///     <c>min-width = 640px, max-height = 320px</c>: every part must hold. Sizes are in UI units, the
///     viewport the UI is laid out in. <c>reduced-motion</c> holds while the reader asks for less motion
///     (CSS <c>prefers-reduced-motion: reduce</c>), and <c>pointer-coarse</c> or <c>pointer-fine</c> while the
///     pointer is a finger or a mouse.
/// </summary>
public sealed class MediaCondition
{
    private readonly List<(string Feature, float Value)> _parts = [];
    private bool _reducedMotion;
    private bool? _coarse;

    public static MediaCondition Parse(string text)
    {
        var condition = new MediaCondition();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Trim() == "reduced-motion")
            {
                condition._reducedMotion = true;
                continue;
            }

            if (part.Trim() is "pointer-coarse" or "pointer-fine")
            {
                condition._coarse = part.Trim() == "pointer-coarse";
                continue;
            }

            var pieces = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pieces.Length != 2)
                throw new FormatException($"'{part}' isn't a media feature: write min-width = 640px, reduced-motion, pointer-coarse or pointer-fine.");
            var number = pieces[1].EndsWith("px", StringComparison.OrdinalIgnoreCase) ? pieces[1][..^2] : pieces[1];
            var feature = pieces[0];
            if (feature is not ("min-width" or "max-width" or "min-height" or "max-height"))
                throw new FormatException($"Unknown media feature '{feature}': use min-width, max-width, min-height or max-height.");
            condition._parts.Add((feature, float.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture)));
        }

        return condition;
    }

    public bool Holds(float width, float height, bool reducedMotion = false, bool coarsePointer = false)
    {
        if (_reducedMotion && !reducedMotion || _coarse is { } coarse && coarse != coarsePointer) return false;
        foreach (var (feature, value) in _parts)
        {
            var holds = feature switch
            {
                "min-width" => width >= value,
                "max-width" => width <= value,
                "min-height" => height >= value,
                _ => height <= value
            };
            if (!holds) return false;
        }

        return true;
    }
}
