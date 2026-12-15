using System.Text.Json.Serialization;
using OpenTK.Mathematics;

namespace Sundex.Editor;

/// <summary>Active viewport pointer device profile.</summary>
public enum InputDeviceMode : byte
{
    Mouse = 0,
    Trackpad = 1
}

/// <summary>What a viewport scroll does. <see cref="Orbit" /> isn't a choice in the settings: Alt picks it on a trackpad.</summary>
public enum ViewportScrollAction : byte
{
    MoveSpeed = 0,
    Look = 1,
    Pan = 2,
    Orbit = 3
}

/// <summary>Viewport camera settings for a desktop mouse.</summary>
public sealed record MouseControlSettings(
    ViewportScrollAction ScrollAction = ViewportScrollAction.MoveSpeed,
    float LookSensitivity = 1f,
    bool InvertX = false,
    bool InvertY = false);

/// <summary>Viewport camera settings for a laptop trackpad.</summary>
public sealed record TrackpadControlSettings(
    ViewportScrollAction ScrollAction = ViewportScrollAction.Look,
    float ScrollSensitivity = 1f,
    float LookSensitivity = 1f,
    bool InvertScrollX = false,
    bool InvertScrollY = false,
    bool InvertLookX = false,
    bool InvertLookY = false);

/// <summary>Editor input preferences persisted across sessions in <see cref="EditorSession" />.</summary>
public sealed record EditorControlsSettings(
    InputDeviceMode Device = InputDeviceMode.Mouse,
    MouseControlSettings? Mouse = null,
    TrackpadControlSettings? Trackpad = null)
{
    public const float MinSensitivity = 0.2f;
    public const float MaxSensitivity = 3f;

    /// <summary>The pixels one wheel notch scrolls, and the pixels that make up one notch of speed or height.</summary>
    public const float PixelsPerNotch = 100f;

    // A trackpad reports many small steps a swipe, each about 10 px of finger travel.
    private const float TrackpadPixelsPerUnit = 20f;

    public static EditorControlsSettings Default { get; } = new(
        InputDeviceMode.Mouse,
        new MouseControlSettings(),
        new TrackpadControlSettings());

    [JsonIgnore] public MouseControlSettings EffectiveMouse => Mouse ?? new MouseControlSettings();
    [JsonIgnore] public TrackpadControlSettings EffectiveTrackpad => Trackpad ?? new TrackpadControlSettings();

    /// <summary>
    ///     What a scroll over the viewport does with these modifiers held. Ctrl always sets the speed or height; on a
    ///     trackpad, Shift pans, Alt orbits, and a plain scroll over the top-down view pans across the map.
    /// </summary>
    public ViewportScrollAction ScrollActionFor(bool ctrl, bool shift, bool alt, bool topDown)
    {
        if (ctrl) return ViewportScrollAction.MoveSpeed;
        if (Device != InputDeviceMode.Trackpad) return EffectiveMouse.ScrollAction;
        if (shift) return ViewportScrollAction.Pan;
        if (alt) return ViewportScrollAction.Orbit;
        return topDown ? ViewportScrollAction.Pan : EffectiveTrackpad.ScrollAction;
    }

    /// <summary>
    ///     How many pixels a scroll moves what's on screen: right and down are positive, as on a scrolled page. The
    ///     trackpad's own sensitivity and inversion are applied.
    /// </summary>
    public Vector2 ScrollPixels(Vector2 scroll)
    {
        if (Device != InputDeviceMode.Trackpad) return scroll * PixelsPerNotch;
        var trackpad = EffectiveTrackpad;
        return Invert(scroll, trackpad.InvertScrollX, trackpad.InvertScrollY)
               * (TrackpadPixelsPerUnit * Sensitivity(trackpad.ScrollSensitivity));
    }

    /// <summary>A captured pointer's movement with the active profile's look sensitivity and inversion applied.</summary>
    public Vector2 LookDelta(Vector2 delta) => Device == InputDeviceMode.Trackpad
        ? Invert(delta, EffectiveTrackpad.InvertLookX, EffectiveTrackpad.InvertLookY) * Sensitivity(EffectiveTrackpad.LookSensitivity)
        : Invert(delta, EffectiveMouse.InvertX, EffectiveMouse.InvertY) * Sensitivity(EffectiveMouse.LookSensitivity);

    private static float Sensitivity(float value) => Math.Clamp(value, MinSensitivity, MaxSensitivity);

    private static Vector2 Invert(Vector2 value, bool x, bool y) => new(x ? -value.X : value.X, y ? -value.Y : value.Y);
}
