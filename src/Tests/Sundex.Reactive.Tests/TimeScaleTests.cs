namespace Sundex.Reactive.Tests;

public class TimeScaleTests
{
    [Fact]
    public void ATimeScaleSlowsTheAnimationClockButNotTheRealOne()
    {
        try
        {
            Frame.TimeScale = 0.1;
            var animationStart = Frame.AnimationNow;
            var realStart = Frame.Now;
            Thread.Sleep(100);
            var animation = Frame.AnimationNow - animationStart;
            var real = Frame.Now - realStart;

            Assert.InRange(real, 95, 400);
            Assert.InRange(animation, real * 0.05, real * 0.15);
        }
        finally
        {
            Frame.TimeScale = 1;
        }
    }

    [Fact]
    public void ChangingTheScaleNeverMovesTheClockBackwards()
    {
        try
        {
            Frame.TimeScale = 3;
            Thread.Sleep(20);
            var before = Frame.AnimationNow;
            Frame.TimeScale = 0;
            var held = Frame.AnimationNow;
            Thread.Sleep(20);

            Assert.True(held >= before);
            Assert.Equal(held, Frame.AnimationNow, 3);
        }
        finally
        {
            Frame.TimeScale = 1;
        }
    }

    [Fact]
    public void AHeldClockHoldsATween()
    {
        var progress = -1.0;
        try
        {
            using var scope = Scope.Root();
            Frame.TimeScale = 0;
            scope.Run(() => Ease.To(50, value => progress = value, curve: Ease.Linear));
            Thread.Sleep(80);
            Frame.Pump();
            Assert.Equal(0, progress);

            Frame.TimeScale = 1;
            Thread.Sleep(80);
            Frame.Pump();
            Assert.Equal(1, progress);
        }
        finally
        {
            Frame.TimeScale = 1;
        }
    }
}
