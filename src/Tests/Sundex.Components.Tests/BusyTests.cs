using Sundex.Components.Inputs;
using Sundex.Components.Panels;
using Sundex.Core.Animations;

namespace Sundex.Components.Tests;

public class BusyTests
{
    [Fact]
    public void IdleContextWithRegisteredImageIsNotBusy()
    {
        var context = new TestUIContext();
        var image = new Image(context);
        image.DrawTo(context);

        Assert.False(context.IsBusy);
    }

    [Fact]
    public void RunningKeyframeAnimationMakesContextBusyUntilStopped()
    {
        var context = new TestUIContext();
        var panel = new Panel(context) { Width = 20, Height = 20 };
        var animation = new KeyframedAnimation([new Keyframe { LengthMs = 200 }]);
        panel.AddAnimation(animation);
        panel.DrawTo(context);

        Assert.True(context.IsBusy);

        panel.RemoveAnimation(animation);
        Assert.False(context.IsBusy);
    }

    [Fact]
    public void SlidingSwitchIsBusyOnlyWhileSliding()
    {
        var context = new TestUIContext();
        var toggle = new Switch(context) { Width = 40, Height = 24 };
        toggle.DrawTo(context);
        Assert.False(context.IsBusy);

        toggle.Value = true;
        Assert.True(context.IsBusy);
    }
}
