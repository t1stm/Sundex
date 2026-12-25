using System.Text.Json.Serialization;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Engine.Input;

/// <summary>High-level device family last used by the player, used for adaptive UI prompts.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InputDeviceKind
{
    KeyboardMouse,
    Gamepad,
    Touch
}

/// <summary>Value shape produced by a named <see cref="InputAction" />.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InputActionType
{
    Digital,
    Axis,
    Vector2
}

/// <summary>Modifier keys required for a keyboard or mouse chord binding.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InputModifiers
{
    None = 0,
    Control = 1 << 0,
    Shift = 1 << 1,
    Alt = 1 << 2,
    Super = 1 << 3
}

/// <summary>Underlying source type of an <see cref="InputBinding" />.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InputBindingKind
{
    Key,
    MouseButton,
    MouseDelta,
    MouseScroll,
    GamepadButton,
    GamepadAxis,
    GamepadStick,
    Composite1D,
    Composite2D
}

/// <summary>
///     One raw hardware source bound to an <see cref="InputAction" />.
///     Serialized cleanly to JSON for user rebinding persistence.
/// </summary>
public sealed class InputBinding
{
    public InputBindingKind Kind { get; set; }

    // Key / Composite1D / Composite2D
    public Keys Key { get; set; } = Keys.Unknown;
    public InputModifiers Modifiers { get; set; } = InputModifiers.None;
    public Keys Up { get; set; } = Keys.Unknown;
    public Keys Down { get; set; } = Keys.Unknown;
    public Keys Left { get; set; } = Keys.Unknown;
    public Keys Right { get; set; } = Keys.Unknown;

    // Mouse
    public MouseButton MouseButton { get; set; } = MouseButton.Left;
    public bool VerticalScroll { get; set; } = true;

    // Gamepad
    public GamepadButton GamepadButton { get; set; } = GamepadButton.A;
    public GamepadAxis GamepadAxis { get; set; } = GamepadAxis.LeftX;
    public bool RightStick { get; set; }

    /// <summary>Gamepad slot index (0..3), or -1 for the primary connected gamepad.</summary>
    public int PadIndex { get; set; } = -1;

    // Analog shaping
    public float Deadzone { get; set; } = GamepadSlot.DefaultStickDeadzone;
    public float ResponseExponent { get; set; } = 1f;
    public float Scale { get; set; } = 1f;
    public bool InvertY { get; set; }

    [JsonIgnore]
    public InputDeviceKind DeviceKind => Kind switch
    {
        InputBindingKind.GamepadButton or InputBindingKind.GamepadAxis or InputBindingKind.GamepadStick =>
            InputDeviceKind.Gamepad,
        _ => InputDeviceKind.KeyboardMouse
    };

    public static InputBinding FromKey(Keys key, InputModifiers modifiers = InputModifiers.None) => new()
    {
        Kind = InputBindingKind.Key,
        Key = key,
        Modifiers = modifiers
    };

    public static InputBinding FromMouseButton(MouseButton button, InputModifiers modifiers = InputModifiers.None) => new()
    {
        Kind = InputBindingKind.MouseButton,
        MouseButton = button,
        Modifiers = modifiers
    };

    public static InputBinding FromMouseDelta(float sensitivity = 1f, bool invertY = false) => new()
    {
        Kind = InputBindingKind.MouseDelta,
        Scale = sensitivity,
        InvertY = invertY
    };

    public static InputBinding FromMouseScroll(bool vertical = true, float scale = 1f) => new()
    {
        Kind = InputBindingKind.MouseScroll,
        VerticalScroll = vertical,
        Scale = scale
    };

    public static InputBinding FromGamepadButton(GamepadButton button, int padIndex = -1) => new()
    {
        Kind = InputBindingKind.GamepadButton,
        GamepadButton = button,
        PadIndex = padIndex
    };

    public static InputBinding FromGamepadAxis(
        GamepadAxis axis,
        float deadzone = GamepadSlot.DefaultTriggerDeadzone,
        float responseExponent = 1f,
        float scale = 1f,
        int padIndex = -1) => new()
    {
        Kind = InputBindingKind.GamepadAxis,
        GamepadAxis = axis,
        Deadzone = deadzone,
        ResponseExponent = responseExponent,
        Scale = scale,
        PadIndex = padIndex
    };

    public static InputBinding FromGamepadStick(
        bool rightStick,
        float deadzone = GamepadSlot.DefaultStickDeadzone,
        float responseExponent = 1f,
        bool invertY = false,
        int padIndex = -1) => new()
    {
        Kind = InputBindingKind.GamepadStick,
        RightStick = rightStick,
        Deadzone = deadzone,
        ResponseExponent = responseExponent,
        InvertY = invertY,
        PadIndex = padIndex
    };

    public static InputBinding Composite1D(Keys negative, Keys positive) => new()
    {
        Kind = InputBindingKind.Composite1D,
        Left = negative,
        Right = positive
    };

    public static InputBinding Composite2D(Keys up, Keys down, Keys left, Keys right) => new()
    {
        Kind = InputBindingKind.Composite2D,
        Up = up,
        Down = down,
        Left = left,
        Right = right
    };

    public InputBinding Clone() => (InputBinding)MemberwiseClone();

    /// <summary>Short human-readable prompt label suitable for UI chips like <c>[E]</c> or <c>[A]</c>.</summary>
    public string FormatLabel() => Kind switch
    {
        InputBindingKind.Key => FormatModifiers(Modifiers) + FormatKey(Key),
        InputBindingKind.MouseButton => FormatModifiers(Modifiers) + FormatMouseButton(MouseButton),
        InputBindingKind.MouseDelta => "Mouse",
        InputBindingKind.MouseScroll => VerticalScroll ? "Scroll" : "HScroll",
        InputBindingKind.GamepadButton => GamepadInput.ButtonLabel(GamepadButton),
        InputBindingKind.GamepadAxis => GamepadAxis switch
        {
            GamepadAxis.LeftTrigger => "LT",
            GamepadAxis.RightTrigger => "RT",
            GamepadAxis.LeftX or GamepadAxis.LeftY => "LS",
            GamepadAxis.RightX or GamepadAxis.RightY => "RS",
            _ => GamepadAxis.ToString()
        },
        InputBindingKind.GamepadStick => RightStick ? "RS" : "LS",
        InputBindingKind.Composite1D => $"{FormatKey(Left)}/{FormatKey(Right)}",
        InputBindingKind.Composite2D => $"{FormatKey(Up)}{FormatKey(Left)}{FormatKey(Down)}{FormatKey(Right)}",
        _ => "?"
    };

    private static string FormatModifiers(InputModifiers mods)
    {
        if (mods == InputModifiers.None) return "";
        var prefix = "";
        if (mods.HasFlag(InputModifiers.Control)) prefix += "Ctrl+";
        if (mods.HasFlag(InputModifiers.Shift)) prefix += "Shift+";
        if (mods.HasFlag(InputModifiers.Alt)) prefix += "Alt+";
        if (mods.HasFlag(InputModifiers.Super)) prefix += "Super+";
        return prefix;
    }

    public static string FormatKey(Keys key) => key switch
    {
        Keys.Space => "Space",
        Keys.Escape => "Esc",
        Keys.Enter or Keys.KeyPadEnter => "Enter",
        Keys.LeftShift or Keys.RightShift => "Shift",
        Keys.LeftControl or Keys.RightControl => "Ctrl",
        Keys.LeftAlt or Keys.RightAlt => "Alt",
        Keys.Tab => "Tab",
        Keys.Backspace => "Bksp",
        Keys.Up => "Up",
        Keys.Down => "Down",
        Keys.Left => "Left",
        Keys.Right => "Right",
        >= Keys.D0 and <= Keys.D9 => ((char)('0' + (key - Keys.D0))).ToString(),
        _ => key.ToString()
    };

    private static string FormatMouseButton(MouseButton button) => button switch
    {
        MouseButton.Left => "LMB",
        MouseButton.Right => "RMB",
        MouseButton.Middle => "MMB",
        _ => button.ToString()
    };
}

/// <summary>A named logical input action with one or more hardware bindings.</summary>
public sealed class InputAction
{
    public string Name { get; set; } = "";
    public InputActionType Type { get; set; } = InputActionType.Digital;
    public List<InputBinding> Bindings { get; set; } = [];

    public InputAction() { }

    public InputAction(string name, InputActionType type, params InputBinding[] bindings)
    {
        Name = name;
        Type = type;
        Bindings = [.. bindings];
    }
}

/// <summary>A named collection of <see cref="InputAction" /> definitions.</summary>
public sealed class InputActionMap
{
    private readonly Dictionary<string, InputAction> _actions = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, InputAction> Actions => _actions;

    public InputActionMap AddAction(InputAction action)
    {
        _actions[action.Name] = action;
        return this;
    }

    public InputActionMap AddDigital(string name, params InputBinding[] bindings) =>
        AddAction(new InputAction(name, InputActionType.Digital, bindings));

    public InputActionMap AddAxis(string name, params InputBinding[] bindings) =>
        AddAction(new InputAction(name, InputActionType.Axis, bindings));

    public InputActionMap AddVector2(string name, params InputBinding[] bindings) =>
        AddAction(new InputAction(name, InputActionType.Vector2, bindings));

    public bool TryGetAction(string name, out InputAction action) => _actions.TryGetValue(name, out action!);
}

/// <summary>
///     A prioritized input layer on the context stack (e.g. Gameplay, UI, Vehicle, EditorViewport).
/// </summary>
public sealed class InputContext
{
    public string Name { get; }
    public int Priority { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>
    ///     When true, bindings owned by this context consume their hardware sources so lower-priority
    ///     contexts cannot react to the same key, mouse button, or gamepad control.
    /// </summary>
    public bool ConsumeMatchedBindings { get; set; } = true;

    public InputActionMap Map { get; }

    public InputContext(string name, int priority, InputActionMap? map = null, bool consumeMatchedBindings = true)
    {
        Name = name;
        Priority = priority;
        Map = map ?? new InputActionMap();
        ConsumeMatchedBindings = consumeMatchedBindings;
    }
}
