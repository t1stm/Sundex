using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Common.Input;

namespace Sundex.Engine;

/// <summary>
///     The window or page a <see cref="GameRuntime" /> draws into: the desktop <see cref="Game" />, or a
///     browser host. Scenes reach it through <see cref="GameRuntime.Host" />.
/// </summary>
public interface IGameHost
{
    /// <summary>The drawing area's size in logical pixels.</summary>
    Vector2i ClientSize { get; }

    /// <summary>The drawing area's size in physical pixels.</summary>
    Vector2i FramebufferSize { get; }

    /// <summary>
    ///     Whether the pointer is over the drawing area. The last pointer position stays wherever
    ///     it was last seen inside, so UI that reacts to where the pointer is can't tell a pointer
    ///     resting at an edge from one that left across it without this.
    /// </summary>
    bool IsCursorInWindow { get; }

    /// <summary>
    ///     Whether the pointer is hidden and held by the window, as a first-person camera wants. The
    ///     pointer then reports movement without being stopped at the window's edges.
    /// </summary>
    bool CursorCaptured { get; set; }

    /// <summary>Whether frames wait for the display.</summary>
    VSyncMode VSync { get; set; }

    /// <summary>The most frames to draw in a second, or 0 for as many as <see cref="VSync" /> lets through.</summary>
    int FrameRateLimit
    {
        get => 0;
        set { }
    }

    /// <summary>The graphics drivers that the player can choose from, the system's first. Empty when there's no choice.</summary>
    IReadOnlyList<string> GraphicsDrivers => [];

    /// <summary>The one of <see cref="GraphicsDrivers" /> that the next start uses.</summary>
    string GraphicsDriver
    {
        get => "";
        set { }
    }

    string Title { get; set; }
    MouseCursor Cursor { get; set; }
    string ClipboardString { get; set; }

    void Close();

    /// <summary>Whether the player uses a touch screen, so that a game shows controls on it.</summary>
    bool HasTouchScreen => false;

    /// <summary>
    ///     Parts of the window at its left, top, right and bottom edges, in logical pixels, that a camera cutout or
    ///     rounded corners hide. The picture fills them, but keep controls out.
    /// </summary>
    Vector4 SafeArea => Vector4.Zero;

    /// <summary>How much of the window's bottom the on-screen keyboard covers, in logical pixels.</summary>
    float KeyboardHeight => 0;

    /// <summary>
    ///     Skips drawing and waits for events when nothing is moving or waiting to run. Games that redraw every frame leave
    ///     it off. UI apps turn it on and set <see cref="Busy" />.
    /// </summary>
    bool RenderOnDemand
    {
        get => false;
        set { }
    }

    /// <summary>Returns true while the scene still needs frames, such as while a <c>UIContext.IsBusy</c>.</summary>
    Func<bool>? Busy
    {
        get => null;
        set { }
    }

    /// <summary>Shows or hides the on-screen keyboard, where the system has one.</summary>
    void ShowKeyboard(bool show) { }
}
