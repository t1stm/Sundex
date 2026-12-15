using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Panels;

namespace Sundex.Components.Tests;

public class TooltipTests
{
    [Theory]
    [InlineData(TooltipSide.Above)]
    [InlineData(TooltipSide.Below)]
    [InlineData(TooltipSide.Right)]
    public void Hover_OpensTheBubbleOnItsSide_OverEverything_AndAPressHidesIt(TooltipSide side)
    {
        var ctx = new TestUIContext();
        var tip = new Tooltip(ctx)
        {
            Text = "Place models", DelayMs = 0, Side = side,
            Position = Placement.Absolute, Left = 200, Top = 200, Width = 40, Height = 30
        };
        var root = new FlexPanel(ctx) { Width = 800, Height = 600, Children = [tip] };
        ctx.OverlayHost = root;
        root.DrawTo(ctx);
        root.Layout();

        Point(false, false);
        tip.Update(ctx);

        var bubble = root.Children[^1];
        Assert.NotSame(tip, bubble);
        Assert.True(bubble.Index > ModalLayer.TopLayerIndex);
        // Placed at once: it is drawn before the next layout pass.
        var box = bubble.Computed;
        Assert.True(box.Width > 0 && box.Height > 0);
        Assert.True(side switch
        {
            TooltipSide.Above => box.AbsoluteY + box.Height <= 200,
            TooltipSide.Below => box.AbsoluteY >= 230,
            _ => box.AbsoluteX >= 240
        });

        Point(true, true);
        tip.Update(ctx);
        Assert.Same(tip, Assert.Single(root.Children));

        // Still hidden after the release, until the pointer leaves and comes back.
        Point(false, false);
        tip.DelayMs = 1;
        Thread.Sleep(5);
        tip.Update(ctx);
        Assert.Single(root.Children);
        return;

        void Point(bool down, bool pressed) => ctx.UpdatePointer(root, 220, 215, down, pressed, false, Vector2.Zero, false);
    }
}
