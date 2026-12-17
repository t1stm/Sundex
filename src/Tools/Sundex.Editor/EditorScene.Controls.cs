namespace Sundex.Editor;

// The Controls panel: the mouse and trackpad profiles, kept between sessions and never saved with a level.
public sealed partial class EditorScene
{
    private EditorControlsSettings _controls = EditorControlsSettings.Default;
    private bool _controlsUnsaved;

    private void SetUpControls()
    {
        _controls = EditorSession.LoadControls();
        _state.SyncControls(_controls);
        _state.OnToggleTopDown = ToggleTopDown;
        _state.OnControlsChanged = () =>
        {
            _controls = _state.ReadControls();
            _controlsUnsaved = true;
        };
        _state.OnResetControls = () => SetControls(EditorControlsSettings.Default with { Device = _controls.Device });
    }

    private void ToggleInputDeviceMode()
    {
        var device = _controls.Device == InputDeviceMode.Trackpad ? InputDeviceMode.Mouse : InputDeviceMode.Trackpad;
        SetControls(_controls with { Device = device });
        ShowHud(device == InputDeviceMode.Trackpad ? "Trackpad controls" : "Mouse controls");
    }

    private void SetControls(EditorControlsSettings controls)
    {
        _controls = controls;
        _state.SyncControls(controls);
        _controlsUnsaved = true;
    }

    private void SaveControls()
    {
        _controlsUnsaved = false;
        try
        {
            EditorSession.SaveControls(_controls);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Couldn't save the control settings");
        }
    }
}
