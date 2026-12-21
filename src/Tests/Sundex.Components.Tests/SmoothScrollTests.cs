using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Panels;
using Sundex.Components.Scroll;
using Sundex.Reactive;

namespace Sundex.Components.Tests;

public class SmoothScrollTests
{
    /// <summary>A 100x200 column over 1000 px of rows: 800 px of scroll.</summary>
    private static FlexPanel Column(ScrollBehavior behavior)
    {
        var context = new TestUIContext();
        var column = new FlexPanel(context)
        {
            Width = 100, Height = 200, Direction = LayoutDirection.Vertical, OverflowY = Overflow.Scroll,
            ScrollBehavior = behavior
        };
        column.Children = [..Enumerable.Range(0, 10).Select(_ => new FlexPanel(context) { Width = 100, Height = 100 })];
        column.Layout();
        return column;
    }

    private static void Run(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    [Fact]
    public void ANotch_GlidesTo96PixelsOn_InsteadOfJumping()
    {
        var column = Column(ScrollBehavior.Smooth);
        Assert.True(column.HandleScroll(new Vector2(0, -1)));
        Assert.Equal(0, column.ScrollY);
        Assert.Equal(96, column.ScrollTargetY);

        // 96 px is a 12-frame glide: 200 ms, slow at both ends.
        Run(60);
        Assert.InRange(column.ScrollY, 1, 40);
        Run(160);
        Assert.Equal(96, column.ScrollY);
    }

    [Fact]
    public void NotchesPartWay_AddToTheTarget()
    {
        var column = Column(ScrollBehavior.Smooth);
        column.HandleScroll(new Vector2(0, -1));
        Run(30);
        column.HandleScroll(new Vector2(0, -1));
        column.HandleScroll(new Vector2(0, -1));
        Assert.Equal(288, column.ScrollTargetY);
        var during = column.ScrollY;
        Run(10);
        // It keeps moving: the retarget kept the glide's speed instead of starting from rest.
        Assert.True(column.ScrollY > during + 1);
        Run(250);
        Assert.Equal(288, column.ScrollY);
    }

    [Fact]
    public void ATouchpadsFractionalDelta_AppliesAtOnce_AndAutoJumps()
    {
        var smooth = Column(ScrollBehavior.Smooth);
        smooth.HandleScroll(new Vector2(0, -0.25f));
        Assert.Equal(24, smooth.ScrollY);

        var auto = Column(ScrollBehavior.Auto);
        auto.HandleScroll(new Vector2(0, -1));
        Assert.Equal(96, auto.ScrollY);
    }

    [Fact]
    public void SettingScrollY_StopsAGlide_AndTheTargetClampsToTheRange()
    {
        var column = Column(ScrollBehavior.Smooth);
        for (var notch = 0; notch < 20; notch++) column.HandleScroll(new Vector2(0, -1));
        Assert.Equal(800, column.ScrollTargetY);

        column.ScrollY = 10;
        Run(250);
        Assert.Equal(10, column.ScrollY);
    }

    [Fact]
    public void AnUpwardNotch_GlidesUp_InsteadOfJumping()
    {
        var column = Column(ScrollBehavior.Smooth);
        column.ScrollY = 300;

        Assert.True(column.HandleScroll(new Vector2(0, 1)));
        Assert.Equal(300, column.ScrollY);
        Assert.Equal(204, column.ScrollTargetY);

        // 96 px upward is also a 12-frame glide: must not snap straight to 204 on the first tick.
        Run(60);
        Assert.InRange(column.ScrollY, 260, 299);
        Run(160);
        Assert.Equal(204, column.ScrollY);
    }

    [Fact]
    public void CenterOn_GlidesOnTheProgrammaticCurve_WhenAskedTo()
    {
        var column = Column(ScrollBehavior.Auto);
        var fifth = column.Children[5];
        column.CenterOn(fifth, smooth: true);
        Assert.Equal(0, column.ScrollY);
        // 450 px is √450 frames: 354 ms, most of the way in the first third.
        Run(130);
        Assert.InRange(column.ScrollY, 300, 449);
        Run(260);
        Assert.Equal(450, column.ScrollY);
    }
}
