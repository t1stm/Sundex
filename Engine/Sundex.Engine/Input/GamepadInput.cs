using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vector2 = OpenTK.Mathematics.Vector2;

namespace Sundex.Engine.Input;

/// <summary>
///     Standard Xbox/PlayStation normalized gamepad buttons matching GLFW and the W3C Gamepad API.
/// </summary>
public enum GamepadButton
{
    A = 0,
    B = 1,
    X = 2,
    Y = 3,
    LeftBumper = 4,
    RightBumper = 5,
    Back = 6,
    Start = 7,
    Guide = 8,
    LeftThumb = 9,
    RightThumb = 10,
    DPadUp = 11,
    DPadRight = 12,
    DPadDown = 13,
    DPadLeft = 14
}

/// <summary>Normalized analog axes on a standard gamepad.</summary>
public enum GamepadAxis
{
    LeftX = 0,
    LeftY = 1,
    RightX = 2,
    RightY = 3,
    LeftTrigger = 4,
    RightTrigger = 5
}

/// <summary>Blittable per-gamepad snapshot shared with browser JS interop.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct BrowserGamepadState
{
    public int Connected;
    public uint Buttons;
    public float LeftX;
    public float LeftY;
    public float RightX;
    public float RightY;
    public float LeftTrigger;
    public float RightTrigger;
}

/// <summary>Snapshot of one connected (or disconnected) gamepad for a single update.</summary>
public readonly struct GamepadSlot(
    bool isConnected,
    uint buttons,
    uint previousButtons,
    Vector2 leftStick,
    Vector2 rightStick,
    float leftTrigger,
    float rightTrigger,
    uint pressed = 0,
    uint released = 0)
{
    public const float DefaultStickDeadzone = 0.15f;
    public const float DefaultTriggerDeadzone = 0.05f;

    private readonly uint _buttons = isConnected ? buttons : 0;
    private readonly uint _previousButtons = isConnected ? previousButtons : 0;
    private readonly uint _pressed = isConnected ? (pressed | (buttons & ~previousButtons)) : 0;
    private readonly uint _released = isConnected ? (released | (previousButtons & ~buttons)) : 0;

    public bool IsConnected { get; } = isConnected;
    public uint Buttons => _buttons;
    public uint PreviousButtons => _previousButtons;
    public uint PressedButtons => _pressed;
    public uint ReleasedButtons => _released;

    /// <summary>Raw normalized left stick in [-1, 1] with +Y pointing up.</summary>
    public Vector2 LeftStick { get; } = isConnected ? leftStick : Vector2.Zero;

    /// <summary>Raw normalized right stick in [-1, 1] with +Y pointing up.</summary>
    public Vector2 RightStick { get; } = isConnected ? rightStick : Vector2.Zero;

    /// <summary>Raw left trigger in [0, 1].</summary>
    public float LeftTrigger { get; } = isConnected ? Math.Clamp(leftTrigger, 0f, 1f) : 0f;

    /// <summary>Raw right trigger in [0, 1].</summary>
    public float RightTrigger { get; } = isConnected ? Math.Clamp(rightTrigger, 0f, 1f) : 0f;

    public bool IsAnyButtonDown => _buttons != 0;
    public bool IsAnyButtonPressed => _pressed != 0;
    public bool IsAnyButtonReleased => _released != 0;

    public bool IsButtonDown(GamepadButton button) => (_buttons & Bit(button)) != 0;
    public bool WasButtonDown(GamepadButton button) => (_previousButtons & Bit(button)) != 0;
    public bool IsButtonPressed(GamepadButton button) => (_pressed & Bit(button)) != 0;
    public bool IsButtonReleased(GamepadButton button) => (_released & Bit(button)) != 0;

    public Vector2 GetLeftStick(float deadzone = DefaultStickDeadzone, float responseExponent = 1f) =>
        GamepadInput.ApplyRadialDeadzone(LeftStick, deadzone, responseExponent);

    public Vector2 GetRightStick(float deadzone = DefaultStickDeadzone, float responseExponent = 1f) =>
        GamepadInput.ApplyRadialDeadzone(RightStick, deadzone, responseExponent);

    public float GetLeftTrigger(float deadzone = DefaultTriggerDeadzone, float responseExponent = 1f) =>
        GamepadInput.ApplyTriggerDeadzone(LeftTrigger, deadzone, responseExponent);

    public float GetRightTrigger(float deadzone = DefaultTriggerDeadzone, float responseExponent = 1f) =>
        GamepadInput.ApplyTriggerDeadzone(RightTrigger, deadzone, responseExponent);

    public float GetAxis(GamepadAxis axis, float deadzone = DefaultStickDeadzone, float responseExponent = 1f) =>
        axis switch
        {
            GamepadAxis.LeftX => GetLeftStick(deadzone, responseExponent).X,
            GamepadAxis.LeftY => GetLeftStick(deadzone, responseExponent).Y,
            GamepadAxis.RightX => GetRightStick(deadzone, responseExponent).X,
            GamepadAxis.RightY => GetRightStick(deadzone, responseExponent).Y,
            GamepadAxis.LeftTrigger => GetLeftTrigger(deadzone, responseExponent),
            GamepadAxis.RightTrigger => GetRightTrigger(deadzone, responseExponent),
            _ => 0f
        };

    /// <summary>True if any button, stick past deadzone, or trigger past deadzone is active.</summary>
    public bool HasActivity(float stickDeadzone = DefaultStickDeadzone, float triggerDeadzone = DefaultTriggerDeadzone) =>
        IsConnected && (
            _buttons != 0 || _pressed != 0 ||
            GetLeftStick(stickDeadzone).LengthSquared > 0f ||
            GetRightStick(stickDeadzone).LengthSquared > 0f ||
            GetLeftTrigger(triggerDeadzone) > 0f ||
            GetRightTrigger(triggerDeadzone) > 0f);

    public bool TryGetFirstPressedButton(out GamepadButton button)
    {
        if (_pressed == 0)
        {
            button = default;
            return false;
        }

        var idx = BitOperations.TrailingZeroCount(_pressed);
        if (idx <= (int)GamepadButton.DPadLeft)
        {
            button = (GamepadButton)idx;
            return true;
        }

        button = default;
        return false;
    }

    public static uint Bit(GamepadButton button) => (uint)button < 32 ? 1u << (int)button : 0u;

    public static GamepadSlot FromBrowser(in BrowserGamepadState state, uint previousButtons) =>
        new(
            state.Connected != 0,
            state.Buttons,
            previousButtons,
            new Vector2(state.LeftX, -state.LeftY),
            new Vector2(state.RightX, -state.RightY),
            state.LeftTrigger,
            state.RightTrigger);
}

/// <summary>
///     Zero-allocation snapshot of up to <see cref="MaxGamepads" /> connected gamepads for one update.
/// </summary>
public readonly struct GamepadInput
{
    public const int MaxGamepads = 4;

    private readonly GamepadSlot _pad0;
    private readonly GamepadSlot _pad1;
    private readonly GamepadSlot _pad2;
    private readonly GamepadSlot _pad3;

    public GamepadInput(GamepadSlot pad0, GamepadSlot pad1 = default, GamepadSlot pad2 = default, GamepadSlot pad3 = default)
    {
        _pad0 = pad0;
        _pad1 = pad1;
        _pad2 = pad2;
        _pad3 = pad3;
    }

    public GamepadSlot this[int index] => index switch
    {
        0 => _pad0,
        1 => _pad1,
        2 => _pad2,
        3 => _pad3,
        _ => default
    };

    public int ConnectedCount =>
        (_pad0.IsConnected ? 1 : 0) +
        (_pad1.IsConnected ? 1 : 0) +
        (_pad2.IsConnected ? 1 : 0) +
        (_pad3.IsConnected ? 1 : 0);

    /// <summary>Index of the first connected gamepad, or -1 if none is connected.</summary>
    public int PrimaryIndex =>
        _pad0.IsConnected ? 0 :
        _pad1.IsConnected ? 1 :
        _pad2.IsConnected ? 2 :
        _pad3.IsConnected ? 3 : -1;

    /// <summary>The primary (first connected) gamepad, or an empty disconnected slot.</summary>
    public GamepadSlot Primary => PrimaryIndex is var idx and >= 0 ? this[idx] : default;

    public bool IsConnected => PrimaryIndex >= 0;
    public Vector2 LeftStick => Primary.LeftStick;
    public Vector2 RightStick => Primary.RightStick;
    public float LeftTrigger => Primary.LeftTrigger;
    public float RightTrigger => Primary.RightTrigger;

    public bool IsButtonDown(GamepadButton button) => Primary.IsButtonDown(button);
    public bool IsButtonPressed(GamepadButton button) => Primary.IsButtonPressed(button);
    public bool IsButtonReleased(GamepadButton button) => Primary.IsButtonReleased(button);

    public bool HasAnyActivity(
        float stickDeadzone = GamepadSlot.DefaultStickDeadzone,
        float triggerDeadzone = GamepadSlot.DefaultTriggerDeadzone) =>
        _pad0.HasActivity(stickDeadzone, triggerDeadzone) ||
        _pad1.HasActivity(stickDeadzone, triggerDeadzone) ||
        _pad2.HasActivity(stickDeadzone, triggerDeadzone) ||
        _pad3.HasActivity(stickDeadzone, triggerDeadzone);

    /// <summary>
    ///     Applies a radial deadzone and power response curve to a 2D analog stick.
    ///     Magnitudes at or below <paramref name="deadzone" /> map to zero; magnitudes in
    ///     <c>(deadzone, 1]</c> rescale smoothly to <c>(0, 1]</c> raised to <paramref name="responseExponent" />.
    /// </summary>
    public static Vector2 ApplyRadialDeadzone(
        Vector2 raw,
        float deadzone = GamepadSlot.DefaultStickDeadzone,
        float responseExponent = 1f)
    {
        var dz = Math.Clamp(deadzone, 0f, 0.99f);
        var len = raw.Length;
        if (len <= dz || len <= 1e-6f) return Vector2.Zero;

        var clamped = MathF.Min(len, 1f);
        var normalized = (clamped - dz) / (1f - dz);
        var curved = responseExponent == 1f ? normalized : MathF.Pow(normalized, MathF.Max(responseExponent, 0.01f));
        return raw * (curved / len);
    }

    /// <summary>
    ///     Applies a linear deadzone and response curve to an analog trigger in <c>[0, 1]</c>.
    /// </summary>
    public static float ApplyTriggerDeadzone(
        float raw,
        float deadzone = GamepadSlot.DefaultTriggerDeadzone,
        float responseExponent = 1f)
    {
        var dz = Math.Clamp(deadzone, 0f, 0.99f);
        var clamped = Math.Clamp(raw, 0f, 1f);
        if (clamped <= dz) return 0f;

        var normalized = (clamped - dz) / (1f - dz);
        return responseExponent == 1f ? normalized : MathF.Pow(normalized, MathF.Max(responseExponent, 0.01f));
    }

    /// <summary>Short UI chip label for a gamepad button (e.g. "A", "LB", "D-Up").</summary>
    public static string ButtonLabel(GamepadButton button) => button switch
    {
        GamepadButton.A => "A",
        GamepadButton.B => "B",
        GamepadButton.X => "X",
        GamepadButton.Y => "Y",
        GamepadButton.LeftBumper => "LB",
        GamepadButton.RightBumper => "RB",
        GamepadButton.Back => "Back",
        GamepadButton.Start => "Start",
        GamepadButton.Guide => "Guide",
        GamepadButton.LeftThumb => "L3",
        GamepadButton.RightThumb => "R3",
        GamepadButton.DPadUp => "D-Up",
        GamepadButton.DPadRight => "D-Right",
        GamepadButton.DPadDown => "D-Down",
        GamepadButton.DPadLeft => "D-Left",
        _ => button.ToString()
    };
}
