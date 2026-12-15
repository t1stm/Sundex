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
