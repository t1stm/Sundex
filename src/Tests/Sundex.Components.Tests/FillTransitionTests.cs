using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Reactive;

namespace Sundex.Components.Tests;

public class FillTransitionTests
{
    private static readonly Vector4 Off = new(0.1f, 0.2f, 0.3f, 1);
    private static readonly Vector4 On = new(0.9f, 0.4f, 0.5f, 1);

    /// <summary>A style binding sets the fill in its effect, and each re-run of the effect ends the scope before it.</summary>
    [Fact]
    public void AFillChangedAgainPartWay_StillReachesItsColour()
    {
        var ctx = new TestUIContext();
        var panel = new Panel(ctx)
        {
            Width = 10, Height = 10, Fill = Off,
            Transition = new Transitions(new Dictionary<string, Transitions.Spec> { ["fill"] = new(300, 0, progress => progress) })
        };
        panel.DrawTo(ctx);
        var on = Rx.State(false);
        var scope = Scope.Root();
        scope.Run(() => Rx.Effect(() => { panel.Fill = on.Value ? On : Off; }));
        Run(20);

        on.Value = true;
        Run(40);
        Assert.False(Shows(Off) || Shows(On));

        on.Value = false;
        Run(450);
        Assert.True(Shows(Off));

        on.Value = true;
        Run(450);
        Assert.True(Shows(On));
        scope.Dispose();
        return;

        bool Shows(Vector4 colour) => (((BoxPlane)panel.Background!).Color - colour).Length < 0.001f;

        // Frames for a while: the transition runs on the real clock.
        static void Run(double milliseconds)
        {
            for (var end = Frame.Now + milliseconds; Frame.Now < end; Thread.Sleep(5)) Frame.Pump();
        }
    }
}
