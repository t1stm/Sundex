using System.Diagnostics.CodeAnalysis;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Engine.Renderer.Abstract;

namespace Sundex.Components.Tests;

public class ContentVisibilityTests
{
    private const int RowHeight = 50;

    private sealed class QueueContext : TestUIContext
    {
        [SetsRequiredMembers]
        public QueueContext()
        {
        }

        public bool Has(IRenderable renderable) => LayeredRenderQueue.Any(layer => layer.Contains(renderable));
    }

    /// <summary>A 200x300 scroller over a column of 50 px rows, each with one 20 px mark in it.</summary>
    private static (QueueContext Context, FlexPanel Scroller, List<FlexPanel> Rows) List(int count,
        ContentVisibility visibility = ContentVisibility.Auto)
    {
        var context = new QueueContext();
        var scroller = new FlexPanel(context)
        {
            Width = 200, Height = 300, Direction = LayoutDirection.Vertical, OverflowY = Overflow.Scroll
        };
        var column = new FlexPanel(context) { Direction = LayoutDirection.Vertical, Width = 200, Shrink = 0 };
        var region = new Region(context);
        column.AddChild(region);
        scroller.AddChild(column);
        scroller.Layout();
        scroller.DrawTo(context);

        var rows = new List<FlexPanel>();
        for (var index = 0; index < count; index++) rows.Add(AddRow(context, region, visibility));
        Settle(scroller);
        return (context, scroller, rows);
    }

    private static FlexPanel AddRow(QueueContext context, Region region, ContentVisibility visibility)
    {
        var row = new FlexPanel(context) { ContentVisibility = visibility, Shrink = 0, PaddingTop = 15, PaddingBottom = 15 };
        row.AddChild(new Panel(context) { Width = 20, Height = 20, Background = new ColoredPlane { Color = Vector4.One } });
        region.AddChild(row);
        return row;
    }

    private static void Settle(UIElement root)
    {
        for (var pass = 0; pass < 5 && root.NeedsLayout; pass++) root.Layout();
        Assert.False(root.NeedsLayout);
    }

    private static Panel Mark(FlexPanel row) => (Panel)row.Children[0];

    private static bool Queued(QueueContext context, FlexPanel row) =>
        context.Has(Mark(row).Background!);

    [Fact]
    public void FarRowsKeepTheirPlaceButNotTheirContents()
    {
        var (context, scroller, rows) = List(100);

        Assert.Equal(100 * RowHeight, scroller.ContentHeight);
        Assert.Equal(99 * RowHeight, rows[99].Computed.AbsoluteY);
        Assert.False(rows[0].IsSkipped);
        Assert.True(Queued(context, rows[0]));
        Assert.True(rows[99].IsSkipped);
        Assert.False(Queued(context, rows[99]));
    }

    [Fact]
    public void ScrollingPlacesTheSameAsWithoutSkipping()
    {
        var (context, scroller, rows) = List(100);
        var (_, plain, all) = List(100, ContentVisibility.Visible);

        foreach (var y in new[] { 0f, 40f, 2500f, 4700f, 1000f, 0f })
        {
            scroller.ScrollY = plain.ScrollY = y;
            Settle(scroller);
            Settle(plain);
            for (var index = 0; index < rows.Count; index++)
            {
                Assert.Equal(all[index].Computed.AbsoluteY, rows[index].Computed.AbsoluteY);
                var top = rows[index].Computed.AbsoluteY;
                if (top + RowHeight < 0 || top > 300) continue;
                Assert.False(rows[index].IsSkipped);
                Assert.True(Queued(context, rows[index]));
                Assert.Equal(Mark(all[index]).Computed.AbsoluteY, Mark(rows[index]).Computed.AbsoluteY);
                Assert.Equal(Mark(all[index]).Background!.Position, Mark(rows[index]).Background!.Position);
                Assert.Equal(Mark(all[index]).Background!.ClipRect, Mark(rows[index]).Background!.ClipRect);
            }

            Assert.InRange(rows.Count(row => !row.IsSkipped), 6, 20);
        }
    }

    [Fact]
    public void ASkippedRowThatGrowsMovesTheRest()
    {
        var (_, scroller, rows) = List(100);
        Mark(rows[90]).Height = 120;
        Settle(scroller);
        Assert.Equal(100 * RowHeight + 100, scroller.ContentHeight);
        Assert.Equal(99 * RowHeight + 100, rows[99].Computed.AbsoluteY);

        // Again, now that the first change left it marked.
        Mark(rows[90]).Height = 220;
        Settle(scroller);
        Assert.Equal(100 * RowHeight + 200, scroller.ContentHeight);
    }

    [Fact]
    public void ASkippedRowsOldPlaceTakesNoClicks()
    {
        var (context, scroller, rows) = List(100);
        scroller.ScrollY = 2500;
        Settle(scroller);
        Assert.True(rows[0].IsSkipped);
        Assert.Same(Mark(rows[50]), scroller.HitTest(10, 25));
        Assert.False(Queued(context, rows[0]));
    }

    [Fact]
    public void ShowingAndHidingTheListKeepsFarRowsOut()
    {
        var (context, scroller, rows) = List(100);
        var column = scroller.Children[0];
        column.Visible = false;
        Settle(scroller);
        Assert.False(Queued(context, rows[0]));
        column.Visible = true;
        Settle(scroller);
        Assert.True(Queued(context, rows[0]));
        Assert.False(Queued(context, rows[99]));
    }

    [Fact]
    public void OutsideAScrollerNothingIsSkipped()
    {
        var context = new QueueContext();
        var column = new FlexPanel(context) { Direction = LayoutDirection.Vertical, Width = 200, Height = 100 };
        var region = new Region(context);
        column.AddChild(region);
        column.DrawTo(context);
        var rows = Enumerable.Range(0, 50).Select(_ => AddRow(context, region, ContentVisibility.Auto)).ToList();
        Settle(column);
        Assert.All(rows, row => Assert.False(row.IsSkipped));
        Assert.All(rows, row => Assert.True(Queued(context, row)));
    }
}
