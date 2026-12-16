using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Live Camera Link: sends the editor camera's pose to a running game.
public sealed partial class EditorScene
{
    private LiveCameraLink? _cameraLink;

    private void WireCameraLinkCallbacks()
    {
        _state.OnToggleLiveCameraLink = ToggleLiveCameraLink;
    }

    private void ToggleLiveCameraLink()
    {
        if (_cameraLink is not null)
        {
            _cameraLink.Dispose();
            _cameraLink = null;
            _state.LiveCameraLinkActive.Value = false;
            _state.StatusMessage.Value = "Live Camera Link off";
        }
        else
        {
            _cameraLink = LiveCameraLink.CreateSender();
            _state.LiveCameraLinkActive.Value = true;
            _state.StatusMessage.Value = $"Live Camera Link broadcasting on UDP 127.0.0.1:{LiveCameraLink.DefaultPort}";
        }
    }

    private void BroadcastLiveCameraIfActive()
    {
        if (_cameraLink is null) return;
        _cameraLink.Send(new LiveCameraPose(
            _camera.Position,
            _editorCamera.Yaw,
            _editorCamera.Pitch,
            MathHelper.RadiansToDegrees(_camera.FieldOfViewY)));
    }
}
