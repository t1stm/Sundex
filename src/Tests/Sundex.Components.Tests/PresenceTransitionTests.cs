using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Reactive;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class PresenceTransitionTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    private static void Run(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    [Fact]
    public void ParsesFadeScaleFlyAndSlideFromStylesheetAndString()
    {
        var sheet = Sheet("""
                          class a {
                              in = fade 150ms ease;
                              out = fly 0 16px 200ms cubic-bezier(0.2, 0.7, 0.3, 1);
                          }
                          class b {
                              in = scale 0.9 180ms ease-out 40ms;
                              out = slide 120ms linear;
                          }
                          """);
        var context = new TestUIContext();
        var a = new Panel(context) { Classes = ["a"] };
        var b = new Panel(context) { Classes = ["b"] };
        a.ApplyStyleSheet(sheet);
        b.ApplyStyleSheet(sheet);

        Assert.Equal(PresenceKind.Fade, a.In!.Value.Kind);
        Assert.Equal(150, a.In.Value.Milliseconds);
        Assert.Equal(PresenceKind.Fly, a.Out!.Value.Kind);
        Assert.Equal(0, a.Out.Value.OffsetX.Value);
        Assert.Equal(16, a.Out.Value.OffsetY.Value);
        Assert.Equal(200, a.Out.Value.Milliseconds);

        Assert.Equal(PresenceKind.Scale, b.In!.Value.Kind);
        Assert.Equal(0.9f, b.In.Value.StartScale, 3);
        Assert.Equal(180, b.In.Value.Milliseconds);
        Assert.Equal(40, b.In.Value.Delay);
        Assert.Equal(PresenceKind.Slide, b.Out!.Value.Kind);
        Assert.Equal(120, b.Out.Value.Milliseconds);

        var fromText = PresenceTransition.Parse("fly 100% 0 220ms linear");
        Assert.Equal(PresenceKind.Fly, fromText.Kind);
        Assert.True(fromText.OffsetX.IsPercentage);
        Assert.Equal(100, fromText.OffsetX.Value);
        Assert.Equal(220, fromText.Milliseconds);
    }

    [Fact]
    public void FlyWithAFullStartOpacityOnlyMoves()
    {
        var context = new TestUIContext();
        var panel = new Panel(context)
        {
            Width = 100, Height = 40,
            In = PresenceTransition.Parse("fly 0 100% 1 160ms linear"),
            Out = PresenceTransition.Parse("fly 0 100% 1 160ms linear")
        };
        panel.Layout();
        panel.DrawTo(context);

        panel.PlayEnter();
        Assert.Equal(40f, panel.ShownTranslateY, 2);
        Assert.Equal(1f, panel.EffectiveOpacity, 3);
        Run(400);
        Assert.Equal(0f, panel.ShownTranslateY, 2);

        Assert.True(panel.PlayExit(() => { }));
        Run(80);
        Assert.InRange(panel.ShownTranslateY, 3f, 37f);
        Assert.Equal(1f, panel.EffectiveOpacity, 3);
    }

    [Fact]
    public void FlyEnterAndExitAnimateWithoutFightingPropertyTransitions()
    {
        var context = new TestUIContext();
        var panel = new Panel(context)
        {
            Width = 100,
            Height = 40,
            Fill = Vector4.One,
            In = PresenceTransition.Parse("fly 0 20px 160ms linear"),
            Out = PresenceTransition.Parse("fade 160ms linear")
        };
        panel.Layout();
        panel.DrawTo(context);

        panel.PlayEnter();
        Assert.Equal(0f, panel.EffectiveOpacity, 3);
        Assert.Equal(20f, panel.ShownTranslateY, 2);

        Run(80);
        Assert.InRange(panel.EffectiveOpacity, 0.2f, 0.85f);
        Assert.InRange(panel.ShownTranslateY, 3f, 17f);

        Run(120);
        Assert.Equal(1f, panel.EffectiveOpacity, 3);
        Assert.Equal(0f, panel.ShownTranslateY, 2);

        var done = false;
        Assert.True(panel.PlayExit(() => done = true));
        Assert.True(panel.IsExiting);
        Assert.Equal(PointerEvents.None, panel.PointerEvents);
        Assert.False(done);

        Run(80);
        Assert.InRange(panel.EffectiveOpacity, 0.15f, 0.85f);
        Assert.False(done);

        Run(120);
        Assert.True(done);
        Assert.Equal(0f, panel.EffectiveOpacity, 3);
    }

    [Fact]
    public void RegionLeaveKeepsExitingChildDrawnAndInertUntilDone()
    {
        var context = new TestUIContext();
        var root = new FlexPanel(context) { Width = 200, Height = 200 };
        var region = new Region(context);
        root.AddChild(region);

        var clicked = false;
        var child = new Panel(context)
        {
            Width = 100,
            Height = 40,
            Fill = Vector4.One,
            Out = PresenceTransition.Parse("scale 0.8 140ms linear"),
            OnClick = _ => clicked = true
        };
        region.AddChild(child);
        root.Layout();
        root.DrawTo(context);

        var allDone = false;
        region.Leave(() => allDone = true);

        Assert.False(allDone);
        Assert.False(child.IsDisposed);
        Assert.True(child.Drawn);
        Assert.True(child.IsExiting);

        // Inert while exiting: pointer events cannot hit or click it.
        Assert.Null(region.HitTest(50, 20));
        context.UpdatePointer(root, 50, 20, true, true, false, Vector2.Zero);
        context.UpdatePointer(root, 50, 20, false, false, true, Vector2.Zero);
        Assert.False(clicked);

        Run(70);
        Assert.InRange(child.ShownScaleX, 0.82f, 0.98f);

        Run(120);
        Assert.True(allDone);
        Assert.True(child.IsDisposed);
    }

    [Fact]
    public void ReducedMotionSkipsEnterAndExitTransitionsImmediately()
    {
        var context = new TestUIContext { ReducedMotion = true };
        var region = new Region(context);
        var child = new Panel(context)
        {
            Width = 100,
            Height = 40,
            In = PresenceTransition.Parse("fade 200ms linear"),
            Out = PresenceTransition.Parse("fade 200ms linear")
        };
        region.AddChild(child);
        region.DrawTo(context);

        child.PlayEnter();
        Assert.Equal(1f, child.EffectiveOpacity, 3);

        var done = false;
        region.Leave(() => done = true);
        Assert.True(done);
        Assert.True(child.IsDisposed);
    }
}
