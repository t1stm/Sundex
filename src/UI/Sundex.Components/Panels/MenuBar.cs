using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Style.DSL;

namespace Sundex.Components.Panels;

/// <summary>One top-level menu in a <see cref="MenuBar" />.</summary>
public sealed record MenuBarEntry(string Title, Func<IReadOnlyList<MenuItemSpec>> BuildItems);

/// <summary>
///     Horizontal application menu bar (File, Edit, View, …). Clicking a menu button opens a
///     <see cref="ContextMenu" /> popup anchored directly below it on <see cref="MenuHost" />.
/// </summary>
[MarkupTag("menu-bar")]
public sealed class MenuBar : FlexPanel
{
    private readonly List<Button> _buttons = [];

    public MenuBar(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Horizontal;
        VerticalAlign = Align.Center;
        Gap = 2;
    }

    public override string Tag => "menu-bar";

    /// <summary>Root panel that popup menus attach to (defaults to walking up to the top-most <see cref="Panel" />).</summary>
    public Panel? MenuHost { get; set; }

    public IReadOnlyList<MenuBarEntry> Menus
    {
        get;
        set
        {
            field = value;
            Rebuild();
        }
    } = [];

    private void Rebuild()
    {
        foreach (var btn in _buttons)
        {
            RemoveChild(btn);
            btn.Dispose();
        }
        _buttons.Clear();

        foreach (var entry in Menus)
        {
            var label = new Label(Context, entry.Title);
            label.Classes.Add("menu-bar-label");
            var btn = new Button(Context, label);
            btn.Classes.Add("menu-bar-item");
            btn.OnClick = _ =>
            {
                var host = MenuHost ?? FindRootPanel();
                if (host is null) return;
                ContextMenu.ShowBelow(Context, host, btn, entry.BuildItems());
            };
            if (StoredStyleSheet is { } sheet) btn.ApplyStyleSheet(sheet);
            _buttons.Add(btn);
            AddChild(btn);
        }
    }

    private Panel? FindRootPanel()
    {
        Panel? top = null;
        UIElement? cur = this;
        while (cur is not null)
        {
            if (cur is Panel p) top = p;
            cur = cur.Parent;
        }
        return top;
    }

    public override void ApplyStyleSheet(StyleSheet styleSheet)
    {
        base.ApplyStyleSheet(styleSheet);
        foreach (var btn in _buttons) btn.ApplyStyleSheet(styleSheet);
    }
}
