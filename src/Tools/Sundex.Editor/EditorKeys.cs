using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Editor;

/// <summary>A shortcut: a key with Ctrl and Shift held or not, and the name a key chip shows for it.</summary>
public readonly record struct KeyBind(Keys Key, bool Ctrl = false, bool Shift = false)
{
    /// <summary>Whether the event is this shortcut. Shift only has to be down when the shortcut asks for it.</summary>
    public bool Matches(KeyboardKeyEventArgs args) => args.Key == Key && args.Control == Ctrl && (!Shift || args.Shift);

    public string Label => (Ctrl ? "Ctrl+" : "") + (Shift ? "Shift+" : "") + Name(Key);

    private static string Name(Keys key) => key switch
    {
        Keys.Delete => "Del",
        Keys.Space => "Space",
        Keys.GraveAccent => "`",
        Keys.Minus => "-",
        Keys.Equal => "=",
        Keys.KeyPad7 => "Num 7",
        >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 => ((char)key).ToString(),
        _ => key.ToString()
    };
}

/// <summary>
///     The editor's shortcuts. Keyboard input checks these, and the key chips on buttons and menu items
///     show their labels, so a chip always names the key that works.
/// </summary>
public static class EditorKeys
{
    public static readonly KeyBind Undo = new(Keys.Z, Ctrl: true);
    public static readonly KeyBind Redo = new(Keys.Y, Ctrl: true);
    public static readonly KeyBind Save = new(Keys.S, Ctrl: true);
    public static readonly KeyBind Duplicate = new(Keys.D, Ctrl: true);
    public static readonly KeyBind Copy = new(Keys.C, Ctrl: true);
    public static readonly KeyBind Paste = new(Keys.V, Ctrl: true);
    public static readonly KeyBind Ungroup = new(Keys.G, Ctrl: true, Shift: true);
    public static readonly KeyBind Group = new(Keys.G, Ctrl: true);
    public static readonly KeyBind HidePanels = new(Keys.Space, Ctrl: true);

    public static readonly KeyBind Delete = new(Keys.Delete);
    public static readonly KeyBind DeleteAlt = new(Keys.Backspace);
    public static readonly KeyBind Walk = new(Keys.Tab);
    public static readonly KeyBind Flashlight = new(Keys.F); // in Walk mode
    public static readonly KeyBind Interact = new(Keys.E); // in Walk mode
    public static readonly KeyBind Simulate = new(Keys.P);
    public static readonly KeyBind Move = new(Keys.T);
    public static readonly KeyBind Rotate = new(Keys.R);
    public static readonly KeyBind Scale = new(Keys.Y);
    public static readonly KeyBind Axes = new(Keys.X);
    public static readonly KeyBind Frame = new(Keys.F);
    public static readonly KeyBind DropToGround = new(Keys.End);
    public static readonly KeyBind JumpToSpawn = new(Keys.Home);
    public static readonly KeyBind TopDown = new(Keys.GraveAccent);
    public static readonly KeyBind TopDownAlt = new(Keys.KeyPad7);
    public static readonly KeyBind SpeedDown = new(Keys.Minus);
    public static readonly KeyBind SpeedDownAlt = new(Keys.KeyPadSubtract);
    public static readonly KeyBind SpeedUp = new(Keys.Equal);
    public static readonly KeyBind SpeedUpAlt = new(Keys.KeyPadAdd);
    public static readonly KeyBind Timings = new(Keys.F3);

    /// <summary>A tool's digit: <c>1</c> to <c>9</c> and then <c>0</c>, along the tool dock.</summary>
    public static KeyBind Tool(EditorTool tool) => new(Keys.D0 + ((int)tool + 1) % 10);

    /// <summary>The tool a digit key picks.</summary>
    public static EditorTool ToolFor(Keys digit) => (EditorTool)((digit - Keys.D0 + 9) % 10);

    /// <summary>The brush size keys, <c>[</c> smaller and <c>]</c> larger.</summary>
    public const string BrushSize = "[ ]";
}
