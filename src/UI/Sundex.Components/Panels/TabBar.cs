using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Style.DSL;

namespace Sundex.Components.Panels;

/// <summary>
///     Horizontal or vertical strip of selectable tab buttons. Each tab is a <see cref="Button" /> with class
///     <c>tab</c> (plus <c>active</c> when selected) containing a <c>tab-label</c>.
/// </summary>
[MarkupTag("tab-bar")]
public sealed class TabBar : FlexPanel
{
    private readonly List<(string Value, Button Button, Label Label)> _tabs = [];

    public TabBar(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Horizontal;
        Gap = 2;
    }

    public override string Tag => "tab-bar";

    /// <summary>Tab definitions as (value, label) pairs in display order.</summary>
    public IReadOnlyList<(string Value, string Label)> Tabs
    {
        get;
        set
        {
            field = value;
            Rebuild();
        }
    } = [];

    /// <summary>Currently active tab value.</summary>
    public string ActiveTab
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateSelectionClasses();
            OnTabChanged?.Invoke(this);
        }
    } = "";

    public Action<TabBar>? OnTabChanged { get; set; }

    private void Rebuild()
    {
        foreach (var (_, button, _) in _tabs)
        {
            RemoveChild(button);
            button.Dispose();
        }
        _tabs.Clear();

        foreach (var (value, text) in Tabs)
        {
            var label = new Label(Context, text);
            label.Classes.Add("tab-label");
            var button = new Button(Context, label);
            button.Classes.Add("tab");
            button.OnClick = _ =>
            {
                if (!Disabled) ActiveTab = value;
            };
            if (StoredStyleSheet is { } sheet) button.ApplyStyleSheet(sheet);
            _tabs.Add((value, button, label));
            AddChild(button);
        }

        UpdateSelectionClasses();
    }

    private void UpdateSelectionClasses()
    {
        foreach (var (value, button, label) in _tabs)
        {
            var active = string.Equals(value, ActiveTab, StringComparison.Ordinal);
            button.SetClass("active", active);
            label.SetClass("active", active);
        }
    }

    public override void ApplyStyleSheet(StyleSheet styleSheet)
    {
        base.ApplyStyleSheet(styleSheet);
        foreach (var (_, button, _) in _tabs) button.ApplyStyleSheet(styleSheet);
    }
}
