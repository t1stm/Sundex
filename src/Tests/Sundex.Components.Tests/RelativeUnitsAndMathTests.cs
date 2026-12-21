using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class RelativeUnitsAndMathTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    [Fact]
    public void ClampMinMaxCalcAndViewportUnitsResolveAndUpdateOnResize()
    {
        var sheet = Sheet("""
                          class lyric {
                              font-size = clamp(1.05rem, 2.5vw, 1.45rem);
                          }
                          class title {
                              font-size = clamp(1.35rem, 5vw, 2rem);
                          }
                          class sheet-box {
                              height = 70dvh;
                              max-height = calc(100% - 0.5rem);
                              width = min(100%, 34rem);
                          }
                          """);
        var context = new TestUIContext();
        context.Camera.Width = 1920;
        context.Camera.Height = 1080;

        var root = new FlexPanel(context) { Width = 1920, Height = 1080 };
        var lyric = new Label(context, "Hello") { Classes = ["lyric"] };
        var title = new Label(context, "Song") { Classes = ["title"] };
        var box = new Panel(context) { Classes = ["sheet-box"] };
        root.AddChild(lyric);
        root.AddChild(title);
        root.AddChild(box);
        root.ApplyStyleSheet(sheet);
        root.Layout();

        // At 1920: 2.5vw = 48px -> clamped to 1.45rem = 23.2px; 5vw = 96px -> clamped to 2rem = 32px.
        Assert.Equal(23.2f, lyric.FontSizePx.Value, 2);
        Assert.Equal(32f, title.FontSizePx.Value, 2);
        // 70dvh of 1080 = 756; min(1920, 34*16=544) = 544.
        Assert.Equal(756f, box.Height.Value, 2);
        Assert.Equal(544f, box.Width.Resolve(1920), 2);
        Assert.Equal(1072f, box.MaxHeight.Resolve(1080), 2);

        // Resize viewport to phone 400x800 and refresh media.
        context.Camera.Width = 400;
        context.Camera.Height = 800;
        context.RefreshMedia();

        // At 400: 2.5vw = 10px -> clamped to 1.05rem = 16.8px; 5vw = 20px -> clamped to 1.35rem = 21.6px; 70dvh = 560px.
        Assert.Equal(16.8f, lyric.FontSizePx.Value, 2);
        Assert.Equal(21.6f, title.FontSizePx.Value, 2);
        Assert.Equal(560f, box.Height.Value, 2);
        Assert.Equal(400f, box.Width.Resolve(400), 2);
    }

    [Fact]
    public void ContainerQueryUnitsResolveAgainstNearestContainerAncestor()
    {
        var sheet = Sheet("""
                          class pane {
                              container-type = size;
                          }
                          class list {
                              padding-top = 50cqh;
                              padding-bottom = 50cqh;
                              width = 80cqi;
                          }
                          """);
        var context = new TestUIContext();
        var pane = new FlexPanel(context) { Width = 500, Height = 600, Classes = ["pane"] };
        var list = new FlexPanel(context) { Classes = ["list"] };
        pane.AddChild(list);
        pane.ApplyStyleSheet(sheet);
        pane.Layout();

        Assert.Equal(300f, list.PaddingTop, 2);
        Assert.Equal(300f, list.PaddingBottom, 2);
        Assert.Equal(400f, list.Width.Value, 2);

        pane.Height = 400;
        pane.Width = 300;
        pane.Layout();

        Assert.Equal(200f, list.PaddingTop, 2);
        Assert.Equal(200f, list.PaddingBottom, 2);
        Assert.Equal(240f, list.Width.Value, 2);
    }
}
