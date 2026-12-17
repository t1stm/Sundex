using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Engine.Input;

/// <summary>Keys held, pressed, or released during one update.</summary>
/// <param name="held">Keys down at this update.</param>
/// <param name="pressed">Keys pressed since the last update, including ones already let go.</param>
/// <param name="released">Keys released since the last update.</param>
public readonly struct KeyboardInput(KeySet held, KeySet pressed, KeySet released = default)
{
    private readonly KeySet _held = held;
    private readonly KeySet _pressed = pressed;
    private readonly KeySet _released = released;

    public KeySet Held => _held;
    public KeySet Pressed => _pressed;
    public KeySet Released => _released;

    public bool IsAnyKeyDown => !_held.IsEmpty;
    public bool IsAnyKeyPressed => !_pressed.IsEmpty;
    public bool IsAnyKeyReleased => !_released.IsEmpty;
    public bool IsKeyDown(Keys key) => _held.Contains(key);
    public bool IsKeyPressed(Keys key) => _pressed.Contains(key);
    public bool IsKeyReleased(Keys key) => _released.Contains(key);
}
