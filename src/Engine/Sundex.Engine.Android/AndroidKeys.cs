using Android.Views;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Engine.Android;

/// <summary>Android's key codes as the engine's keys and gamepad buttons.</summary>
internal static class AndroidKeys
{
    public static Keys ToKey(Keycode code) => code switch
    {
        >= Keycode.A and <= Keycode.Z => Keys.A + (code - Keycode.A),
        >= Keycode.Num0 and <= Keycode.Num9 => Keys.D0 + (code - Keycode.Num0),
        >= Keycode.F1 and <= Keycode.F12 => Keys.F1 + (code - Keycode.F1),
        >= Keycode.Numpad0 and <= Keycode.Numpad9 => Keys.KeyPad0 + (code - Keycode.Numpad0),
        // Back leaves menus as Escape does.
        Keycode.Back or Keycode.Escape => Keys.Escape,
        Keycode.Space => Keys.Space,
        Keycode.Enter => Keys.Enter,
        Keycode.NumpadEnter => Keys.KeyPadEnter,
        Keycode.Tab => Keys.Tab,
        Keycode.Del => Keys.Backspace,
        Keycode.ForwardDel => Keys.Delete,
        Keycode.DpadLeft => Keys.Left,
        Keycode.DpadRight => Keys.Right,
        Keycode.DpadUp => Keys.Up,
        Keycode.DpadDown => Keys.Down,
        Keycode.MoveHome => Keys.Home,
        Keycode.MoveEnd => Keys.End,
        Keycode.PageUp => Keys.PageUp,
        Keycode.PageDown => Keys.PageDown,
        Keycode.Insert => Keys.Insert,
        Keycode.ShiftLeft => Keys.LeftShift,
        Keycode.ShiftRight => Keys.RightShift,
        Keycode.CtrlLeft => Keys.LeftControl,
        Keycode.CtrlRight => Keys.RightControl,
        Keycode.AltLeft => Keys.LeftAlt,
        Keycode.AltRight => Keys.RightAlt,
        Keycode.MetaLeft => Keys.LeftSuper,
        Keycode.MetaRight => Keys.RightSuper,
        Keycode.CapsLock => Keys.CapsLock,
        Keycode.Comma => Keys.Comma,
        Keycode.Period => Keys.Period,
        Keycode.Minus => Keys.Minus,
        Keycode.Equals => Keys.Equal,
        Keycode.LeftBracket => Keys.LeftBracket,
        Keycode.RightBracket => Keys.RightBracket,
        Keycode.Backslash => Keys.Backslash,
        Keycode.Semicolon => Keys.Semicolon,
        Keycode.Apostrophe => Keys.Apostrophe,
        Keycode.Slash => Keys.Slash,
        Keycode.Grave => Keys.GraveAccent,
        Keycode.NumpadAdd => Keys.KeyPadAdd,
        Keycode.NumpadSubtract => Keys.KeyPadSubtract,
        Keycode.NumpadMultiply => Keys.KeyPadMultiply,
        Keycode.NumpadDivide => Keys.KeyPadDivide,
        Keycode.NumpadDot => Keys.KeyPadDecimal,
        _ => Keys.Unknown
    };

    /// <summary>The bit of a gamepad button in <see cref="Input.GamepadSlot" />, in the order that GLFW has them.</summary>
    public static int? ToGamepadButton(Keycode code) => code switch
    {
        Keycode.ButtonA => 0,
        Keycode.ButtonB => 1,
        Keycode.ButtonX => 2,
        Keycode.ButtonY => 3,
        Keycode.ButtonL1 => 4,
        Keycode.ButtonR1 => 5,
        Keycode.ButtonSelect => 6,
        Keycode.ButtonStart => 7,
        Keycode.ButtonMode => 8,
        Keycode.ButtonThumbl => 9,
        Keycode.ButtonThumbr => 10,
        Keycode.DpadUp => 11,
        Keycode.DpadRight => 12,
        Keycode.DpadDown => 13,
        Keycode.DpadLeft => 14,
        _ => null
    };
}
