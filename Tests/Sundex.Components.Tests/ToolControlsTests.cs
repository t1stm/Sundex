using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Inputs;
using Sundex.Components.Panels;

namespace Sundex.Components.Tests;

public sealed class ToolControlsTests
{
    [Fact]
    public void ColorPicker_ConvertsHsvHexAndLinearAndFiresChange()
    {
        var ctx = new TestUIContext();
        var picker = new ColorPicker(ctx) { Width = 220, Height = 180 };
        picker.Layout();

        Vector3? changed = null;
        picker.OnValueChanged = p => changed = p.Value;

        picker.Value = new Vector3(0.8f, 0.25f, 0.1f);
        Assert.NotNull(changed);
        Assert.True((changed!.Value - new Vector3(0.8f, 0.25f, 0.1f)).Length < 1e-3f);

        Assert.True(ColorPicker.TryParseHex("#FF8000", out var srgb));
        Assert.InRange(srgb.X, 0.99f, 1.0f);
        Assert.InRange(srgb.Y, 0.49f, 0.51f);
        Assert.InRange(srgb.Z, 0.0f, 0.01f);
        Assert.Equal("#FF8000", ColorPicker.SrgbToHex(srgb));
    }

    [Fact]
    public void TabBar_SwitchesActiveTabAndClasses()
    {
        var ctx = new TestUIContext();
        var bar = new TabBar(ctx)
        {
            Tabs = [("tools", "Tools"), ("mat", "Material"), ("env", "Env")],
            ActiveTab = "tools"
        };
        var fired = 0;
        bar.OnTabChanged = _ => fired++;

        var buttons = bar.Children.OfType<Sundex.Components.Labels.Button>().ToList();
        Assert.Equal(3, buttons.Count);
        Assert.Contains("active", buttons[0].Classes);

        buttons[2].OnClick!(buttons[2]);
        Assert.Equal("env", bar.ActiveTab);
        Assert.Equal(1, fired);
        Assert.Contains("active", buttons[2].Classes);
        Assert.DoesNotContain("active", buttons[0].Classes);
    }

    [Fact]
    public void SplitPane_ResizesClampsAndCollapsesPanes()
    {
        var ctx = new TestUIContext();
        var split = new SplitPane(ctx)
        {
            Width = 500,
            Height = 300,
            MinFirst = 100,
            MinSecond = 120,
            GutterSize = 6,
            SplitRatio = 0.3f
        };
        var left = new Panel(ctx);
        var right = new Panel(ctx);
        split.AddChild(left);
        split.AddChild(right);
        split.Layout();

        Assert.InRange(left.Computed.Width, 145f, 152f);
        Assert.InRange(right.Computed.Width, 342f, 350f);

        // Dragging past MinFirst / MinSecond clamps cleanly.
        split.DragTo(20f, 100f);
        split.Layout();
        Assert.Equal(100f, left.Computed.Width, 1);

        split.DragTo(490f, 100f);
        split.Layout();
        Assert.Equal(120f, right.Computed.Width, 1);

        // Collapsing hides first pane and gives full width to second.
        split.Collapsed = true;
        split.Layout();
        Assert.False(left.Visible);
        Assert.Equal(500f, right.Computed.Width, 1);
    }

    [Fact]
    public void ToastHost_StacksBoundsAndExpiresNonBlocking()
    {
        var ctx = new TestUIContext();
        var host = new ToastHost(ctx) { MaxVisible = 2 };
        host.Show("Saved level", ToastSeverity.Success, 1.0f);
        host.Show("Warning", ToastSeverity.Warning, 2.0f);
        host.Show("Exported", ToastSeverity.Info, 3.0f);

        // Bounded to MaxVisible = 2 (oldest evicted).
        Assert.Equal(2, host.ActiveCount);
        Assert.Null(host.HitTest(10, 10));

        host.Update(2.1f);
        Assert.Equal(1, host.ActiveCount);

        host.Update(1.0f);
        Assert.Equal(0, host.ActiveCount);
    }

    [Fact]
    public void ContextMenu_AndMenuBar_OpenAndExecuteItems()
    {
        var ctx = new TestUIContext();
        var root = new Panel(ctx) { Width = 640, Height = 480 };
        var bar = new MenuBar(ctx) { MenuHost = root };
        var clicked = 0;
        bar.Menus =
        [
            new MenuBarEntry("File", () =>
            [
                new MenuItemSpec("Save", () => clicked++, Shortcut: "Ctrl+S"),
                MenuItemSpec.Separator,
                new MenuItemSpec("Disabled", () => clicked += 10, Enabled: false)
            ])
        ];
        root.AddChild(bar);
        root.Layout();

        var fileBtn = bar.Children.OfType<Sundex.Components.Labels.Button>().Single();
        fileBtn.OnClick!(fileBtn);
        var popup = root.Children.OfType<DropdownMenu>().Single();
        var items = popup.Menu.Children.OfType<Sundex.Components.Labels.Button>().ToList();
        Assert.Equal(2, items.Count);

        items[0].OnClick!(items[0]);
        Assert.Equal(1, clicked);
        Assert.Empty(root.Children.OfType<DropdownMenu>());
    }

    [Fact]
    public void TreeView_ExpandsSelectsAndNavigatesWithKeyboard()
    {
        var ctx = new TestUIContext();
        var tree = new TreeView(ctx)
        {
            Nodes =
            [
                new TreeNode("root", "Root",
                [
                    new TreeNode("a", "Child A"),
                    new TreeNode("b", "Child B")
                ]),
                new TreeNode("other", "Other")
            ]
        };

        Assert.Equal(2, tree.Children.Count); // collapsed initially
        tree.Select("root");
        Assert.Contains("root", tree.SelectedIds);

        // Right arrow expands root; Down moves to Child A; Enter activates Child A.
        string? activated = null;
        tree.OnNodeActivated = id => activated = id;
        Assert.True(tree.HandleKeyDown(new KeyboardKeyEventArgs(Keys.Right, 0, 0, false)));
        Assert.True(tree.IsExpanded("root"));
        Assert.Equal(4, tree.Children.Count);

        Assert.True(tree.HandleKeyDown(new KeyboardKeyEventArgs(Keys.Down, 0, 0, false)));
        Assert.Equal("a", tree.ActiveId);

        Assert.True(tree.HandleKeyDown(new KeyboardKeyEventArgs(Keys.Enter, 0, 0, false)));
        Assert.Equal("a", activated);
    }
}
