using System.Globalization;
using Sundex.Reactive;

namespace Sundex.Editor;

/// <summary>One row of the Graphics panel: a setting, its choices and the one in use.</summary>
public sealed class GraphicsOption
{
    private readonly Func<string> _current;
    private readonly Action<string> _apply;
    private readonly Action _restore;

    private GraphicsOption(string id, string label, IReadOnlyList<string> choices, Func<string> current,
        Action<string> apply, Action restore)
    {
        (Id, Label, Choices) = (id, label, choices);
        (_current, _apply, _restore) = (current, apply, restore);
        Picked = Rx.State(current());
    }

    /// <summary>The setting's name in the saved file.</summary>
    public string Id { get; }

    public string Label { get; }
    public IReadOnlyList<string> Choices { get; }

    /// <summary>The lowest and highest percentage of a slider, or null for a row of choices.</summary>
    public (int Min, int Max)? Range { get; private init; }

    /// <summary>A slider's position: the percentage in <see cref="Picked" />.</summary>
    public double Percent => ParsePercent(Picked.Value) ?? 0;

    /// <summary>The choice in use, or empty when the value matches none of them.</summary>
    public State<string> Picked { get; }

    /// <summary>Why the setting does nothing at the moment, or empty.</summary>
    public State<string> Note { get; } = Rx.State("");

    /// <summary>An option over a live value. <see cref="Restore" /> goes back to the value it has now.</summary>
    public static GraphicsOption Create<T>(string id, string label, Func<T> get, Action<T> set,
        params (string Name, T Value)[] choices)
    {
        var initial = get();
        return new GraphicsOption(id, label, Array.ConvertAll(choices, choice => choice.Name),
            () =>
            {
                var value = get();
                foreach (var choice in choices)
                    if (EqualityComparer<T>.Default.Equals(choice.Value, value)) return choice.Name;
                return "";
            },
            name =>
            {
                foreach (var choice in choices)
                    if (choice.Name == name) set(choice.Value);
            },
            () => set(initial));
    }

    /// <summary>A slider over a live fraction. Its choice is a percentage, such as "50%".</summary>
    public static GraphicsOption CreateSlider(string id, string label, Func<float> get, Action<float> set, int min, int max)
    {
        var initial = get();
        return new GraphicsOption(id, label, [], () => FormatPercent(get() * 100.0),
            choice =>
            {
                if (ParsePercent(choice) is { } percent) set((float)(Math.Clamp(percent, min, max) / 100.0));
            },
            () => set(initial)) { Range = (min, max) };
    }

    /// <summary>The choice that puts a slider at <paramref name="percent" />.</summary>
    public static string FormatPercent(double percent) => Math.Round(percent).ToString(CultureInfo.InvariantCulture) + "%";

    private static double? ParsePercent(string choice) =>
        double.TryParse(choice.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) ? percent : null;

    /// <summary>Sets the value to <paramref name="choice" />. A name that isn't one of <see cref="Choices" /> changes nothing.</summary>
    public void Apply(string choice)
    {
        _apply(choice);
        Picked.Value = _current();
    }

    public void Restore()
    {
        _restore();
        Picked.Value = _current();
    }

    public void Refresh() => Picked.Value = _current();
}
