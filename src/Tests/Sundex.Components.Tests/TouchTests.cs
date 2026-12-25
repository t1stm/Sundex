using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Inputs;
using Sundex.Components.Panels;
using Sundex.Components.Touch;
using Sundex.Engine.Input;
using Sundex.Reactive;

namespace Sundex.Components.Tests;

public class TouchTests
{
    private readonly TestUIContext _context = new();
    private readonly TouchTracker _fingers = new();

    private void Update(UIElement root)
    {
        _context.UpdateTouches(root, _fingers.Next());
        root.Layout();
    }

    private void Drag(UIElement root, Vector2 from, Vector2 to)
    {
        _fingers.Down(1, from);
        Update(root);
        for (var i = 1; i <= 5; i++)
        {
            _fingers.Move(1, Vector2.Lerp(from, to, i / 5f));
            Update(root);
        }
    }

    [Fact]
    public void ATapShorterThanAnUpdate_StillClicksOnce()
    {
        var clicks = 0;
        var root = new Panel(_context) { Width = 100, Height = 100, OnClick = _ => clicks++ };
        root.Layout();
        _fingers.Down(1, (50, 50));
        _fingers.Up(1);
        for (var i = 0; i < 3; i++) Update(root);
        Assert.Equal(1, clicks);
        Assert.False(root.IsHovered); // A lifted finger leaves nothing hovered.
    }

    [Fact]
    public void DraggingAListScrollsIt_AndPressesNothingInIt()
    {
        var clicks = 0;
        var slider = new Slider(_context) { Width = 100, Height = 100 };
        var list = new FlexPanel(_context)
        {
            Width = 100, Height = 200, Direction = LayoutDirection.Vertical, OverflowY = Overflow.Scroll,
            Children = [slider, .. Enumerable.Range(0, 9).Select(_ => new FlexPanel(_context) { Width = 100, Height = 100, OnClick = _ => clicks++ })]
        };
        list.Layout();
        Drag(list, (50, 150), (50, 90));
        _fingers.Up(1, cancelled: true);
        Update(list);
        Assert.InRange(list.ScrollY, 40, 60);

        list.ScrollY = 0;
        list.Layout();
        Drag(list, (50, 90), (50, 30)); // Starts on the slider.
        Assert.InRange(list.ScrollY, 40, 60);
        Assert.Equal(0, slider.Value);
        _fingers.Up(1);
        Update(list);
        Assert.Equal(0, clicks);

        // Sideways it's the slider's.
        list.ScrollY = 0;
        list.Layout();
        Drag(list, (10, 50), (80, 50));
        Assert.Equal(0, list.ScrollY);
        Assert.InRange(slider.Progress, 0.75f, 0.85f);
    }

    [Fact]
    public void ALongPress_IsARightClick()
    {
        int left = 0, right = 0;
        var root = new Panel(_context) { Width = 100, Height = 100, OnClick = _ => left++, OnRightClick = _ => right++ };
        root.Layout();
        _fingers.Down(1, (50, 50));
        for (var end = Frame.Now + 600; Frame.Now < end; Thread.Sleep(20)) Update(root);
        _fingers.Up(1);
        Update(root);
        Assert.Equal((0, 1), (left, right));
    }

    [Fact]
    public void TheStickTheButtonAndTheCamera_WorkAtOnce()
    {
        var pad = new TouchPad(_context) { Width = 800, Height = 400 };
        var stick = new TouchStick(_context) { Width = 300, Height = 400 };
        var jump = new TouchButton(_context, "Jump") { X = 700, Y = 300, Width = 60, Height = 60 };
        var root = new Panel(_context) { Width = 800, Height = 400, Children = [pad, stick, jump] };
        root.Layout();

        _fingers.Down(1, (100, 300));
        _fingers.Down(2, (500, 100));
        _fingers.Down(3, (720, 320));
        Update(root);
        _fingers.Move(1, (100, 300 - stick.StickRadius));
        _fingers.Move(2, (530, 90));
        Update(root);
        Assert.Equal((0f, 1f), (stick.Value.X, MathF.Round(stick.Value.Y, 3)));
        Assert.False(stick.Pushed);
        Assert.Equal(new Vector2(30, -10), pad.TakeMovement());
        Assert.True(jump.Held);

        _fingers.Move(1, (100, 100));
        _fingers.Up(3);
        Update(root);
        Assert.True(stick.Pushed);
        Assert.False(jump.Held);
        _fingers.CancelAll();
        Update(root);
        Assert.Equal(Vector2.Zero, stick.Value);
        Assert.True(_fingers.Next().IsEmpty);
    }
}
