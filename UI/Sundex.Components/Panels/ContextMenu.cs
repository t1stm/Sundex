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
        return menu;
    }

    /// <summary>Opens a dropdown menu anchored directly underneath <paramref name="anchor" />.</summary>
    public static DropdownMenu ShowBelow(UIContext ui, Panel root, UIElement anchor, IReadOnlyList<MenuItemSpec> items)
    {
        var menu = DropdownMenu.Below(anchor);
        Populate(ui, menu, items);
        root.AddChild(menu);
        return menu;
    }

    private static void Populate(UIContext ui, DropdownMenu menu, IReadOnlyList<MenuItemSpec> items)
    {
        menu.Menu.Background = new ColoredPlane { Color = MenuFill };
        menu.Menu.BorderRadius = 6;
        menu.Menu.Padding = 4;
        menu.Menu.Gap = 2;

        foreach (var spec in items)
        {
            if (spec.IsSeparator)
            {
                menu.Menu.AddChild(new Panel(ui)
                {
                    Height = 1,
                    Width = 140,
                    Background = new ColoredPlane { Color = SeparatorFill }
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
            btn.Classes.Add("context-menu-item");
            menu.Menu.AddChild(btn);
        }
    }
}
