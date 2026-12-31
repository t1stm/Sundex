using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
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
    public void ADragGoesToTheNearestThatTakesItsWay()
    {
        var clicks = 0;
        var dragged = Vector2.Zero;
        SwipeEnd? ended = null;
        var slider = new Slider(_context) { Width = 100, Height = 50 };
        var row = new FlexPanel(_context)
        {
            Width = 100, Height = 100, OnClick = _ => clicks++, Direction = LayoutDirection.Vertical, Children = [slider],
            Swipe = new Swipe { Horizontal = true, Dragged = by => dragged = by, Ended = end => ended = end }
        };
        var list = new FlexPanel(_context)
        {
            Width = 100, Height = 150, Direction = LayoutDirection.Vertical, OverflowY = Overflow.Scroll,
            Children = [row, new FlexPanel(_context) { Width = 100, Height = 400 }]
        };
        list.Layout();

        Drag(list, (80, 75), (30, 80));
        Assert.Equal(new Vector2(-50, 0), dragged);
        Assert.Null(ended);
        _fingers.Up(1);
        Update(list);
        Assert.Equal((new Vector2(-50, 0), false), (ended!.Value.Offset, ended.Value.Cancelled));

        dragged = Vector2.Zero;
        Drag(list, (50, 75), (55, 25));
        Assert.InRange(list.ScrollY, 30, 50);
        _fingers.Up(1, cancelled: true);
        Update(list);
        Assert.Equal(0, clicks);

        list.ScrollY = 0;
        list.Layout();
        Drag(list, (10, 25), (80, 25)); // On the slider.
        _fingers.Up(1);
        Update(list);
        Assert.InRange(slider.Progress, 0.75f, 0.85f);
        Assert.Equal(Vector2.Zero, dragged);
    }

    [Fact]
    public void AFingerLiftsARowByItsGrip_AndScrollsByTheRest()
    {
        (int, int)? moved = null;
        var steps = 0;
        _context.CoarsePointer = true;
        var list = new ReorderList(_context)
        {
            Width = 100, Height = 150, OverflowY = Overflow.Scroll, Grip = "grip", OnMove = (from, to) => moved = (from, to), OnStep = () => steps++,
            Children = [.. Enumerable.Range(0, 9).Select(_ => new FlexPanel(_context)
            {
                Width = 100, Height = 50, Children = [new Panel(_context) { Classes = ["grip"], Width = 20, Height = 50 }, new Panel(_context) { Width = 80, Height = 50 }]
            })]
        };
        list.Layout();
        Drag(list, (60, 100), (60, 60));
        _fingers.Up(1, cancelled: true);
        Update(list);
        Assert.InRange(list.ScrollY, 20, 40);
        Assert.Null(moved);

        list.ScrollY = 0;
        list.Layout();
        Drag(list, (10, 10), (10, 80));
        _fingers.Up(1);
        Update(list);
        Assert.Equal(((0, 1), 2), (moved!.Value, steps));
        Assert.Equal(0, list.ScrollY);
    }

    [Fact]
    public void ATapLeavesNoFocusToShow_ExceptOnText()
    {
        _context.CoarsePointer = true;
        var (button, field) = (new Button(_context) { Width = 100, Height = 50 }, new TextInput(_context) { Width = 100, Height = 50 });
        var root = new FlexPanel(_context) { Width = 100, Height = 100, Direction = LayoutDirection.Vertical, Children = [button, field] };
        root.Layout();
        _fingers.Down(1, (50, 25));
        Update(root);
        _fingers.Up(1);
        Update(root);
        Assert.Equal((true, false), (button.IsFocused, button.IsFocusVisible));
        _context.Focus(field);
        _context.Focus(button);
        Assert.False(button.IsFocusVisible);
        _context.MoveFocus(root, false);
        _context.MoveFocus(root, true);
        Assert.Equal((true, true), (button.IsFocused, button.IsFocusVisible));
        _fingers.Down(1, (50, 75));
        Update(root);
        _fingers.Up(1);
        Update(root);
        Assert.True(field.IsFocusVisible);
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(0, -0.8f)]
    [InlineData(25, -0.4f)]
    [InlineData(500, 0.8f)]
    public void OnlyTheEdgesScrollUnderACarriedRow(float y, float speed) => Assert.Equal(speed, ReorderList.SpeedAt(y, 0, 200), 3);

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
