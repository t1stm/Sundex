using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Components.Scroll;

namespace Sundex.Components.Tests;

/// <summary>A press on a scrollbar anchors where it lands; only the pointer's movement scrolls.</summary>
public class ScrollbarDragTests
{
    private static (TestUIContext Context, FlexPanel View, Panel Content) Scroller(bool vertical, float gutter = 0)
    {
        var context = new TestUIContext();
        var view = new FlexPanel(context)
        {
            Width = 200, Height = 200, ScrollbarWidth = gutter,
            Direction = vertical ? LayoutDirection.Vertical : LayoutDirection.Horizontal,
            OverflowY = vertical ? Overflow.Scroll : Overflow.Visible,
            OverflowX = vertical ? Overflow.Visible : Overflow.Scroll
        };
        var content = new Panel(context) { Width = vertical ? 100 : 1000, Height = vertical ? 1000 : 100, Shrink = 0 };
        view.AddChild(content);
        view.Layout();
        return (context, view, content);
    }

    private static void Press(TestUIContext context, UIElement root, float x, float y) =>
        context.UpdatePointer(root, x, y, true, true, false, Vector2.Zero);

    private static void Drag(TestUIContext context, UIElement root, float x, float y)
    {
        context.UpdatePointer(root, x, y, true, false, false, Vector2.Zero);
        root.Layout();
    }

    [Theory]
    [InlineData(0, 85)] // on the thumb, near its top (it is 40 long, from 80)
    [InlineData(0, 118)] // near its bottom
    [InlineData(0, 10)] // on the track above it
    [InlineData(0, 190)] // and below it
    [InlineData(15, 100)]
    [InlineData(15, 30)]
    public void Vertical(float gutter, float at)
    {
        var (context, view, _) = Scroller(true, gutter);
        view.ScrollY = 400;
        view.Layout();

        Press(context, view, 197, at);
        Assert.Equal(400, view.ScrollY, 2);

        Drag(context, view, 197, at + 8);
        var moved = view.ScrollY - 400;
        Assert.InRange(moved, 1, 100);
        Drag(context, view, 197, at - 8);
        Assert.Equal(400 - moved, view.ScrollY, 2);
        Drag(context, view, 197, at);
        Assert.Equal(400, view.ScrollY, 2);
    }

    [Theory]
    [InlineData(85)]
    [InlineData(10)]
    [InlineData(190)]
    public void Horizontal(float at)
    {
        var (context, view, _) = Scroller(false);
        view.ScrollX = 400;
        view.Layout();

        Press(context, view, at, 197);
        Assert.Equal(400, view.ScrollX, 2);
        Drag(context, view, at + 16, 197);
        Assert.Equal(480, view.ScrollX, 2); // 16 of the thumb's 160 px of travel, over 800
    }

    [Fact]
    public void ContentThatGrowsMidDragDoesNotMoveTheView()
    {
        var (context, view, content) = Scroller(true);
        Press(context, view, 197, 20);
        Drag(context, view, 197, 170);
        var before = view.ScrollY;
        Assert.InRange(before, 700, 800);

        content.Height = 2000;
        view.Layout();
        Drag(context, view, 197, 170);
        Assert.Equal(before, view.ScrollY, 2);
    }

    [Fact]
    public void ScrollBarElement()
    {
        var context = new TestUIContext();
        var parent = new Panel(context) { Width = 100, Height = 500 };
        var bar = new ScrollBar(context, parent);
        parent.Children = [bar];
        parent.Layout();
        bar.SetPercentage(0.5f);
        parent.Layout();

        foreach (var at in new[] { 10f, 245f, 490f })
        {
            Press(context, parent, 96, at);
            Assert.Equal(0.5f, bar.Percentage, 3);
            Drag(context, parent, 96, at + 48);
            Assert.Equal(0.6f, bar.Percentage, 3); // the thumb is 20 long: 480 px of travel
            Drag(context, parent, 96, at);
            context.UpdatePointer(parent, 96, at, false, false, true, Vector2.Zero);
        }
    }
}
