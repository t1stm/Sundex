using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Components.Scroll;

namespace Sundex.Editor.Graphs;

/// <summary>A row of a <see cref="SearchMenu" />.</summary>
/// <param name="Group">The heading it's under until something is searched for.</param>
/// <param name="Hint">What it is, shown below the list while it's the row that Enter picks.</param>
/// <param name="Words">More to find it by than its label.</param>
/// <param name="Swatch">A dot in this colour before the label, or none.</param>
internal sealed record SearchItem(string Label, Action Pick, string Group = "", string Hint = "", string Words = "", Vector4? Swatch = null);

/// <summary>A menu with a search field: type to narrow it, Up and Down to move, Enter or a click to pick.</summary>
internal static class SearchMenu
{
    // ponytail: rows past this need a search. A level's thousands of objects as rows at once would stall the open.
    private const int MaxRows = 120;

    public static void Show(UIContext ui, Panel root, Vector2 at, string placeholder, IReadOnlyList<SearchItem> items, Action? onClose = null)
    {
        var menu = new DropdownMenu(ui, at.X, at.Y);
        if (onClose is not null)
        {
            var dismiss = menu.OnDismissRequested;
            menu.OnDismissRequested = layer =>
            {
                dismiss?.Invoke(layer);
                onClose();
            };
        }
        var search = new TextInput(ui) { Classes = ["search"], Placeholder = placeholder };
        var rows = new FlexPanel(ui) { Direction = LayoutDirection.Vertical, Classes = ["list-col", "tight"] };
        var scroll = new ScrollView(ui) { Classes = ["search-rows"], Children = [rows] };
        var hint = new Label(ui) { Classes = ["search-hint"] };
        menu.Menu.AddChild(new FlexPanel(ui) { Direction = LayoutDirection.Vertical, Classes = ["search-menu"], Children = [search, scroll, hint] });

        var shown = new List<(SearchItem Item, Button Row)>();
        var current = 0;
        search.OnValueChanged = _ => Fill();
        search.OnKey = HandleKey;
        root.AddChild(menu);
        Fill();
        ui.Focus(search);

        void Fill()
        {
            var text = search.Value.ToString().Trim();
            shown.Clear();
            for (var i = rows.Children.Count - 1; i >= 0; i--) rows.Children[i].Dispose();
            string? group = null;
            foreach (var item in Find(items, text).Take(MaxRows))
            {
                if (text.Length == 0 && item.Group.Length > 0 && item.Group != group)
                    rows.AddChild(new Label(ui, group = item.Group) { Classes = ["search-group"] });
                var label = new Label(ui, item.Label) { Classes = ["btn-small"] };
                var row = new Button(ui, label) { Classes = ["search-row"] };
                row.Direction = LayoutDirection.Horizontal;
                if (item.Swatch is { } color)
                    row.Children = [new Panel(ui) { Classes = ["search-swatch"], Fill = color }, label];
                var index = shown.Count;
                row.OnClick = _ => Pick(index);
                row.OnHoverEnter = _ => Mark(index, reveal: false);
                rows.AddChild(row);
                shown.Add((item, row));
            }
            if (shown.Count == 0) rows.AddChild(new Label(ui, "Nothing found") { Classes = ["hint"] });
            scroll.ScrollY = 0f;
            current = 0;
            Mark(0, reveal: false);
        }

        void Mark(int index, bool reveal)
        {
            if (current < shown.Count) shown[current].Row.SetClass("search-row-on", false);
            current = Math.Clamp(index, 0, Math.Max(0, shown.Count - 1));
            hint.SetTextContents(current < shown.Count ? shown[current].Item.Hint : "");
            if (current >= shown.Count) return;
            shown[current].Row.SetClass("search-row-on", true);
            if (reveal) scroll.ScrollIntoView(shown[current].Row);
        }

        bool HandleKey(KeyboardKeyEventArgs args)
        {
            switch (args.Key)
            {
                case Keys.Escape: menu.Close(); return true;
                case Keys.Down: Mark(current + 1, reveal: true); return true;
                case Keys.Up: Mark(current - 1, reveal: true); return true;
                case Keys.Enter or Keys.KeyPadEnter: Pick(current); return true;
                default: return false;
            }
        }

        void Pick(int index)
        {
            if (index >= shown.Count) return;
            menu.Close();
            shown[index].Item.Pick();
        }
    }

    /// <summary>The items that have every word of the text, those that start with it first.</summary>
    public static IEnumerable<SearchItem> Find(IReadOnlyList<SearchItem> items, string text)
    {
        if (text.Length == 0) return items;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return items
            .Where(i => Array.TrueForAll(words, w => i.Label.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                                                     i.Words.Contains(w, StringComparison.OrdinalIgnoreCase) || i.Group.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(i => i.Label.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 0 : i.Label.Contains(text, StringComparison.OrdinalIgnoreCase) ? 1 : 2);
    }
}
