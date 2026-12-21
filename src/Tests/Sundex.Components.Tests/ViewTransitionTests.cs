using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Reactive;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class ViewTransitionTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    private static void Advance(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    [Fact]
    public void StylesheetSetsViewTransitionNameAndIgnoresNone()
    {
        var sheet = Sheet("""
                          class bar { view-transition-name = player; }
                          class quoted { view-transition-name = "track-menu-rows"; }
                          class off { view-transition-name = none; }
                          """);
        var context = new TestUIContext();
        var bar = new Panel(context) { Classes = ["bar"] };
        var quoted = new Panel(context) { Classes = ["quoted"] };
        var off = new Panel(context) { Classes = ["off"] };
        bar.ApplyStyleSheet(sheet);
        quoted.ApplyStyleSheet(sheet);
        off.ApplyStyleSheet(sheet);

        Assert.Equal("player", bar.ViewTransitionName);
        Assert.Equal("track-menu-rows", quoted.ViewTransitionName);
        Assert.Equal("none", off.ViewTransitionName);
    }

    [Fact]
    public void PairedElementsMorphBoxAndCrossfadeUntilComplete()
    {
        var context = new TestUIContext();
        var root = new Panel(context) { Width = 1000, Height = 800 };
        var bar = new Panel(context)
        {
            X = 100, Y = 700, Width = 800, Height = 80,
            Fill = Vector4.One,
            ViewTransitionName = "player"
        };
        root.AddChild(bar);
        root.Layout();
        root.DrawTo(context);

        var completed = false;
        context.StartViewTransition(root, () =>
        {
            root.RemoveChild(bar);
            var full = new Panel(context)
            {
                X = 0, Y = 0, Width = 1000, Height = 800,
                Fill = new Vector4(0.2f, 0.2f, 0.3f, 1),
                ViewTransitionName = "player"
            };
            root.AddChild(full);
        }, new ViewTransitionOptions
        {
            Milliseconds = 160,
            Curve = t => t,
            OnComplete = () => completed = true
        });

        Assert.True(context.IsBusy);
        Assert.False(context.HasActiveViewTransition);

        // First render captures old, runs update, lays out new, and starts animating.
        context.StepViewTransitions();
        Assert.True(context.HasActiveViewTransition);
        Assert.True(context.IsBusy);
        Assert.False(completed);

        var start = Assert.Single(context.ActiveViewTransitionGroups);
        Assert.Equal("player", start.Name);
        Assert.True(start.HasOld);
        Assert.True(start.HasNew);
        Assert.Equal(new Vector4(100, 700, 800, 80), start.OldRect);
        Assert.Equal(new Vector4(0, 0, 1000, 800), start.NewRect);

        Advance(80);
        context.StepViewTransitions();
        var mid = Assert.Single(context.ActiveViewTransitionGroups);
        Assert.InRange(mid.CurrentRect.X, 15, 85);
        Assert.InRange(mid.CurrentRect.Y, 100, 600);
        Assert.InRange(mid.CurrentRect.Z, 830, 970);
        Assert.InRange(mid.CurrentRect.W, 180, 700);
        Assert.InRange(mid.OldOpacity, 0.15f, 0.85f);
        Assert.InRange(mid.NewOpacity, 0.15f, 0.85f);
        Assert.Equal(1f, mid.OldOpacity + mid.NewOpacity, 2);

        Advance(120);
        context.StepViewTransitions();
        Assert.False(context.HasActiveViewTransition);
        Assert.False(context.IsBusy);
        Assert.True(completed);
    }

    [Fact]
    public void GroupOptionsControlVisibilityFitSlidingAndZOrder()
    {
        var context = new TestUIContext();
        var root = new Panel(context) { Width = 600, Height = 400 };
        var shade = new Panel(context) { X = 0, Y = 0, Width = 600, Height = 400, Fill = Vector4.One, ViewTransitionName = "shade" };
        var rows = new Panel(context) { X = 100, Y = 100, Width = 200, Height = 120, Fill = Vector4.One, ViewTransitionName = "rows" };
        var frame = new Panel(context) { X = 100, Y = 100, Width = 200, Height = 120, Fill = Vector4.One, ViewTransitionName = "frame" };
        root.AddChild(rows);
        root.AddChild(frame);
        root.AddChild(shade);
        root.Layout();
        root.DrawTo(context);

        context.StartViewTransition(root, () =>
        {
            rows.Height = 200;
            frame.Height = 200;
            root.AddChild(new Panel(context) { X = 400, Y = 50, Width = 150, Height = 300, Fill = Vector4.One, ViewTransitionName = "only-new" });
            root.RemoveChild(shade);
        }, new ViewTransitionOptions
        {
            Milliseconds = 160,
            Curve = t => t,
            Groups = new Dictionary<string, ViewTransitionGroupOptions>
            {
                ["shade"] = new() { ZIndex = 1 },
                ["frame"] = new() { ZIndex = 2, ShowOld = false, Crossfade = false },
                ["rows"] = new()
                {
                    ZIndex = 3,
                    Clip = true,
                    Fit = ViewTransitionFit.None,
                    Crossfade = false,
                    OldExitSlide = new Vector2(-1, 0),
                    NewEnterSlide = new Vector2(1, 0)
                },
                ["only-new"] = new() { ZIndex = 4 }
            }
        });

        context.StepViewTransitions();
        Advance(80);
        context.StepViewTransitions();

        var groups = context.ActiveViewTransitionGroups;
        Assert.Equal(["shade", "frame", "rows", "only-new"], groups.Select(g => g.Name).ToArray());

        var shadeState = groups[0];
        Assert.True(shadeState.HasOld);
        Assert.False(shadeState.HasNew);
        Assert.InRange(shadeState.OldOpacity, 0.1f, 0.9f);
        Assert.Equal(0f, shadeState.NewOpacity);

        var frameState = groups[1];
        Assert.Equal(0f, frameState.OldOpacity);
        Assert.Equal(1f, frameState.NewOpacity);

        var rowsState = groups[2];
        Assert.True(rowsState.Clip);
        Assert.Equal(ViewTransitionFit.None, rowsState.Fit);
        Assert.Equal(1f, rowsState.OldOpacity);
        Assert.Equal(1f, rowsState.NewOpacity);
        Assert.True(rowsState.OldOffset.X < -20f);
        Assert.True(rowsState.NewOffset.X > 20f);

        var onlyNewState = groups[3];
        Assert.False(onlyNewState.HasOld);
        Assert.True(onlyNewState.HasNew);
        Assert.InRange(onlyNewState.NewOpacity, 0.1f, 0.9f);

        context.CancelViewTransition();
        Assert.False(context.HasActiveViewTransition);
    }

    [Fact]
    public void ReducedMotionSkipsAnimationAndRunsUpdateSynchronously()
    {
        var context = new TestUIContext { ReducedMotion = true };
        var root = new Panel(context) { Width = 400, Height = 300 };
        var box = new Panel(context) { X = 10, Y = 10, Width = 50, Height = 50, Fill = Vector4.One, ViewTransitionName = "box" };
        root.AddChild(box);
        root.Layout();
        root.DrawTo(context);

        var ran = false;
        var completed = false;
        context.StartViewTransition(root, () =>
        {
            ran = true;
            box.Width = 200;
        }, new ViewTransitionOptions
        {
            Milliseconds = 300,
            OnComplete = () => completed = true
        });

        Assert.True(ran);
        Assert.True(completed);
        Assert.False(context.IsBusy);
        Assert.False(context.HasActiveViewTransition);
        Assert.Equal(200f, box.Computed.Width, 1);
    }

    [Fact]
    public void TimeScaleSlowsViewTransitionProgress()
    {
        var context = new TestUIContext();
        var root = new Panel(context) { Width = 400, Height = 300 };
        var box = new Panel(context) { X = 0, Y = 0, Width = 100, Height = 100, Fill = Vector4.One, ViewTransitionName = "box" };
        root.AddChild(box);
        root.Layout();
        root.DrawTo(context);

        var previousScale = Frame.TimeScale;
        Frame.TimeScale = 0.1;
        try
        {
            context.StartViewTransition(root, () => box.Width = 300, new ViewTransitionOptions
            {
                Milliseconds = 100,
                Curve = t => t
            });
            context.StepViewTransitions();

            // 100 real ms at 0.1x scale = ~10 animation ms = ~10% progress.
            Thread.Sleep(100);
            Frame.Pump();
            context.StepViewTransitions();

            Assert.True(context.HasActiveViewTransition);
            var state = Assert.Single(context.ActiveViewTransitionGroups);
            Assert.InRange(state.Progress, 0.02, 0.35);
            context.CancelViewTransition();
        }
        finally
        {
            Frame.TimeScale = previousScale;
        }
    }
}
