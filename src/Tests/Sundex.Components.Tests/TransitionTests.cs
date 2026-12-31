using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Reactive;
using Sundex.Style.DSL;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Components.Tests;

public class TransitionTests
{
    private static readonly Vector4 Dark = new ColorValue("#000000").Vector;
    private static readonly Vector4 Light = new ColorValue("#ffffff").Vector;

    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    private static Transitions All(double milliseconds) =>
        new(new Dictionary<string, Transitions.Spec> { ["all"] = new(milliseconds, 0, progress => progress) });

    /// <summary>Frames until <paramref name="milliseconds" /> of the animation clock have passed.</summary>
    private static void Run(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    private sealed class ShownLabel(TestUIContext context) : Label(context, "x")
    {
        public Vector4 ShownColor => TextSlice!.Color;
    }

    private static Vector4 Box(Panel panel) => ((BoxPlane)panel.Background!).Color;

    [Fact]
    public void CssCurveNames_AreCssCurves_NotTheSteppingFunctionsOfTheSameName()
    {
        var ease = Transitions.Curve(new StringValue("ease"));
        var easeIn = Transitions.Curve(new StringValue("ease-in"));
        var bezier = Transitions.Curve(new FunctionValue("cubic-bezier",
            [new NumberValue(0.42f, ""), new NumberValue(0, ""), new NumberValue(1, ""), new NumberValue(1, "")]));

        Assert.Equal(Ease.Bezier(0.25, 0.1, 0.25, 1)(0.3), ease(0.3), 4);
        Assert.Equal(bezier(0.3), easeIn(0.3), 4);
        Assert.Equal(0.5, Transitions.Curve(new StringValue("linear"))(0.5), 6);
        Assert.Equal(1, Transitions.Curve(new StringValue("quad-out"))(1), 6);
    }

    [Fact]
    public void ABlock_GivesEachPropertyItsOwnDurationCurveAndDelay()
    {
        var sheet = StyleParser.Parse("class a { transition = { fill = 0.15s linear; opacity = 200ms ease-out 50ms; all = 90ms; } }");
        var transitions = Transitions.Parse(sheet.Classes["a"]["transition"]);

        Assert.Equal(150, transitions.For("fill")!.Value.Milliseconds, 3);
        Assert.Equal(200, transitions.For("opacity")!.Value.Milliseconds);
        Assert.Equal(50, transitions.For("opacity")!.Value.Delay);
        Assert.Equal(90, transitions.For("font-color")!.Value.Milliseconds);
        Assert.Null(Transitions.Parse(StyleParser.Parse("class b { transition = { fill = 10ms; } }").Classes["b"]["transition"])
            .For("opacity"));
    }

    [Fact]
    public void AHoverFromTheSheet_EasesTheFill_AndLeavingTurnsItAroundFromWhereItGot()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Classes = ["row"], Width = 100, Height = 20 };
        panel.ApplyStyleSheet(Sheet("""
                                    class row {
                                        fill = #000000;
                                        transition = { fill = 200ms linear; }
                                        state[hovered] = { fill = #ffffff; }
                                    }
                                    """));
        panel.DrawTo(context);
        Assert.Equal(Dark, Box(panel));

        context.UpdatePointer(panel, 50, 10, false, false, false, Vector2.Zero);
        Assert.Equal(Light, panel.Fill);
        Assert.Equal(Dark, Box(panel));
        Run(100);
        var partWay = Box(panel).X;
        Assert.InRange(partWay, 0.2f, 0.8f);

        context.UpdatePointer(panel, 500, 500, false, false, false, Vector2.Zero);
        Run(20);
        Assert.InRange(Box(panel).X, 0.01f, partWay);
        Run(250);
        Assert.Equal(Dark, Box(panel));
    }

    [Fact]
    public void OpacityTranslateAndFontColour_Ease_WhileTheirGettersReturnTheTarget()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Width = 10, Height = 10, Transition = All(200) };
        var label = new Label(context, "x") { Color = Dark, Transition = All(200) };
        panel.AddChild(label);
        panel.DrawTo(context);

        panel.Opacity = 0;
        panel.TranslateY = 40;
        label.Color = Light;
        Assert.Equal(0, panel.Opacity);
        Assert.Equal(40, panel.TranslateY);
        Run(100);

        Assert.InRange(panel.EffectiveOpacity, 0.2f, 0.8f);
        Assert.InRange(label.EffectiveOpacity, 0.2f, 0.8f);
        Assert.InRange(panel.ShownTranslateY, 8, 32);
        Run(150);
        Assert.Equal(0, panel.EffectiveOpacity);
        Assert.Equal(40, panel.ShownTranslateY);
        Assert.False(label.IsTransitioning("font-color"));
    }

    [Fact]
    public void ATextFillThatEnds_EasesBackToTheFontColour_AlsoWhenTheSheetSetsThatAgain()
    {
        var context = new TestUIContext();
        var label = new ShownLabel(context) { Color = Dark, TextFillColor = Light, Transition = All(200) };
        label.DrawTo(context);

        label.TextFillProgress = 1;
        label.TextFillProgress = null;
        label.Color = Dark;
        Run(100);
        Assert.InRange(label.ShownColor.X, 0.2f, 0.8f);
        Run(150);
        Assert.Equal(Dark, label.ShownColor);

        // Nothing was filled, so there is nothing to ease from.
        label.TextFillProgress = 0;
        label.TextFillProgress = null;
        Assert.False(label.IsTransitioning("font-color"));

        context.ReducedMotion = true;
        label.TextFillProgress = 1;
        label.TextFillProgress = null;
        Assert.Equal(Dark, label.ShownColor);
    }

    [Fact]
    public void BeforeTheFirstDraw_AndWithReducedMotion_ChangesShowAtOnce()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Width = 10, Height = 10, Fill = Dark, Transition = All(200) };
        panel.Fill = Light;
        Assert.Equal(Light, Box(panel));

        panel.DrawTo(context);
        context.ReducedMotion = true;
        panel.Fill = Dark;
        Assert.Equal(Dark, Box(panel));
        Assert.False(panel.IsTransitioning("fill"));
    }

    [Fact]
    public void AReducedMotionBlock_AppliesWhileTheFlagIsOn()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Classes = ["rain"], Width = 10, Height = 10 };
        panel.ApplyStyleSheet(Sheet("class rain { opacity = 1; media[reduced-motion] = { opacity = 0.35; }; }"));
        Assert.Equal(1, panel.Opacity);

        context.ReducedMotion = true;
        Assert.Equal(0.35f, panel.Opacity, 3);
        context.ReducedMotion = false;
        Assert.Equal(1, panel.Opacity);
    }

    [Fact]
    public void PointerBlocks_FollowThePointer_AndAFingerHoversNothing()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Classes = ["dots"], Width = 10, Height = 10, OnClick = _ => { } };
        panel.ApplyStyleSheet(Sheet("""
            class dots {
                opacity = 1;
                state[hovered] = { opacity = 0.5; };
                media[pointer-fine] = { opacity = 0; };
                media[pointer-coarse, min-width = 1px] = { opacity = 0.35; };
            }
            """));
        Assert.Equal(0, panel.Opacity);

        context.CoarsePointer = true;
        Assert.Equal(0.35f, panel.Opacity, 3);
        panel.DrawTo(context);
        panel.Layout();
        context.UpdatePointer(panel, 5, 5, true, true, false, default);
        Assert.True(panel.IsPressed);
        Assert.False(panel.IsHovered);
    }

    [Fact]
    public void AHeldClock_HoldsATransition()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Width = 10, Height = 10, Fill = Dark, Transition = All(100) };
        panel.DrawTo(context);
        try
        {
            Frame.TimeScale = 0;
            panel.Fill = Light;
            Thread.Sleep(150);
            Frame.Pump();
            Assert.Equal(Dark, Box(panel));
        }
        finally
        {
            Frame.TimeScale = 1;
        }

        Run(150);
        Assert.Equal(Light, Box(panel));
    }
}
