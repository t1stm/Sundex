using System.Globalization;

namespace Sundex.Components.Abstractions.Values;

/// <summary>
///     Represents a literal pixel value, a percentage value, <c>auto</c>, or a dynamic CSS math / relative-unit
///     expression (<c>vw</c>, <c>vh</c>, <c>dvh</c>, <c>cqh</c>, <c>cqi</c>, <c>clamp()</c>, <c>min()</c>,
///     <c>max()</c>, <c>calc()</c>).
///     When <see cref="IsPercentage" /> is true, <see cref="Value" /> is interpreted as percent (0-100).
/// </summary>
public readonly struct LiteralOrComputable : IEquatable<LiteralOrComputable>
{
    private readonly Func<float, float>? _compute;

    public LiteralOrComputable(float value, bool isPercentage = false, bool auto = false)
    {
        Value = value;
        IsPercentage = isPercentage;
        Auto = auto;
        _compute = null;
    }

    private LiteralOrComputable(Func<float, float> compute)
    {
        Value = 0;
        IsPercentage = false;
        Auto = false;
        _compute = compute;
    }

    public float Value { get; }
    public bool IsPercentage { get; }
    public bool Auto { get; }
    public bool IsDynamic => _compute is not null;

    public static readonly LiteralOrComputable AutoSize = new(0, false, true);

    /// <summary>Creates a dynamic length resolved on each layout pass from the parent's reference size.</summary>
    public static LiteralOrComputable Dynamic(Func<float, float> compute) => new(compute);

    /// <summary>Reads <c>auto</c>, <c>50%</c>, <c>12px</c>, <c>1.5rem</c> or <c>12</c>, as markup and stylesheets write them.</summary>
    public static LiteralOrComputable Parse(string text)
    {
        var value = text.Trim();
        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return AutoSize;
        var percent = value.EndsWith('%');
        if (percent) value = value[..^1];
        else if (value.EndsWith("rem", StringComparison.OrdinalIgnoreCase))
            return new LiteralOrComputable(float.Parse(value[..^3], NumberStyles.Float, CultureInfo.InvariantCulture) * 16f);
        else if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) value = value[..^2];
        return new LiteralOrComputable(
            float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
            percent);
    }

    public static implicit operator LiteralOrComputable(float value)
    {
        return new LiteralOrComputable(value);
    }


    public float Resolve(float reference)
    {
        if (_compute is not null) return _compute(reference);
        return IsPercentage ? reference * (Value / 100f) : Value;
    }

    public override string ToString()
    {
        if (_compute is not null) return "<dynamic>";
        return IsPercentage
            ? Value.ToString(CultureInfo.InvariantCulture) + "%"
            : Value.ToString(CultureInfo.InvariantCulture);
    }

    public static LiteralOrComputable Percent(float percent)
    {
        return new LiteralOrComputable(percent, true);
    }

    public override bool Equals(object? obj)
    {
        return obj is LiteralOrComputable other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Value, IsPercentage, Auto, _compute);
    }

    public static bool operator ==(LiteralOrComputable left, LiteralOrComputable right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(LiteralOrComputable left, LiteralOrComputable right)
    {
        return !left.Equals(right);
    }

    public bool Equals(LiteralOrComputable other)
    {
        return Math.Abs(Value - other.Value) < double.Epsilon &&
               IsPercentage == other.IsPercentage &&
               Auto == other.Auto &&
               ReferenceEquals(_compute, other._compute);
    }
}