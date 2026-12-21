using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Reactive;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class TransformTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    private static void Run(double milliseconds)
    {
        for (var end = Frame.AnimationNow + milliseconds; Frame.AnimationNow < end; Thread.Sleep(5)) Frame.Pump();
        Frame.Pump();
    }

    private static Vector2 Map(Matrix4 m, float x, float y) =>
        new(x * m.M11 + y * m.M21 + m.M41, x * m.M12 + y * m.M22 + m.M42);

    [Fact]
    public void ScaleAroundCenterExpandsVisualBoundsAndHitAreaWithoutChangingLayout()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { X = 100, Y = 100, Width = 100, Height = 50, Fill = Vector4.One };
        panel.Layout();
        panel.DrawTo(context);

        var before = (panel.Computed.AbsoluteX, panel.Computed.AbsoluteY, panel.Computed.Width, panel.Computed.Height);
        panel.Scale = 2f;

        Assert.False(panel.NeedsLayout);
        Assert.Equal(before, (panel.Computed.AbsoluteX, panel.Computed.AbsoluteY, panel.Computed.Width, panel.Computed.Height));
        Assert.NotNull(panel.EffectiveTransform);
        Assert.Equal(panel.EffectiveTransform, panel.Background!.RenderTransform);

        // Box [100..200, 100..150] scaled 2x around center (150, 125) covers [50..250, 75..175].
        Assert.True(panel.ContainsPoint(60, 125));
        Assert.True(panel.ContainsPoint(240, 125));
        Assert.False(panel.ContainsPoint(40, 125));
        Assert.Equal(panel, panel.HitTest(240, 125));
    }

    [Fact]
    public void TransformOriginLeftTopAnchorsTopLeftCorner()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { X = 40, Y = 20, Width = 100, Height = 50, Fill = Vector4.One };
        panel.ApplyStyleSheet(Sheet("""
                                    component panel {
                                        transform-origin = left top;
                                        scale = 2;
                                    }
                                    """));
        panel.Layout();

        var m = panel.EffectiveTransform!.Value;
        var topLeft = Map(m, 40, 20);
        var bottomRight = Map(m, 140, 70);
        Assert.Equal(40, topLeft.X, 3);
        Assert.Equal(20, topLeft.Y, 3);
        Assert.Equal(240, bottomRight.X, 3);
        Assert.Equal(120, bottomRight.Y, 3);

        Assert.False(panel.ContainsPoint(30, 30));
        Assert.True(panel.ContainsPoint(230, 110));
    }

    [Fact]
    public void RotateTransformsHitTestingAndSubtreeRenderables()
    {
        var context = new TestUIContext();
        var root = new Panel(context) { X = 100, Y = 100, Width = 200, Height = 40, Fill = Vector4.One };
        var label = new Label(context, "Hello") { X = 10, Y = 10 };
        root.AddChild(label);
        root.ApplyStyleSheet(Sheet("component panel { rotate = 90deg; }"));
        root.Layout();
        root.DrawTo(context);

        Assert.NotNull(root.EffectiveTransform);
        Assert.Equal(root.EffectiveTransform, label.EffectiveTransform);

        // 200x40 box centered at (200, 120), rotated 90 degrees -> visual bounds [180..220, 20..220].
        Assert.True(root.ContainsPoint(200, 30));
        Assert.True(root.ContainsPoint(200, 210));
        Assert.False(root.ContainsPoint(110, 120));
    }

    [Fact]
    public void ZeroScaleRejectsHitsCleanly()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { X = 10, Y = 10, Width = 100, Height = 100, Scale = 0f };
        panel.Layout();

        Assert.False(panel.ContainsPoint(50, 50));
        Assert.Null(panel.HitTest(50, 50));
    }

    [Fact]
    public void ScaleAndRotateTransitionSmoothly()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Classes = ["pill"], Width = 100, Height = 40, Fill = Vector4.One };
        panel.ApplyStyleSheet(Sheet("""
                                    class pill {
                                        transition = { scale = 200ms linear; rotate = 200ms linear; }
                                        state[hovered] = { scale = 1.2; rotate = 90deg; }
                                    }
                                    """));
        panel.Layout();
        panel.DrawTo(context);

        context.UpdatePointer(panel, 50, 20, false, false, false, Vector2.Zero);
        Assert.Equal(1.2f, panel.Scale, 3);
        Assert.Equal(90f, panel.Rotate, 3);
        Assert.Equal(1f, panel.ShownScaleX, 3);

        Run(100);
        Assert.InRange(panel.ShownScaleX, 1.03f, 1.17f);
        Assert.InRange(panel.ShownRotate, 15f, 75f);

        Run(150);
        Assert.Equal(1.2f, panel.ShownScaleX, 3);
        Assert.Equal(90f, panel.ShownRotate, 3);
    }

    [Fact]
    public void AngleUnitsConvertToDegrees()
    {
        var context = new TestUIContext();
        var a = new Panel(context) { Classes = ["a"] };
        var b = new Panel(context) { Classes = ["b"] };
        var sheet = Sheet("""
                          class a { rotate = 0.5turn; }
                          class b { rotate = 3.14159265rad; }
                          """);
        a.ApplyStyleSheet(sheet);
        b.ApplyStyleSheet(sheet);

        Assert.Equal(180f, a.Rotate, 2);
        Assert.Equal(180f, b.Rotate, 2);
    }
}
