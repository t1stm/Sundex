using OpenTK.Mathematics;
using Sundex.Components.Panels;
using Sundex.Core.Animations;
using Sundex.Core.Renderer.Planes;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class RicherKeyframeTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    [Fact]
    public void TranslateSupportsPxAndPercentOfRenderableSize()
    {
        var sheet = Sheet("""
                          animation slide-in {
                              duration = 200ms;
                              timing-function = linear;
                              keyframes = !keyframes [
                                  0% = { translate = -50% 100%; opacity = 0; },
                                  100% = { translate = 10px 0px; opacity = 1; }
                              ];
                          }
                          """);
        var anim = sheet.ComputedAnimations["slide-in"].CreateInstance();
        var plane = new BoxPlane { Scale = new Vector3(100, 40, 1) };

        anim.TimingStopwatch.Seek(0);
        Assert.Equal(new Vector3(-50, 40, 0), anim.GetTransform_Add(plane));

        anim.TimingStopwatch.Seek(100);
        Assert.Equal(new Vector3(-20, 20, 0), anim.GetTransform_Add(plane));

        anim.TimingStopwatch.Seek(200);
        Assert.Equal(new Vector3(10, 0, 0), anim.GetTransform_Add(plane));
    }

    [Fact]
    public void ScaleOriginPivotsAroundBoxCenter()
    {
        var sheet = Sheet("""
                          animation dip {
                              duration = 200ms;
                              origin = center;
                              timing-function = linear;
                              keyframes = !keyframes [
                                  0% = { scale = 1; },
                                  50% = { scale = 0.5; },
                                  100% = { scale = 1; }
                              ];
                          }
                          """);
        var anim = sheet.ComputedAnimations["dip"].CreateInstance();
        Assert.Equal(new Vector2(0.5f, 0.5f), anim.ScaleOrigin);

        var plane = new BoxPlane
        {
            Position = new Vector3(100, 50, 0),
            Scale = new Vector3(80, 40, 1)
        };

        anim.TimingStopwatch.Seek(100);
        plane.UpdateModel(false, [anim]);

        // Unit quad corners (0,0) and (1,1) scaled 0.5x around center (140, 70) -> (120, 60) and (160, 80).
        var topLeft = Vector4.TransformRow(new Vector4(0, 0, 0, 1), plane.Model);
        var bottomRight = Vector4.TransformRow(new Vector4(1, 1, 0, 1), plane.Model);
        Assert.Equal(120, topLeft.X, 2);
        Assert.Equal(60, topLeft.Y, 2);
        Assert.Equal(160, bottomRight.X, 2);
        Assert.Equal(80, bottomRight.Y, 2);
    }

    [Fact]
    public void DelayHoldsFirstKeyframeUntilElapsed()
    {
        var sheet = Sheet("""
                          animation catch {
                              duration = 200ms;
                              delay = 100ms;
                              timing-function = linear;
                              keyframes = !keyframes [
                                  0% = { scale = 1; },
                                  100% = { scale = 2; }
                              ];
                          }
                          """);
        var anim = sheet.ComputedAnimations["catch"].CreateInstance();
        var plane = new BoxPlane { Scale = new Vector3(20, 20, 1) };

        anim.TimingStopwatch.Seek(50);
        Assert.Equal(new Vector3(1, 1, 1), anim.GetScale_Multiply(plane));

        anim.TimingStopwatch.Seek(200);
        Assert.Equal(new Vector3(1.5f, 1.5f, 1), anim.GetScale_Multiply(plane));

        anim.TimingStopwatch.Seek(300);
        Assert.Equal(new Vector3(2, 2, 1), anim.GetScale_Multiply(plane));
    }

    [Fact]
    public void FillBorderRadiusAndBlurAnimateOnBoxPlane()
    {
        var sheet = Sheet("""
                          animation morph {
                              duration = 200ms;
                              timing-function = cubic-bezier(0.2, 0.7, 0.3, 1);
                              keyframes = !keyframes [
                                  0% = { fill = #000000ff; border-radius = 0px; blur = 0; },
                                  100% = { fill = #ffffffff; border-radius = 20px; blur = 10; }
                              ];
                          }
                          """);
        var anim = sheet.ComputedAnimations["morph"].CreateInstance();
        var plane = new BoxPlane { Scale = new Vector3(100, 40, 1) };

        anim.TimingStopwatch.Seek(100);
        plane.UpdateModel(false, [anim]);

        Assert.InRange(plane.Color.X, 0.5f, 0.99f);
        Assert.InRange(plane.BorderRadius, 10f, 19.9f);
        Assert.InRange(plane.BackgroundBlur.Strength, 5f, 9.9f);

        anim.TimingStopwatch.Seek(200);
        plane.UpdateModel(false, [anim]);
        Assert.Equal(1f, plane.Color.X, 3);
        Assert.Equal(20f, plane.BorderRadius, 2);
        Assert.Equal(10f, plane.BackgroundBlur.Strength, 2);
    }

    [Fact]
    public void ReducedMotionFinishesKeyframeAnimationsImmediatelyOnDraw()
    {
        var context = new TestUIContext { ReducedMotion = true };
        var panel = new Panel(context) { Width = 50, Height = 50, Fill = Vector4.One };
        var anim = new KeyframedAnimation([
            new Keyframe { Opacity = 0, LengthMs = 200 },
            new Keyframe { Opacity = 1, LengthMs = 0 }
        ]);
        panel.AddAnimation(anim);
        panel.DrawTo(context);

        Assert.False(anim.IsActive);
        Assert.Equal(200, anim.TimingStopwatch.ElapsedMilliseconds);
    }
}
