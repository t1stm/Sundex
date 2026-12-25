using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Engine.Input;

/// <summary>What a finger did since the last update.</summary>
public enum TouchPhase : byte
{
    /// <summary>It came down. Every finger has this for one update, and at least one more before it's gone.</summary>
    Began,

    /// <summary>It's still down, moved or not.</summary>
    Held,

    /// <summary>It was lifted.</summary>
    Ended,

    /// <summary>The system took it, such as for a gesture of its own. It counts for nothing.</summary>
    Cancelled
}

/// <summary>One finger on the screen.</summary>
/// <param name="Id">Tells the finger from every other one, earlier ones too.</param>
/// <param name="Position">Position in logical pixels.</param>
/// <param name="Delta">Movement since the last update.</param>
/// <param name="Phase">What it did since the last update.</param>
public readonly record struct TouchPoint(int Id, Vector2 Position, Vector2 Delta, TouchPhase Phase)
{
    /// <summary>Whether the finger left the screen in this update.</summary>
    public bool IsOver => Phase is TouchPhase.Ended or TouchPhase.Cancelled;
}

/// <summary>The fingers on the screen in one update. It's valid until the next one.</summary>
public readonly struct TouchInput(ReadOnlyMemory<TouchPoint> points)
{
    public ReadOnlySpan<TouchPoint> Points => points.Span;
    public bool IsEmpty => points.IsEmpty;
}

/// <summary>
///     Turns a host's touch events into one <see cref="TouchInput" /> an update. The events can come from another
///     thread. The first finger also moves a pointer, so that interfaces made for a mouse work.
/// </summary>
public sealed class TouchTracker
{
    private sealed class Finger
    {
        public int Id, HostId;
        public Vector2 Position, Seen;
        public bool Began, Over, Cancelled;
    }

    private readonly Lock _lock = new();
    private readonly List<Finger> _fingers = [];
    private TouchPoint[] _points = new TouchPoint[10];
    private int _lastId;
    private int? _pointerFinger;
    private Vector2 _pointerPosition = OffScreen;

    /// <summary>Where the pointer is while no finger is down, so that it's over nothing.</summary>
    private static readonly Vector2 OffScreen = new(-1f, -1f);

    /// <summary>The first finger as a mouse pointer with its left button down, as of the last <see cref="Next" />.</summary>
    public PointerInput Pointer { get; private set; } = new(OffScreen, Vector2.Zero, Vector2.Zero, 0, 0, isTouch: true);

    /// <param name="id">Tells the finger from others that are down. The host can use it again for a later one.</param>
    /// <param name="position">Position in logical pixels.</param>
    public void Down(int id, Vector2 position)
    {
        lock (_lock)
        {
            Up(id, true);
            _fingers.Add(new Finger { Id = ++_lastId, HostId = id, Position = position, Seen = position });
        }
    }

    public void Move(int id, Vector2 position)
    {
        lock (_lock)
            if (Find(id) is { } finger) finger.Position = position;
    }

    /// <summary>Lifts a finger, or with <paramref name="cancelled" /> takes it away.</summary>
    public void Up(int id, bool cancelled = false)
    {
        lock (_lock)
            if (Find(id) is { } finger) (finger.Over, finger.Cancelled) = (true, cancelled);
    }

    /// <summary>Takes every finger away, such as when the app leaves the screen.</summary>
    public void CancelAll()
    {
        lock (_lock)
            foreach (var finger in _fingers) (finger.Over, finger.Cancelled) = (true, true);
    }

    private Finger? Find(int id) => _fingers.Find(f => f.HostId == id && !f.Over);

    /// <summary>The fingers since the last call. Call it once an update.</summary>
    public TouchInput Next()
    {
        lock (_lock)
        {
            if (_points.Length < _fingers.Count) _points = new TouchPoint[_fingers.Count * 2];
            var count = 0;
            var pointer = new PointerInput(OffScreen, Vector2.Zero, Vector2.Zero, 0, 0, isTouch: true);
            for (var i = 0; i < _fingers.Count; i++)
            {
                var finger = _fingers[i];
                // A tap shorter than an update still begins in one and ends in the next.
                var phase = !finger.Began ? TouchPhase.Began
                    : !finger.Over ? TouchPhase.Held
                    : finger.Cancelled ? TouchPhase.Cancelled : TouchPhase.Ended;
                var point = _points[count++] = new TouchPoint(finger.Id, finger.Position, finger.Position - finger.Seen, phase);
                finger.Began = true;
                finger.Seen = finger.Position;
                if (_pointerFinger is null && phase == TouchPhase.Began && _fingers.Count == 1) _pointerFinger = finger.Id;
                if (_pointerFinger == finger.Id) pointer = AsPointer(point);
                if (!point.IsOver) continue;
                if (_pointerFinger == finger.Id) _pointerFinger = null;
                _fingers.RemoveAt(i--);
            }

            Pointer = pointer;
            return new TouchInput(_points.AsMemory(0, count));
        }
    }

    /// <summary>The finger as a pointer that holds the left button. A cancelled one lets go off the screen, where it clicks nothing.</summary>
    public static PointerInput AsPointer(in TouchPoint point)
    {
        var left = PointerInput.Bit(MouseButton.Left);
        return new PointerInput(point.Phase == TouchPhase.Cancelled ? OffScreen : point.Position, point.Delta, Vector2.Zero,
            point.IsOver ? 0u : left, point.Phase == TouchPhase.Began ? 0u : left, isTouch: true);
    }
}
