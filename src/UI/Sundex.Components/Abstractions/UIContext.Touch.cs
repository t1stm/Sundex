using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine.Input;
using Sundex.Reactive;

namespace Sundex.Components.Abstractions;

// Fingers: one that isn't on an on-screen control works the interface as a pointer, with scrolling by dragging and
// long presses for right clicks.
public partial class UIContext
{
    /// <summary>How far a finger moves, in logical pixels, before it's a drag and not a tap.</summary>
    private const float TouchSlop = 8f;

    // A press on something that scrolls waits this long, so that starting to scroll doesn't press what's under the finger.
    private const double PressDelayMs = 90;
    private const double LongPressMs = 500;

    // A fling keeps this part of its speed each millisecond.
    private const double FlingKept = 0.997;

    private enum Finger
    {
        Up,

        /// <summary>Down, and it isn't known yet whether it taps or scrolls.</summary>
        Waiting,
        Pressed,
        Scrolling,
        Swiping,

        /// <summary>It did what it was for, and does nothing more until it's lifted.</summary>
        Done
    }

    private readonly Dictionary<int, UIElement> _touchOwners = [];
    private int? _pointerTouch;

    private Finger _finger;
    private UIElement? _fingerRoot, _scrolled, _swiped;
    private Vector2 _fingerStart, _fingerLast, _fingerSpeed;
    private double _fingerDownAt, _fingerMovedAt;
    private bool _pressHandled, _swipesVertically;
    private int _fling;

    /// <summary>
    ///     Routes the fingers on the screen to the tree under <paramref name="root" />, in place of
    ///     <see cref="UIElement.Test" />. A finger that comes down on an element that takes touches
    ///     (<see cref="UIElement.HandleTouch" />) stays with it until it's lifted, so several controls work at once.
    ///     The first of the others is the pointer.
    /// </summary>
    public void UpdateTouches(UIElement root, TouchInput touches)
    {
        var pointer = new PointerInput(new Vector2(-1f, -1f), Vector2.Zero, Vector2.Zero, 0, 0, isTouch: true);
        foreach (var point in touches.Points)
        {
            if (point.Phase == TouchPhase.Began && TakeTouch(root, point)) continue;
            if (_touchOwners.TryGetValue(point.Id, out var owner))
            {
                owner.HandleTouch(point);
                if (point.IsOver) _touchOwners.Remove(point.Id);
                continue;
            }

            if (point.Phase == TouchPhase.Began) _pointerTouch ??= point.Id;
            if (_pointerTouch != point.Id) continue;
            pointer = TouchTracker.AsPointer(point);
            if (point.IsOver) _pointerTouch = null;
        }

        root.Test(pointer, PixelScale);
    }

    private bool TakeTouch(UIElement root, in TouchPoint point)
    {
        for (var element = root.HitTest(point.Position.X, point.Position.Y); element != null; element = element.Parent)
        {
            if (element.Disabled || !element.HandleTouch(point)) continue;
            _touchOwners[point.Id] = element;
            return true;
        }

        return false;
    }

    /// <summary>Routes a finger that works as the pointer.</summary>
    internal void UpdateFinger(UIElement root, PointerInput pointer)
    {
        if (_fingerRoot is not null && !ReferenceEquals(_fingerRoot, root)) return;
        var at = pointer.Position;
        var now = Frame.Now;
        if (pointer.IsButtonPressed(MouseButton.Left))
        {
            _fling++;
            var hit = root.HitTest(at.X, at.Y);
            if (hit is null) return;
            _fingerRoot = root;
            _fingerStart = _fingerLast = at;
            _fingerDownAt = _fingerMovedAt = now;
            _fingerSpeed = Vector2.Zero;
            _scrolled = _swiped = null;
            _finger = Finger.Waiting;
            if (DragTaker(hit, vertical: true) is null && DragTaker(hit, vertical: false) is null || OwnsDrags(hit)) PressFinger(root, at);
            return;
        }

        if (_finger == Finger.Up)
        {
            UpdatePointer(root, at.X, at.Y, false, false, false, Vector2.Zero);
            return;
        }

        if (pointer.IsButtonReleased(MouseButton.Left))
        {
            // Off the screen the system took the finger, and it presses nothing.
            if (_finger == Finger.Waiting && at.X >= 0f) PressFinger(root, _fingerStart);
            if (_finger == Finger.Pressed) UpdatePointer(root, at.X, at.Y, false, false, true, Vector2.Zero);
            if (_finger == Finger.Swiping) _swiped!.Swipe?.Ended?.Invoke(new SwipeEnd(AlongSwipe(_fingerLast), now - _fingerDownAt, at.X < 0f));
            if (_finger == Finger.Scrolling && now - _fingerMovedAt < 60) Fling(_scrolled!, _fingerSpeed);
            _finger = Finger.Up;
            _fingerRoot = null;
            return;
        }

        var moved = at - _fingerStart;
        var isDrag = moved.Length > TouchSlop;
        if (_finger == Finger.Waiting || _finger == Finger.Pressed && !_pressHandled && isDrag)
        {
            var vertical = Math.Abs(moved.Y) >= Math.Abs(moved.X);
            if (isDrag && DragTaker(root.HitTest(_fingerStart.X, _fingerStart.Y), vertical) is { } taker)
            {
                CapturedElement = null;
                PointerDown = false;
                HoverTarget = null;
                ApplyPointerState();
                var swipes = taker.Swipe?.Takes(vertical) == true && !taker.CanPan(vertical);
                _scrolled = swipes ? null : taker;
                _swiped = swipes ? taker : null;
                _finger = swipes ? Finger.Swiping : Finger.Scrolling;
                _swipesVertically = vertical;
                _fingerLast = swipes ? _fingerStart : at;
                _fingerMovedAt = now;
            }
            else if (_finger == Finger.Waiting && (isDrag || now - _fingerDownAt > PressDelayMs))
            {
                PressFinger(root, _fingerStart);
            }
        }

        if (_finger == Finger.Scrolling) ScrollWithFinger(at, now);
        if (_finger == Finger.Swiping && at != _fingerLast)
        {
            _fingerLast = at;
            _swiped!.Swipe?.Dragged?.Invoke(AlongSwipe(at));
        }

        if (_finger != Finger.Pressed) return;
        UpdatePointer(root, at.X, at.Y, true, false, false, Vector2.Zero);
        if (!_pressHandled && !isDrag && now - _fingerDownAt > LongPressMs) LongPress();
    }

    private void PressFinger(UIElement root, Vector2 at)
    {
        _finger = Finger.Pressed;
        UpdatePointer(root, at.X, at.Y, true, true, false, Vector2.Zero);
    }

    private void LongPress()
    {
        for (var element = CapturedElement; element != null; element = element.Parent)
        {
            if (element.OnRightClick is null) continue;
            if (element.Disabled) return;
            CapturedElement = null;
            PointerDown = false;
            ApplyPointerState();
            _finger = Finger.Done;
            element.OnRightClick(element);
            return;
        }
    }

    private Vector2 AlongSwipe(Vector2 at) => _swipesVertically ? new Vector2(0, at.Y - _fingerStart.Y) : new Vector2(at.X - _fingerStart.X, 0);

    // What scrolls or swipes under a finger that drags that way. Null when the press is to have it.
    private static UIElement? DragTaker(UIElement? hit, bool vertical)
    {
        for (var element = hit; element != null; element = element.Parent)
        {
            if (element.TakesFingerDrag(hit!, vertical)) return null;
            if (element.CanPan(vertical) || element.Swipe?.Takes(vertical) == true) return element;
        }

        return null;
    }

    private static bool OwnsDrags(UIElement hit)
    {
        for (var element = hit; element != null; element = element.Parent)
            if (element.TakesFingerDrag(hit, vertical: true) && element.TakesFingerDrag(hit, vertical: false)) return true;
        return false;
    }

    private void ScrollWithFinger(Vector2 at, double now)
    {
        var by = at - _fingerLast;
        if (by == Vector2.Zero) return;
        var elapsed = (float)Math.Max(now - _fingerMovedAt, 1);
        _fingerSpeed = Vector2.Lerp(_fingerSpeed, by / elapsed, 0.4f);
        _fingerLast = at;
        _fingerMovedAt = now;
        _scrolled!.Pan(by);
    }

    private void Fling(UIElement scroller, Vector2 speed)
    {
        if (ReducedMotion || speed.Length < 0.1f) return;
        var fling = ++_fling;
        var last = Frame.Now;
        Frame.Tick(() =>
        {
            if (fling != _fling || scroller.IsDisposed) return false;
            var now = Frame.Now;
            var elapsed = Math.Min(now - last, 100);
            last = now;
            scroller.Pan(speed * (float)elapsed);
            speed *= (float)Math.Pow(FlingKept, elapsed);
            return speed.Length > 0.02f;
        });
    }

    private void ForgetTouches(UIElement subtreeRoot)
    {
        foreach (var (id, owner) in _touchOwners)
            if (IsInSubtree(owner, subtreeRoot)) _touchOwners.Remove(id);
        if (!IsInSubtree(_scrolled ?? _swiped, subtreeRoot)) return;
        _scrolled = _swiped = null;
        if (_finger is Finger.Scrolling or Finger.Swiping) _finger = Finger.Done;
    }
}
