using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Labels;
using Sundex.Core.Renderer.Planes;

namespace Sundex.Components.Panels;

/// <summary>One entry in a <see cref="ContextMenu" /> or <see cref="MenuBar" /> dropdown.</summary>
public sealed record MenuItemSpec(
    string Label,
    Action? Action = null,
    string? Shortcut = null,
    bool Enabled = true,
    bool IsSeparator = false)
{
    public static MenuItemSpec Separator { get; } = new("", IsSeparator: true);
}

/// <summary>
///     Builds a styled context menu on top of <see cref="DropdownMenu" />, supporting shortcut key chips,
///     separators, and disabled items.
/// </summary>
public static class ContextMenu
{
    private static readonly Vector4 MenuFill = new(0.11f, 0.13f, 0.18f, 0.97f);
    private static readonly Vector4 SeparatorFill = new(0.24f, 0.28f, 0.36f, 0.9f);
    private static readonly Vector4 TextColor = new(0.92f, 0.94f, 0.98f, 1f);
    private static readonly Vector4 DisabledText = new(0.50f, 0.54f, 0.62f, 1f);

    /// <summary>Opens a context menu at screen coordinates (<paramref name="x" />, <paramref name="y" />).</summary>
    public static DropdownMenu ShowAt(UIContext ui, Panel root, float x, float y, IReadOnlyList<MenuItemSpec> items)
    {
        var menu = new DropdownMenu(ui, x, y);
        Populate(ui, menu, items);
        root.AddChild(menu);
        AlignKeyColumn(menu);
        return menu;
    }

    /// <summary>Opens a dropdown menu anchored directly underneath <paramref name="anchor" />.</summary>
    public static DropdownMenu ShowBelow(UIContext ui, Panel root, UIElement anchor, IReadOnlyList<MenuItemSpec> items)
    {
        var menu = DropdownMenu.Below(anchor);
        Populate(ui, menu, items);
        root.AddChild(menu);
        AlignKeyColumn(menu);
        return menu;
    }

    // Every chip and keyless gap as wide as the widest chip, so the labels after them line up. Run once the menu
    // is styled: a chip's width is its key's text at the sheet's font, plus its padding.
    private static void AlignKeyColumn(DropdownMenu menu)
    {
        float widest = 0;
        foreach (var row in menu.Menu.Children)
            if (row is Button { Children: [FlexPanel chip, ..] } && chip.Classes.Contains("key-chip"))
                widest = MathF.Max(widest, chip.Measure(float.PositiveInfinity, float.PositiveInfinity).width);
        if (widest <= 0) return;

        foreach (var row in menu.Menu.Children)
            if (row is Button { Children: [Panel lead, ..] } && (lead.Classes.Contains("key-chip") || lead.Classes.Contains("key-chip-gap")))
                lead.Width = MathF.Ceiling(widest);
    }

    private static void Populate(UIContext ui, DropdownMenu menu, IReadOnlyList<MenuItemSpec> items)
    {
        menu.Menu.Background = new ColoredPlane { Color = MenuFill };
        menu.Menu.BorderRadius = 6;
        menu.Menu.Padding = 4;
        menu.Menu.Gap = 2;

        // When any row has a key, a keyless row keeps the chip's room (key-chip-gap), so every label lines up.
        var hasKeys = false;
        foreach (var spec in items) hasKeys |= !string.IsNullOrWhiteSpace(spec.Shortcut);

        foreach (var spec in items)
        {
            if (spec.IsSeparator)
            {
                menu.Menu.AddChild(new Panel(ui)
                {
                    Height = 1,
                    Background = new ColoredPlane { Color = SeparatorFill },
                    Classes = ["menu-sep"]
                });
                continue;
            }

            var btn = new DropdownItem(ui, spec.Label)
            {
                Disabled = !spec.Enabled,
                BorderRadius = 4,
                Padding = 4,
                OnClick = _ =>
                {
                    if (!spec.Enabled) return;
                    menu.Close();
                    spec.Action?.Invoke();
                }
            };
            btn.Label.FontSizePx = 12f;
            btn.Label.Color = spec.Enabled ? TextColor : DisabledText;
            if (!string.IsNullOrWhiteSpace(spec.Shortcut))
                KeyChip.Add(btn, spec.Shortcut);
            else if (hasKeys)
                KeyChip.AddGap(btn);
            btn.Classes.Add("context-menu-item");
            menu.Menu.AddChild(btn);
        }
    }
}
