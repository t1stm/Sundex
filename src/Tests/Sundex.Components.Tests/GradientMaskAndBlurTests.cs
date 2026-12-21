using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Reactive;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class GradientMaskAndBlurTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    private static void Advance(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    [Fact]
    public void ParsesLinearAndRadialGradientsOnPanelBackground()
    {
        var sheet = Sheet("""
                          class vertical {
                              background = linear-gradient(to bottom, transparent, #d99b26);
                          }
                          class angled {
                              background = linear-gradient(135deg, #112233 10%, #445566 90%);
                          }
                          class radial {
                              background = radial-gradient(120% 140% at 8% 20%, rgba(255, 200, 100, 0.26), transparent 62%);
                          }
                          """);
        var context = new TestUIContext();

        var v = new Panel(context) { Width = 200, Height = 100, Classes = ["vertical"] };
        v.ApplyStyleSheet(sheet);
        v.Layout();
        Assert.NotNull(v.BackgroundGradient);
        Assert.Equal(GradientKind.Linear, v.BackgroundGradient!.Kind);
        Assert.Equal(180f, v.BackgroundGradient.AngleDegrees, 2);
        var plane = Assert.IsType<GradientPlane>(v.Background);
        Assert.Equal(GradientPlane.Type.Linear, plane.GradientType);
        Assert.Equal(180f, plane.AngleDegrees, 2);
        Assert.Equal(2, plane.GradientColors.Count);
        Assert.Equal(0f, plane.GradientColors[0].W, 3);
        Assert.Equal(1f, plane.GradientColors[1].W, 3);

        var a = new Panel(context) { Width = 200, Height = 100, Classes = ["angled"] };
        a.ApplyStyleSheet(sheet);
        a.Layout();
        Assert.Equal(135f, a.BackgroundGradient!.AngleDegrees, 2);
        var aPlane = Assert.IsType<GradientPlane>(a.Background);
        Assert.Equal(0.1f, aPlane.GradientStops[0], 3);
        Assert.Equal(0.9f, aPlane.GradientStops[1], 3);

        var r = new Panel(context) { Width = 200, Height = 100, Classes = ["radial"] };
        r.ApplyStyleSheet(sheet);
        r.Layout();
        Assert.Equal(GradientKind.Radial, r.BackgroundGradient!.Kind);
        Assert.Equal(new Vector2(0.08f, 0.20f), r.BackgroundGradient.RadialCenter);
        Assert.Equal(new Vector2(1.20f, 1.40f), r.BackgroundGradient.RadialRadii);
        var rPlane = Assert.IsType<GradientPlane>(r.Background);
        Assert.Equal(0.26f, rPlane.GradientColors[0].W, 2);
        Assert.Equal(0.62f, rPlane.GradientStops[1], 3);
    }

    [Fact]
    public void ParsesLyricsFadeAlphaMaskWithRemAndCalcStops()
    {
        var sheet = Sheet("""
                          class lyrics {
                              mask-image = linear-gradient(to bottom, transparent, #000 3rem, #000 calc(100% - 3rem), transparent);
                          }
                          """);
        var context = new TestUIContext();
        var pane = new Panel(context) { Width = 400, Height = 480, Classes = ["lyrics"] };
        pane.ApplyStyleSheet(sheet);
        pane.Layout();

        Assert.NotNull(pane.Mask);
        var resolved = pane.Mask!.Gradient.ResolveStops(400, 480);
        Assert.Equal(4, resolved.Length);
        Assert.Equal(0f, resolved[0].Position, 3);
        Assert.Equal(0f, resolved[0].Color.W, 3);
        // 3rem = 48px / 480px = 0.1
        Assert.Equal(0.1f, resolved[1].Position, 3);
        Assert.Equal(1f, resolved[1].Color.W, 3);
        // calc(100% - 3rem) = 432px / 480px = 0.9
        Assert.Equal(0.9f, resolved[2].Position, 3);
        Assert.Equal(1f, resolved[2].Color.W, 3);
        Assert.Equal(1f, resolved[3].Position, 3);
        Assert.Equal(0f, resolved[3].Color.W, 3);
    }

    [Fact]
    public void PanelBlurParsesFromStylesheetAndTransitions()
    {
        var sheet = Sheet("""
                          class line {
                              blur = 0.5px;
                              transition = { blur = 160ms linear; };
                          }
                          class active {
                              blur = 0px;
                          }
                          """);
        var context = new TestUIContext();
        var line = new Panel(context) { Width = 300, Height = 40, Classes = ["line"] };
        line.ApplyStyleSheet(sheet);
        line.Layout();
        line.DrawTo(context);

        Assert.Equal(0.5f, line.Blur, 3);
        Assert.Equal(0.5f, line.ShownBlur, 3);

        line.SetClass("active", true);
        Assert.Equal(0f, line.Blur, 3);
        Assert.True(line.IsTransitioning("blur"));

        Advance(80);
        Assert.InRange(line.ShownBlur, 0.05f, 0.45f);

        Advance(120);
        Assert.Equal(0f, line.ShownBlur, 3);
    }
}
