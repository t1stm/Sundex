using static Sundex.Reactive.Rx;

namespace Sundex.Reactive.Tests;

public class RenderOnDemandTests
{
    [Fact]
    public void PostingCallsWakeAndMarksPumpActive()
    {
        var woke = 0;
        var ran = false;
        var previous = Frame.Wake;
        try
        {
            Frame.Wake = () => woke++;
            Frame.Pump();
            Assert.False(Frame.LastPumpActive);

            Frame.Post(() => ran = true);
            Assert.Equal(1, woke);

            Frame.Pump();
            Assert.True(ran);
            Assert.True(Frame.LastPumpActive);

            Frame.Pump();
            Assert.False(Frame.LastPumpActive);
        }
        finally
        {
            Frame.Wake = previous;
        }
    }

    [Fact]
    public void NextDueReportsEarliestActiveTimer()
    {
        using var scope = Scope.Root();
        var start = Frame.Now;
        IDisposable? first = null;
        scope.Run(() =>
        {
            Frame.After(5000, () => { });
            first = Frame.After(1000, () => { });
        });

        Assert.InRange(Frame.NextDue - start, 900, 1500);
        first!.Dispose();
        Assert.InRange(Frame.NextDue - start, 4500, 5500);
    }

    [Fact]
    public void ReactiveFlushMarksPumpActive()
    {
        using var scope = Scope.Root();
        var count = State(0);
        var seen = 0;
        scope.Run(() => Effect(() => seen = count.Value));

        Frame.Pump();
        Assert.False(Frame.LastPumpActive);

        count.Value = 1;
        Frame.Pump();
        Assert.Equal(1, seen);
        Assert.True(Frame.LastPumpActive);

        Frame.Pump();
        Assert.False(Frame.LastPumpActive);
    }
}
