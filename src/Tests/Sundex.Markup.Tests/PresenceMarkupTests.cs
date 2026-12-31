using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Reactive;
using Sundex.Testing;
using Xunit;
using static Sundex.Reactive.Rx;

namespace Sundex.Markup.Tests;

public class PresenceMarkupTests
{
    private static void Run(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    [Fact]
    public void IfBranchPlaysEnterAndKeepsExitingBranchAliveUntilFinished()
    {
        using var scope = Scope.Root();
        var context = new TestUIContext();
        var root = new FlexPanel(context) { Width = 200, Height = 200 };
        root.DrawTo(context);

        var open = State(false);
        Panel? built = null;

        scope.Run(() => MarkupRuntime.If(root, () => open.Value ? 0 : -1, false, region =>
        {
            built = new Panel(context)
            {
                Width = 100,
                Height = 40,
                In = PresenceTransition.Parse("fade 120ms linear"),
                Out = PresenceTransition.Parse("fade 120ms linear")
            };
            region.AddChild(built);
        }));

        open.Value = true;
        Frame.Pump();
        Assert.NotNull(built);
        Assert.Equal(0f, built!.EffectiveOpacity, 3);

        Run(160);
        Assert.Equal(1f, built.EffectiveOpacity, 3);

        open.Value = false;
        Frame.Pump();
        Assert.True(built.IsExiting);
        Assert.False(built.IsDisposed);

        Run(60);
        Assert.InRange(built.EffectiveOpacity, 0.1f, 0.9f);
        Assert.False(built.IsDisposed);

        Run(100);
        Assert.True(built.IsDisposed);
    }

    [Fact]
    public void WhatIsNestedInAnExitingBranchLeavesWithIt()
    {
        using var scope = Scope.Root();
        var context = new TestUIContext();
        var root = new FlexPanel(context) { Width = 200, Height = 200 };
        root.DrawTo(context);

        var open = State(true);
        Panel? outer = null, inner = null;
        scope.Run(() => MarkupRuntime.If(root, () => open.Value ? 0 : -1, false, region =>
        {
            outer = new FlexPanel(context) { Width = 100, Height = 40, Out = PresenceTransition.Parse("fade 120ms linear") };
            region.AddChild(outer);
            MarkupRuntime.If(outer, () => 0, false, nested =>
            {
                inner = new Panel(context) { Width = 10, Height = 10 };
                nested.AddChild(inner);
            });
        }));

        open.Value = false;
        Run(40);
        Assert.False(outer!.IsDisposed);
        Assert.False(inner!.IsDisposed);

        Run(120);
        Assert.True(outer.IsDisposed);
        Assert.True(inner.IsDisposed);
    }

    [Fact]
    public void EachRowPlaysEnterAndKeepsRemovedRowUntilExitFinishes()
    {
        using var scope = Scope.Root();
        var context = new TestUIContext();
        var root = new FlexPanel(context) { Width = 200, Height = 200 };
        root.DrawTo(context);

        var list = State<List<string>>(["a", "b"]);
        var panels = new Dictionary<string, Panel>();

        scope.Run(() => MarkupRuntime.Each(root, () => list.Value, x => x, (region, item, _) =>
        {
            var panel = new Panel(context)
            {
                Width = 100,
                Height = 30,
                In = PresenceTransition.Parse("fade 100ms linear"),
                Out = PresenceTransition.Parse("fade 120ms linear")
            };
            panels[item] = panel;
            region.AddChild(panel);
        }, null));

        Run(140);
        Assert.Equal(1f, panels["a"].EffectiveOpacity, 3);
        Assert.Equal(1f, panels["b"].EffectiveOpacity, 3);

        list.Value = ["a"];
        Frame.Pump();

        Assert.False(panels["a"].IsExiting);
        Assert.True(panels["b"].IsExiting);
        Assert.False(panels["b"].IsDisposed);

        Run(160);
        Assert.False(panels["a"].IsDisposed);
        Assert.True(panels["b"].IsDisposed);
    }
}
