using Sundex.Render3D;
using Xunit;

namespace Sundex.Engine.Tests;

public class Render3DDynamicScaleTests
{
    // A phone whose frames take their time from the pixels.
    private static float Run(DynamicScale scale, float fullMs, float seconds, float targetMs = 1000f / 60f)
    {
        var frame = 0f;
        for (var time = 0f; time < seconds * 1000f; time += frame)
        {
            frame = fullMs * (0.4f + 0.6f * scale.Scale * scale.Scale);
            scale.Add(frame, targetMs);
        }
        return frame;
    }

    [Fact]
    public void Holds_The_Frame_Rate_And_Settles()
    {
        var scale = new DynamicScale();
        Assert.True(Run(scale, 19f, 3f) <= 17f);
        var settled = scale.Scale;
        Assert.InRange(settled, 0.8f, 0.95f);
        Run(scale, 19f, 20f);
        Assert.Equal(settled, scale.Scale);
    }

    [Fact]
    public void Comes_Back_Up_And_Stays_Within_Its_Range()
    {
        var scale = new DynamicScale();
        Run(scale, 60f, 5f);
        Assert.Equal(0.8f, scale.Scale, 3);
        Run(scale, 8f, 20f);
        Assert.Equal(1f, scale.Scale, 3);
    }

    [Fact]
    public void Ignores_Hitches()
    {
        var scale = new DynamicScale();
        for (var i = 0; i < 100; i++) scale.Add(i % 10 == 0 ? 500f : 14f, 1000f / 60f);
        Assert.Equal(1f, scale.Scale);
    }
}
