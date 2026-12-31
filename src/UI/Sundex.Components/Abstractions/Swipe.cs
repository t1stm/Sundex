using OpenTK.Mathematics;

namespace Sundex.Components.Abstractions;

/// <summary>
///     What an element does with a finger that drags across it (<see cref="UIElement.Swipe" />). A drag keeps to the
///     axis that it sets off on, and goes to the nearest element from the finger up that takes that axis, whether to
///     swipe or to scroll. It presses nothing. A mouse never swipes.
/// </summary>
public sealed class Swipe
{
    /// <summary>Takes drags to the left and the right.</summary>
    public bool Horizontal { get; init; }

    /// <summary>Takes drags up and down.</summary>
    public bool Vertical { get; init; }

    /// <summary>The finger is this far from where it came down, in logical pixels. The other axis is 0.</summary>
    public Action<Vector2>? Dragged { get; init; }

    /// <summary>The finger was lifted that far away.</summary>
    public Action<SwipeEnd>? Ended { get; init; }

    internal bool Takes(bool vertical) => vertical ? Vertical : Horizontal;
}

/// <summary>How a swipe ended.</summary>
/// <param name="Offset">From where the finger came down, in logical pixels. The other axis is 0.</param>
/// <param name="Milliseconds">Since the finger came down.</param>
/// <param name="Cancelled">The system took the finger, such as for its own gesture.</param>
public readonly record struct SwipeEnd(Vector2 Offset, double Milliseconds, bool Cancelled);
