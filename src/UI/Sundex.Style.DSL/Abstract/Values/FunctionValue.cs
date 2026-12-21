namespace Sundex.Style.DSL.Abstract.Values;

/// <summary>A call written in a value, such as <c>cubic-bezier(0.2, 0.7, 0.3, 1)</c>: its name and arguments.</summary>
public record FunctionValue(string Name, List<IStyleValue> Arguments) : IStyleValue
{
    object IStyleValue.Value => Arguments;

    public override string ToString()
    {
        return $"{Name}({string.Join(", ", Arguments)})";
    }
}
