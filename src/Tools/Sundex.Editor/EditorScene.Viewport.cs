using System.Globalization;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Common.Input;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Panels;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Graphs;
using Sundex.Editor.Terrain;
using Sundex.Engine.Input;
using Sundex.Engine.Scenes.Arguments;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Scripting;
using TextInputElement = Sundex.Components.Inputs.TextInput;

namespace Sundex.Editor;

// Viewport input: camera modes, picking, the gizmo, box selection, walking, and keyboard shortcuts.
public sealed partial class EditorScene
{
    private const float ClickSlopPixels = 4f;
    private const string UnparentId = "unparent";
    private static readonly GizmoSnap SnapSteps = new(0.5f, 15f, 0.1f);

    private KeyboardInput _modifiers;
    private WalkPreview? _walk;
    private bool _simulating;
    private bool _orbiting, _panning;
    private Vector3 _orbitPivot;
    private bool _altClickCandidate;
    private Vector2 _altPressPosition;

    // A press in the viewport with the Select tool: a click picks, a drag on an object moves it over the ground, a
    // drag elsewhere draws a selection box.
    private bool _selectPressed;
    private bool _boxSelecting;
    private Vector2 _pressPosition;
    private Guid? _pressedObject;

    // A gizmo drag or a drag over the ground: the objects as they were, and where it began.
    private List<LevelObject>? _dragStart;
    private Vector3 _dragPivot;
    private Matrix3 _dragAxes = Matrix3.Identity;
    private bool _groundDrag;
    private Vector3 _groundAnchor;

    private Guid? _rowDrag;
    private Vector2 _rowPressPosition;
    private float _hudTimer;

    // What a pan or orbit by scrolling turns about, kept until the scrolling pauses. Looked up at every step, the
    // ground under the pointer would slide away as the camera moves.
    private const float ScrollPauseSeconds = 0.25f;
    private Vector3 _scrollPivot;
    private float _sinceScrollPivot = ScrollPauseSeconds;

    // Objects have no gizmo while they simulate: it would move where they were placed, not where they are.
    private bool GizmoVisible => _walk is null && _state.Tool.Peek == EditorTool.Select
                                 && (_selection.Count > 0 ? !_simulating : HasMarkerGizmoTarget);

    private GizmoView CurrentView() => new(_camera.Position, Vector3.Normalize(_camera.Front),
        Vector3.Normalize(Vector3.Cross(_camera.Front, _camera.Up)),
        Vector3.Normalize(Vector3.Cross(Vector3.Cross(_camera.Front, _camera.Up), _camera.Front)),
        _camera.FieldOfViewY, MathF.Max(1f, Runtime.ClientSize.Y));

    // Where an Add button puts a new item: the spot under the pointer, else the ground at the centre of the view,
    // else the ground below a point in front of the camera, lifted off the ground or water surface. The pointer is
    // over the button when it's clicked, so the centre of the view is the usual answer.
    private Vector3 AddTarget(float lift, float fallbackDistance)
    {
        var world = _runtime.World;
        var front = Vector3.Normalize(_camera.Front);
        var p = _hasCursorHit ? _cursorHit
            : EditorCamera.RayMarchTerrain(world, _camera.Position, front, out var hit) ? hit
            : _camera.Position + front * fallbackDistance;
        var surface = world.TryGetWaterHeight(p.X, p.Z, out var water)
            ? MathF.Max(water, world.HeightAt(p.X, p.Z, p.Y + 0.1f))
            : world.HeightAt(p.X, p.Z, p.Y + 0.1f);
        return new Vector3(p.X, surface + lift, p.Z);
    }

    public override void Update(UpdateArguments updateArgs)
    {
        _objects.DrainMainThreadQueue();
        UpdateMcp((float)updateArgs.Delta);
        UpdateSession((float)updateArgs.Delta);
        DrainPendingThumbnails();
        _componentPlugins.PollPendingReloads();
        var dt = (float)updateArgs.Delta;
        _toastHost?.Update(dt);
        var uiBlockingKeys = HasOpenModal() || _ui.FocusedElement is not null;
        if (_walk is { } walk)
        {
            if (!uiBlockingKeys) walk.Update(_keys, dt);
            walk.ApplyTo(_camera);
            if (walk.FlashlightOn) _runtime.SyncLights();
            if (_runtime.Physics is { TriggerEvents.Count: > 0 } phys)
            {
                var last = phys.TriggerEvents[^1];
                var volName = ActiveLevel.FindVolume(last.VolumeId)?.Name ?? "Trigger";
                _state.StatusMessage.Value = $"{(last.Entered ? "Entered" : "Exited")} trigger '{volName}'";
            }
            _scripts?.Update(dt);
            _canUse = _scripts?.FindInteractable(walk.Eyes, walk.Front, out _usable, out _useHint) == true;
            _shownTextSeconds -= dt;
            _state.HudText.Value = _canUse ? $"{EditorKeys.Interact.Label}  {_useHint}"
                : _shownTextSeconds > 0f ? _shownText
                : string.Create(CultureInfo.InvariantCulture,
                $"Walking  {walk.Speed:F1} m/s{(walk.Grounded ? "" : "  in the air")}   {EditorKeys.Flashlight.Label} for the flashlight   Tab or Esc to stop");
        }
        else
        {
            if (!uiBlockingKeys && !_orbiting && (_rmbCaptured || !_lastPointer.IsButtonDown(MouseButton.Left)))
                _editorCamera.Update(_keys, dt);
            UpdateFollowing(dt);
            FollowPerson(dt);
            _editorCamera.ApplyTo(_camera);
            // Orbiting, bookmarks and going to a spawn change it too, not only the button and key.
            _state.TopDownView.Value = _editorCamera.TopDown;
            if (_simulating)
            {
                _runtime.Physics!.Update(dt, []);
                _scripts?.Update(dt);
            }
        }

        // Apply active terrain brush or prop scatter stroke on LMB hold.
        if (_lmbStrokeActive && _hasCursorHit)
        {
            var tool = _state.Tool.Peek;
            var radius = (float)_state.BrushRadius.Peek;
            var strength = (float)_state.BrushStrength.Peek;
            var opts = CurrentBrushOptions();
            List<Guid>? sculptedSplines = null;
            if (_brush.TryAdvanceDab(_cursorHit.Xz, radius, opts.Spacing, opts.Jitter, out var dabXZ))
            {
                if (tool == EditorTool.Sculpt)
                {
                    var mode = _state.SculptMode.Peek;
                    if (mode == SculptMode.Reset && opts.ResetTarget == ResetTarget.SurfaceOnly)
                    {
                        _brush.ApplySculpt(_runtime.World, ActiveLevel, dabXZ, radius, strength, mode, dt, opts);
                    }
                    else
                    {
                        var rVec = new Vector2(radius);
                        sculptedSplines = SplineLayers.SculptUnderStamps(
                            _brush, _runtime.World, ActiveLevel, dabXZ - rVec, dabXZ + rVec,
                            () => _brush.ApplySculpt(_runtime.World, ActiveLevel, dabXZ, radius, strength, mode, dt, opts),
                            _sculptSplineOriginals);
                    }
                }
                else if (tool == EditorTool.Paint)
                {
                    _brush.ApplyPaint(ActiveLevel, dabXZ, radius, strength, _state.SelectedMaterialId.Peek, dt, opts);
                }
            }

            _brush.FlushFrame(ActiveLevel);
            if (sculptedSplines is { Count: > 0 })
                SyncSculptedSplinesLive(sculptedSplines);
            if (_brush.HitChunkLimit)
                _state.StatusMessage.Value = $"Chunk limit reached ({Level.MaxChunks:N0} chunks)";
            SyncUndoAndChunksUi();
        }
        else if (_scatterStrokeActive && _hasCursorHit)
        {
            var radius = (float)_state.BrushRadius.Peek;
            if (_scatter.Apply(_runtime, _cursorHit.Xz, radius, dt, CurrentScatterSettings()) > 0)
                RefreshOutliner();
        }

        _runtime.Update(dt);
        UpdateEditorAudio(dt);
        // A time that a graph set isn't the level's.
        if (_state.DayPlaying.Peek && !_runtime.EnvironmentOverridden)
            _state.SetLiveTimeOfDay(_runtime.DayNight.TimeOfDay);
        BroadcastLiveCameraIfActive();
        _keys = default;
        _sinceScrollPivot += dt;
        // Not while a sensitivity is being dragged.
        if (_controlsUnsaved && !_lastPointer.IsButtonDown(MouseButton.Left)) SaveControls();

        _autosaveTimer += dt;
        if (_autosaveTimer >= AutosaveSeconds)
        {
            _autosaveTimer = 0f;
            Autosave();
        }

        // Update dual-ring brush cursor, ramp corridor preview, and contour lines in terrain_forward.
        if (_runtime.World.GpuTerrain is { } terrain)
        {
            var tool = _state.Tool.Peek;
            var showRing = _hasCursorHit && !_rmbCaptured && !HasOpenModal() && _walk is null
                           && tool is EditorTool.Sculpt or EditorTool.Paint or EditorTool.Scatter;
            var outerR = (float)_state.BrushRadius.Peek;
            var innerR = outerR * (float)_state.BrushHardness.Peek;
            var showRamp = tool == EditorTool.Sculpt && _state.SculptMode.Peek == SculptMode.Ramp && _rampStart.HasValue && _hasCursorHit;
            var flags = (tool == EditorTool.Paint ? 1f : 0f) + (showRamp ? 4f : 0f);
            var colorMode = tool == EditorTool.Scatter ? 3f
                : tool == EditorTool.Sculpt && _state.SculptMode.Peek == SculptMode.Reset ? 2f
                : tool == EditorTool.Paint ? 1f : 0f;

            terrain.BrushParams = showRing
                ? new Vector4(_cursorHit.X, _cursorHit.Z, outerR, flags)
                : new Vector4(0f, 0f, 0f, showRamp ? 4f : 0f);
            terrain.BrushParams2 = new Vector4(innerR, (float)_state.ContourInterval.Peek, 0f, colorMode);
            terrain.RampLine = showRamp
                ? new Vector4(_rampStart!.Value.X, _rampStart.Value.Z, _cursorHit.X, _cursorHit.Z)
                : Vector4.Zero;
        }

        // A readout fades back to the camera's speed.
        if (_hudTimer > 0f && (_hudTimer -= dt) <= 0f) _state.HudText.Value = "";

        _fpsTimer += updateArgs.Delta;
        _fpsFrames++;
        if (_state.ShowGpuTimings.Peek) RefreshGpuTimings(updateArgs.Delta * 1000.0);
        if (_fpsTimer >= 0.25)
        {
            _state.FpsText.Value = $"{_fpsFrames / _fpsTimer:F0} fps";
            _fpsTimer = 0;
            _fpsFrames = 0;
        }
        SyncComponentsHost();
        UpdateAgents(dt);
        PlacePersonLabels();
        _overlay.Layout();
        UpdateGraphPanel();
        UpdateHostCursor();
    }

    // The pointer shows what the control under it asks for: a hand on buttons and menu rows, a beam in text.
    private void UpdateHostCursor()
    {
        var busy = _walk is not null || _rmbCaptured || _orbiting || _panning;
        var cursor = (busy ? CursorType.Default : _ui.CursorAtPointer) switch
        {
            CursorType.Pointer => MouseCursor.PointingHand,
            CursorType.Text => MouseCursor.IBeam,
            CursorType.ResizeX => MouseCursor.ResizeEW,
            CursorType.ResizeY => MouseCursor.ResizeNS,
            _ => MouseCursor.Default
        };
        if (Runtime.Host.Cursor != cursor) Runtime.Host.Cursor = cursor;
    }

    // A scroll over the view looks, pans, orbits or sets the speed, by the device's profile and the modifiers held.
    private void ScrollViewport(Vector2 scroll, KeyboardInput keys)
    {
        if (scroll == Vector2.Zero) return;
        var pixels = _controls.ScrollPixels(scroll);
        // With the right button held the pointer already looks around, so the wheel sets the speed. Shift with a move
        // key is flying fast, not panning.
        var action = _rmbCaptured
            ? ViewportScrollAction.MoveSpeed
            : _controls.ScrollActionFor(IsControlDown(keys), IsShiftDown(keys) && !EditorCamera.IsMoveKeyDown(keys),
                IsAltDown(keys), _editorCamera.TopDown);
        switch (action)
        {
            case ViewportScrollAction.Look:
                // Scrolling up looks up, where a pointer moving up is negative.
                _editorCamera.Look(_controls.Device == InputDeviceMode.Mouse ? _controls.LookDelta(-pixels) : -pixels);
                break;
            case ViewportScrollAction.Pan:
                _editorCamera.Pan(pixels, CurrentView().WorldPerPixel(ScrollPivot()));
                break;
            case ViewportScrollAction.Orbit:
                _editorCamera.Orbit(pixels, ScrollPivot());
                break;
            default:
                if (pixels.Y != 0f) ScrollCamera(pixels.Y / EditorControlsSettings.PixelsPerNotch);
                break;
        }
    }

    private Vector3 ScrollPivot()
    {
        if (_sinceScrollPivot >= ScrollPauseSeconds) _scrollPivot = OrbitPivot();
        _sinceScrollPivot = 0f;
        return _scrollPivot;
    }

    // The viewport's button opens to name the view it switched to.
    private void ToggleTopDown() => _editorCamera.ToggleTopDown(_runtime.World);

    private void JumpCameraToSpawn() => _editorCamera.JumpToSpawn(ActiveLevel.Spawn, _runtime.World);

    // Sets the fly speed, or the height in the top-down view.
    private void ScrollCamera(float notches)
    {
        _editorCamera.Scroll(notches, _runtime.World);
        ShowHud(_editorCamera.TopDown
            ? string.Create(CultureInfo.InvariantCulture, $"{_editorCamera.TopDownHeight:F0} m over the ground")
            : string.Create(CultureInfo.InvariantCulture, $"Speed {_editorCamera.Speed:F1} m/s"));
    }

    private void ShowHud(string text, float seconds = 1.5f)
    {
        _state.HudText.Value = text;
        _hudTimer = seconds;
    }

    private void RefreshGpuTimings(double cpuFrameMs)
    {
        var scene = _runtime.Scene;
        var instanceCount = scene.OpaqueScene.InstanceCount + scene.TransparentScene.InstanceCount;
        long triCount = 0;
        foreach (var live in _runtime.Objects)
        {
            if (live.Hidden || live.Asset is null) continue;
            foreach (var sub in live.Asset.Submeshes)
                triCount += sub.Handle.IndexCount / 3;
        }
        _state.ProfilerSnapshot.Value = _profilerRecorder.Record(Runtime.Device, cpuFrameMs, instanceCount, triCount);
    }

    public override void Mouse(PointerInput mouseState, KeyboardInput keyboardState)
    {
        _lastPointer = mouseState;
        _modifiers = keyboardState;
        var host = Runtime.Host;
        var pointer = new Vector2(mouseState.X, mouseState.Y);

        if (_walk is { } walk)
        {
            if (_skipFirstDelta) _skipFirstDelta = false;
            else walk.Look(_controls.LookDelta(mouseState.Delta));
            return;
        }

        if (_rmbCaptured)
        {
            if (_skipFirstDelta) _skipFirstDelta = false;
            else _editorCamera.Look(_controls.LookDelta(mouseState.Delta));
            ScrollViewport(mouseState.ScrollDelta, keyboardState);

            if (!mouseState.IsButtonDown(MouseButton.Right))
            {
                _rmbCaptured = false;
                host.CursorCaptured = false;
            }
            return;
        }

        if (_orbiting)
        {
            if (_altClickCandidate && (pointer - _altPressPosition).Length > ClickSlopPixels)
                _altClickCandidate = false;
            if (!_altClickCandidate)
                _editorCamera.Orbit(mouseState.Delta, _orbitPivot);
            if (!mouseState.IsButtonDown(MouseButton.Left))
            {
                _orbiting = false;
                if (_altClickCandidate)
                {
                    _altClickCandidate = false;
                    RunTerrainEyedropper();
                }
            }
            return;
        }
        if (_panning)
        {
            _editorCamera.Pan(mouseState.Delta, CurrentView().WorldPerPixel(_orbitPivot));
            if (!mouseState.IsButtonDown(MouseButton.Middle)) _panning = false;
            return;
        }

        var overUi = IsPointerOverUi(mouseState.X, mouseState.Y);
        var modal = HasOpenModal();
        _ui.UpdatePointer(
            _overlay,
            mouseState.X,
            mouseState.Y,
            mouseState.IsButtonDown(MouseButton.Left),
            mouseState.IsButtonPressed(MouseButton.Left),
            mouseState.IsButtonReleased(MouseButton.Left),
            overUi ? mouseState.ScrollDelta : Vector2.Zero,
            mouseState.IsButtonDown(MouseButton.Right));
        // A clicked button or switch takes focus, and focus holds back the camera keys and
        // turns Space into another click. Only a text field keeps it: the keys belong to the
        // viewport unless someone is typing.
        if (mouseState.IsButtonPressed(MouseButton.Left) && !modal &&
            _ui.FocusedElement is not (null or TextInputElement or GraphCanvas))
            _ui.Blur();
        if (_state.Graphs.Open.Peek && !modal) _state.Graphs.Canvas?.Track(mouseState, keyboardState);
        // Releasing the button ends a slider drag, so the next drag is its own undo step.
        if (mouseState.IsButtonReleased(MouseButton.Left))
        {
            // Props the drag added or removed.
            if (_undo.OpenCommand is SplineChangeCommand) RefreshOutliner();
            _undo.EndGesture();
        }
        TrackOutlinerDrag(mouseState, pointer);
        TrackContentBrowserDrag(mouseState, pointer, overUi);

        if (!overUi && !modal)
        {
            if (mouseState.IsButtonPressed(MouseButton.Right))
            {
                // The keys fly the camera again, not the graph.
                _ui.Blur();
                _rmbCaptured = true;
                _skipFirstDelta = true;
                host.CursorCaptured = true;
                return;
            }
            if (mouseState.IsButtonPressed(MouseButton.Middle))
            {
                _panning = true;
                _orbitPivot = OrbitPivot();
                return;
            }
            if (mouseState.IsButtonPressed(MouseButton.Left) && IsAltDown(keyboardState))
            {
                _orbiting = true;
                _orbitPivot = OrbitPivot();
                _altClickCandidate = _state.Tool.Peek is EditorTool.Sculpt or EditorTool.Paint;
                _altPressPosition = pointer;
                return;
            }
            ScrollViewport(mouseState.ScrollDelta, keyboardState);
        }

        var (rayOrigin, rayDir) = EditorCamera.BuildPickRay(pointer, Runtime.ClientSize, _camera);
        if (!overUi && !modal)
        {
            var ray = (_runtime.World, rayOrigin, rayDir, ActiveLevel.Revision);
            var isSame = ray == _cursorRay && _cursorIsExact;
            if (!isSame)
            {
                // While the camera flies, the ground under the pointer may not be there yet.
                _cursorIsExact = rayOrigin == _cursorRay.Origin;
                _hasCursorHit = EditorCamera.RayMarchTerrain(_runtime.World, rayOrigin, rayDir, out _cursorHit, waits: _cursorIsExact);
                _cursorRay = ray;
            }
            if (_hasCursorHit && !isSame)
            {
                var surf = _runtime.QuerySurface(_cursorHit.X, _cursorHit.Z);
                var name = ActiveLevel.Materials[surf.MaterialId]?.Name ?? surf.FootstepTag;
                _state.CursorCoordsText.Value = string.Create(CultureInfo.InvariantCulture,
                    $"x {_cursorHit.X:F1}   z {_cursorHit.Z:F1}   h {_cursorHit.Y:F1} m   {name}");
            }
        }
        else if (_dragStart is null)
        {
            _hasCursorHit = false;
            _cursorRay = default;
        }

        var view = CurrentView();
        if (GizmoVisible && _dragStart is null && !IsMarkerGizmoDragging && !_volumeResize.IsDragging) PlaceGizmo();
        if (GizmoVisible) _gizmo.UpdateHover(view, rayOrigin, rayDir);
        if (SelectedVolume is { } hoverVol && !IsMarkerGizmoDragging)
            _volumeResize.UpdateHover(view, rayOrigin, rayDir, hoverVol);

        var tool = _state.Tool.Peek;
        if (mouseState.IsButtonPressed(MouseButton.Left) && !overUi && !modal)
        {
            if (tool is EditorTool.Sculpt or EditorTool.Paint && _hasCursorHit)
            {
                if (tool == EditorTool.Sculpt && _state.SculptMode.Peek == SculptMode.Ramp)
                {
                    if (_rampStart is not { } start)
                    {
                        _rampStart = _cursorHit;
                        _state.RampStatus.Value = string.Create(CultureInfo.InvariantCulture,
                            $"A ({_cursorHit.X:F1}, {_cursorHit.Y:F1}m, {_cursorHit.Z:F1}) — click end B");
                    }
                    else
                    {
                        var opts = CurrentBrushOptions();
                        if (ApplyRampWithSplines(start, _cursorHit,
                                (float)_state.BrushRadius.Peek, (float)_state.BrushStrength.Peek, opts.Falloff, opts.Hardness) is { } cmd)
                        {
                            _undo.Push(cmd);
                            SyncUndoAndChunksUi();
                            _state.StatusMessage.Value = "Sculpted ramp";
                        }
                        _rampStart = null;
                        _state.RampStatus.Value = "Click start A on terrain";
                    }
                }
                else
                {
                    var desc = tool == EditorTool.Sculpt ? $"Sculpt ({_state.SculptMode.Peek})" : "Paint material";
                    _sculptSplineOriginals.Clear();
                    _sculptPropOriginals.Clear();
                    _sculptPrefabs = new PrefabChanges();
                    _brush.BeginStroke(desc, _cursorHit.Y);
                    if (tool == EditorTool.Sculpt && _runtime.World.Roads.Find(_cursorHit.X, _cursorHit.Z, out _, out _) is not null)
                        ShowHud("Paved roads hold their height. Shift+drag a point with the Spline tool to raise or lower one", 4f);
                    _lmbStrokeActive = true;
                }
            }
            else if (tool == EditorTool.Spline)
            {
                _pressPosition = pointer;
                HandleSplinePress(rayOrigin, rayDir, IsShiftDown(keyboardState));
            }
            else if (tool == EditorTool.Scatter && _hasCursorHit)
            {
                _scatter.BeginStroke(_state.ScatterEraseMode.Peek);
                _scatterStrokeActive = true;
            }
            else if (tool == EditorTool.Place && _hasCursorHit)
            {
                if (!string.IsNullOrWhiteSpace(_state.ActivePlacePrefab.Peek))
                    PlacePrefabAt(_state.ActivePlacePrefab.Peek, _cursorHit);
                else
                    PlaceActiveMeshAt(_cursorHit);
            }
            else if (tool == EditorTool.Light && _hasCursorHit)
            {
                PlaceLightAt(AddTarget(2.5f, 6f), _state.LightType.Peek);
            }
            else if (tool == EditorTool.Volume && _hasCursorHit)
            {
                PlaceVolumeAt(AddTarget(3f, 8f), _state.VolumeKind.Peek);
            }
            else if (tool == EditorTool.Audio && _hasCursorHit)
            {
                PlaceAudioEmitterAt(AddTarget(1.2f, 6f));
            }
            else if (tool == EditorTool.Water && _hasCursorHit)
            {
                PlaceWaterBodyAt(_cursorHit, WaterBodyKind.Lake);
            }
            else if (tool == EditorTool.Select)
            {
                if (SelectedVolume is { } selVol && _volumeResize.Begin(view, rayOrigin, rayDir, selVol))
                {
                    // Face-drag resize started.
                }
                else if (GizmoVisible && _gizmo.Begin(view, rayOrigin, rayDir))
                {
                    if (_selection.Count > 0) BeginTransformDrag();
                    else BeginMarkerGizmoDrag();
                }
                else
                {
                    _selectPressed = true;
                    _pressPosition = pointer;
                    _pressedObject = PickObject(rayOrigin, rayDir, out var hit) || PickLightEmitter(rayOrigin, rayDir, out hit) || PickGrownTree(rayOrigin, rayDir, out hit)
                        ? hit
                        : null;
                    if (_pressedObject is { } id)
                    {
                        var toggle = IsShiftDown(keyboardState) || IsControlDown(keyboardState);
                        if (toggle || !_selection.Contains(id)) Select(id, toggle);
                    }
                    else if (PickLight(rayOrigin, rayDir, out var lightId))
                    {
                        _selectPressed = false;
                        SelectLight(lightId);
                    }
                    else if (PickAudioEmitter(rayOrigin, rayDir, out var audioId))
                    {
                        _selectPressed = false;
                        SelectAudioEmitter(audioId);
                    }
                    else if (PickSpawn(rayOrigin, rayDir, out var spawnIdx))
                    {
                        _selectPressed = false;
                        SelectSpawn(spawnIdx);
                    }
                    else if (PickVolume(rayOrigin, rayDir, out var volId))
                    {
                        _selectPressed = false;
                        SelectVolume(volId);
                    }
                    else if (PickWaterBody(rayOrigin, rayDir, out var waterId))
                    {
                        _selectPressed = false;
                        SelectWaterBody(waterId);
                    }
                }
            }
        }

        if (mouseState.IsButtonDown(MouseButton.Left))
        {
            if (_draggingSpline) HandleSplineDrag(pointer, rayOrigin, rayDir);
            else if (_draggingRoadDetail) DragRoadDetail(pointer);
            else if (_volumeResize.IsDragging)
            {
                var snapStep = IsControlDown(_modifiers) ? SnapSteps.Move : 0f;
                if (_volumeResize.Drag(rayOrigin, rayDir, snapStep, IsAltDown(_modifiers)) is { } resized)
                {
                    _runtime.UpdateVolume(resized);
                    _state.SyncSelectedVolume(resized);
                    ShowHud(string.Create(CultureInfo.InvariantCulture,
                        $"Volume {resized.Extents.X * 2f:F1} × {resized.Extents.Y * 2f:F1} × {resized.Extents.Z * 2f:F1} m"));
                }
            }
            else if (IsMarkerGizmoDragging) ContinueMarkerGizmoDrag(rayOrigin, rayDir);
            else if (_dragStart is not null) ContinueTransformDrag(rayOrigin, rayDir);
            else if (_selectPressed && (pointer - _pressPosition).Length > ClickSlopPixels)
            {
                _selectPressed = false;
                if (_pressedObject is not null && _simulating)
                {
                    ShowHud("Stop Simulate to move objects");
                }
                else if (_pressedObject is not null && _selection.Contains(_pressedObject.Value) && _hasCursorHit)
                {
                    // Drag the selection over the ground, as the editor always has.
                    _groundDrag = true;
                    _groundAnchor = _cursorHit;
                    BeginTransformDrag();
                }
                else
                {
                    _boxSelecting = true;
                }
            }
        }

        if (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left))
        {
            _draggingSpline = false;
            _draggingRoadDetail = false;
            ReleaseLane();
            if (_volumeResize.IsDragging)
            {
                var before = _volumeResize.End();
                if (before is not null && ActiveLevel.FindVolume(before.Id) is { } after && after != before)
                {
                    RecordPrefabOverrideIfLinked(after);
                    var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == before.Id);
                    _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
                    SyncMarkersUi();
                    SyncUndoAndChunksUi();
                }
            }
            if (IsMarkerGizmoDragging) EndMarkerGizmoDrag();
            if (_dragStart is not null) EndTransformDrag();
            if (_boxSelecting) FinishBoxSelect(pointer, IsShiftDown(keyboardState) || IsControlDown(keyboardState));
            else if (_selectPressed && !IsShiftDown(keyboardState) && !IsControlDown(keyboardState))
            {
                // A plain click on empty ground clears the selection; on one of several selected objects, keeps only it.
                SetSelection(_pressedObject is { } clicked ? [clicked] : []);
                if (_pressedObject is null) ClearMarkerSelection();
            }
            _selectPressed = false;
            _boxSelecting = false;
        }

        if (_lmbStrokeActive && (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left)))
        {
            _lmbStrokeActive = false;
            CommitBrushStroke();
        }
        if (_scatterStrokeActive && (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left)))
        {
            _scatterStrokeActive = false;
            if (_scatter.EndStroke(_runtime) is { } cmd)
            {
                _undo.Push(cmd);
                SyncUndoAndChunksUi();
                RefreshOutliner();
            }
        }
    }

    private bool PickObject(Vector3 origin, Vector3 direction, out Guid id)
    {
        var picked = _picker.Pick(_runtime, origin, direction,
            candidate => _hidden.Contains(candidate) || _locked.Contains(candidate) || IsHeldByOthers(candidate), out var hit);
        id = hit.Id;
        return picked;
    }

    // Orbit and pan turn about the selection, else the ground under the cursor, else a point ahead.
    private Vector3 OrbitPivot()
    {
        if (_selection.Count > 0) return SelectionPivot(asDrawn: true);
        if (_hasCursorHit) return _cursorHit;
        return _camera.Position + _camera.Front * 20f;
    }

    private void PlaceGizmo()
    {
        var mode = _state.GizmoMode.Peek;
        _gizmo.Mode = mode;
        if (_selection.Count > 0)
        {
            _gizmo.Origin = SelectionPivot();
            _gizmo.Axes = SelectionAxes(mode);
        }
        else if (TryGetMarkerGizmoFrame(out var origin, out var axes))
        {
            _gizmo.Origin = origin;
            _gizmo.Axes = axes;
        }
    }

    private void BeginTransformDrag()
    {
        _dragStart = TransformSet();
        _dragPivot = SelectionPivot();
        _dragAxes = SelectionAxes(_state.GizmoMode.Peek);
    }

    private void ContinueTransformDrag(Vector3 rayOrigin, Vector3 rayDir)
    {
        if (_dragStart is null) return;
        var snap = IsControlDown(_modifiers) ? SnapSteps : default;
        GizmoDelta delta;
        var mode = _groundDrag ? GizmoMode.Translate : _gizmo.Mode;
        if (_groundDrag)
        {
            if (!_hasCursorHit) return;
            delta = GizmoDelta.Identity with { Translation = _cursorHit - _groundAnchor };
        }
        else
        {
            delta = _gizmo.Drag(rayOrigin, rayDir, snap);
        }

        // V snaps the move so the pivot lands on the nearest vertex of another object under the cursor.
        if (mode == GizmoMode.Translate && _modifiers.IsKeyDown(Keys.V))
        {
            var moving = new HashSet<Guid>();
            foreach (var obj in _dragStart) moving.Add(obj.Id);
            if (_picker.Pick(_runtime, rayOrigin, rayDir,
                    id => moving.Contains(id) || _hidden.Contains(id) || _locked.Contains(id), out var hit))
                delta = GizmoDelta.Identity with { Translation = hit.NearestVertex - _dragPivot };
        }

        foreach (var start in _dragStart)
        {
            var moved = SelectionTransform.Apply(start, mode, delta, _dragPivot, _dragAxes);
            if (_runtime.FindObject(start.Id)?.Data != moved) _runtime.UpdateObject(moved);
        }
        if (_runtime.FindObject(_dragStart[0].Id) is not null) _state.SyncSelectedObject(ActiveObject);
        _gizmo.Origin = mode == GizmoMode.Translate ? _dragPivot + delta.Translation : _dragPivot;

        ShowHud(mode switch
        {
            GizmoMode.Translate => string.Create(CultureInfo.InvariantCulture,
                $"Move {delta.Translation.X:F2}, {delta.Translation.Y:F2}, {delta.Translation.Z:F2} m"),
            GizmoMode.Rotate => string.Create(CultureInfo.InvariantCulture, $"Rotate {delta.AngleDegrees:F1}°"),
            _ => string.Create(CultureInfo.InvariantCulture, $"Scale {delta.Scale.X:F2}, {delta.Scale.Y:F2}, {delta.Scale.Z:F2}")
        });
    }

    private void EndTransformDrag()
    {
        var start = _dragStart!;
        _dragStart = null;
        _gizmo.End();
        var changes = new List<ObjectChange>();
        foreach (var before in start)
            if (_runtime.FindObject(before.Id)?.Data is { } after && after != before)
            {
                RecordPrefabOverrideIfLinked(after);
                changes.Add(new ObjectChange(before.Id, before, after, _runtime.IndexOf(before.Id)));
            }
        var verb = _groundDrag ? "Move" : _gizmo.Mode switch
        {
            GizmoMode.Translate => "Move",
            GizmoMode.Rotate => "Rotate",
            _ => "Scale"
        };
        _groundDrag = false;
        PushObjectChanges(changes.Count > 1 ? $"{verb} {changes.Count} objects" : $"{verb} {start[0].Name}", changes);
        SyncSelectionUi();
    }

    // Selects every pickable object whose bounds centre falls inside the box dragged from the press to here.
    private void FinishBoxSelect(Vector2 pointer, bool add)
    {
        var min = Vector2.ComponentMin(_pressPosition, pointer);
        var max = Vector2.ComponentMax(_pressPosition, pointer);
        var ids = add ? new List<Guid>(_selection) : [];
        foreach (var live in _runtime.Objects)
        {
            if (_hidden.Contains(live.Id) || _locked.Contains(live.Id)) continue;
            var center = live.Asset is { } asset
                ? Vector3.TransformPosition((asset.BoundsMin + asset.BoundsMax) * 0.5f, live.WorldMatrix)
                : live.Data.Position;
            if (EditorCamera.Project(center, Runtime.ClientSize, _camera) is not { } screen) continue;
            if (screen.X >= min.X && screen.X <= max.X && screen.Y >= min.Y && screen.Y <= max.Y && !ids.Contains(live.Id))
                ids.Add(live.Id);
        }
        SetSelection(ids);
    }

    // Dragging an outliner row onto another row puts the dragged objects under it; onto the header unparents them.
    private void TrackOutlinerDrag(PointerInput mouseState, Vector2 pointer)
    {
        if (mouseState.IsButtonPressed(MouseButton.Left))
        {
            _rowDrag = RowAt(pointer) is { } row && Guid.TryParse(row, out var id) ? id : null;
            _rowPressPosition = pointer;
        }
        if (!mouseState.IsButtonReleased(MouseButton.Left) || _rowDrag is not { } dragged) return;
        _rowDrag = null;
        if ((pointer - _rowPressPosition).Length <= ClickSlopPixels) return;
        var ids = _selection.Contains(dragged) ? new List<Guid>(_selection) : [dragged];
        switch (RowAt(pointer))
        {
            case UnparentId:
                Reparent(ids, null);
                break;
            case { } target when Guid.TryParse(target, out var parent) && !ids.Contains(parent):
                Reparent(ids, parent);
                break;
        }
    }

    // The key of the outliner row under the pointer: an object's ID, or the unparent header's name. Null elsewhere.
    private string? RowAt(Vector2 pointer)
    {
        for (var element = _overlay.HitTest(pointer.X, pointer.Y); element is not null; element = element.Parent)
            if (element is OutlinerRowPanel { RowKey.Length: > 0 } row)
                return row.RowKey;
        return null;
    }

    // The graphs of the level's objects, which run while walking or simulating.
    private ScriptHost? _scripts;
    private Guid _usable;
    private string _useHint = "";
    private bool _canUse;
    private string _shownText = "";
    private float _shownTextSeconds;

    /// <summary>The running graphs, or null while the level is only edited.</summary>
    internal ScriptHost? Scripts => _scripts;

    // Call it after a change of whether the level runs.
    private void SyncScripts()
    {
        var run = _walk is not null || _simulating;
        if (run == _scripts is not null) return;
        if (!run)
        {
            _scripts!.Dispose();
            _scripts = null;
            _shownTextSeconds = 0f;
            return;
        }
        _scripts = new ScriptHost(_runtime, Nodes, Logger);
        _scripts.Failed += error => ShowToast($"Graph stopped on {error}", ToastSeverity.Error);
        _scripts.TextShown += (text, seconds) =>
        {
            (_shownText, _shownTextSeconds) = (text, seconds);
            if (_walk is null) ShowHud(text, seconds);
        };
    }

    private void StartWalking()
    {
        if (_walk is not null || _runtime.Physics is not { } physics) return;
        if (_editorCamera.TopDown) _editorCamera.ToggleTopDown(_runtime.World);
        var position = _editorCamera.Position;
        var ground = _runtime.World.HeightAt(position.X, position.Z, position.Y);
        _runtime.MoveObjects = true;
        _walk = new WalkPreview(physics, new Vector3(position.X, ground, position.Z), _editorCamera.Yaw, _editorCamera.Pitch);
        SyncScripts();
        _skipFirstDelta = true;
        Runtime.Host.CursorCaptured = true;
        // The overlay gets no pointer while walking. Take it off whatever it was on, or a hover and its hint stay.
        _ui.UpdatePointer(_overlay, -1, -1, false, false, false, Vector2.Zero, false);
        _state.Walking.Value = true;
        _state.StatusMessage.Value = "Walking: WASD, Shift to run, Space to jump, Ctrl to crouch, E to use, F for the flashlight";
    }

    private void StopWalking()
    {
        if (_walk is not { } walk) return;
        _walk = null;
        _editorCamera.Position = walk.Eyes;
        _editorCamera.Yaw = walk.Yaw;
        _editorCamera.Pitch = walk.Pitch;
        walk.Dispose();
        if (walk.FlashlightOn) _runtime.SyncLights();
        SyncScripts();
        _runtime.MoveObjects = _simulating;
        Runtime.Host.CursorCaptured = false;
        _state.Walking.Value = false;
        _state.HudText.Value = "";
    }

    /// <summary>
    ///     Starts or stops moving the objects that can move, with the camera free. Walk mode can start and stop in
    ///     between and leaves them moving.
    /// </summary>
    private void Simulate(bool on)
    {
        if (_simulating == on || _runtime.Physics is null) return;
        _simulating = on;
        _state.Simulating.Value = on;
        if (!on) SyncScripts();
        if (_walk is null) _runtime.MoveObjects = on;
        if (on) SyncScripts();
        _state.StatusMessage.Value = !on ? "Stopped simulating: objects are back in their places"
            : ActiveLevel.Objects.Exists(obj => !obj.Static && obj.Collider != ColliderMode.None || obj.Graphs.Count > 0)
                ? "Simulating: objects go back to their places when you stop"
                : "Nothing to simulate: turn off Static on an object and pick a collider";
    }

    private void ApplyViewMode()
    {
        var mode = _state.ViewMode.Peek;
        _renderer.ShadingView = mode switch
        {
            EditorViewMode.Albedo => ShadingView.Albedo,
            EditorViewMode.Normals => ShadingView.Normals,
            EditorViewMode.Roughness => ShadingView.Roughness,
            EditorViewMode.Cascades => ShadingView.ShadowCascades,
            _ => ShadingView.Lit
        };
        _renderer.RtDebugMode = mode == EditorViewMode.RtNormals && _renderer.SupportsRayTracing
            ? RtDebugMode.PrimaryNormals
            : RtDebugMode.Off;
        RefreshGraphicsUi();
    }

    public override void KeyDown(KeyboardKeyEventArgs args)
    {
        // Before the UI: a focused button would take the Space as a press.
        if (EditorKeys.HidePanels.Matches(args) && _ui.FocusedElement is not TextInputElement)
        {
            _state.ToggleAllPanels();
            return;
        }

        if (_ui.DispatchKeyDown(args)) return;

        // Forward keys to open FileSelection / ModalLayer before editor shortcuts.
        foreach (var child in _overlay.Children)
        {
            if (child is ModalLayer modal)
            {
                if (args.Key == Keys.Escape)
                {
                    _overlay.RemoveChild(modal);
                    return;
                }
                foreach (var inner in modal.Children)
                    if (inner.HandleKeyDown(args)) return;
                return;
            }
        }

        if (_walk is not null)
        {
            if (args.Key is Keys.Tab or Keys.Escape && !args.IsRepeat) StopWalking();
            else if (EditorKeys.Flashlight.Matches(args) && !args.IsRepeat)
            {
                _walk.ToggleFlashlight();
                _runtime.SyncLights();
            }
            else if (EditorKeys.Interact.Matches(args) && !args.IsRepeat && _canUse) _scripts?.Interact(_usable, _walk.Feet);
            return;
        }

        if (args.Control && !args.IsRepeat && HandleCtrlKey(args)) return;
        if (EditorKeys.SpeedUp.Matches(args) || EditorKeys.SpeedUpAlt.Matches(args))
        {
            ScrollCamera(1f);
            return;
        }
        if (EditorKeys.SpeedDown.Matches(args) || EditorKeys.SpeedDownAlt.Matches(args))
        {
            ScrollCamera(-1f);
            return;
        }
        if (args.IsRepeat && args.Key is not (Keys.LeftBracket or Keys.RightBracket)) return;
        if (EditorKeys.Timings.Matches(args)) _state.ShowGpuTimings.Value = !_state.ShowGpuTimings.Peek;
        else if (EditorKeys.JumpToSpawn.Matches(args)) JumpCameraToSpawn();
        else if (EditorKeys.Delete.Matches(args) || EditorKeys.DeleteAlt.Matches(args)) DeleteSelected();
        else if (EditorKeys.Walk.Matches(args)) StartWalking();
        else if (EditorKeys.Simulate.Matches(args)) Simulate(!_simulating);
        else if (EditorKeys.Move.Matches(args)) _state.SelectGizmo(GizmoMode.Translate);
        else if (EditorKeys.Rotate.Matches(args)) _state.SelectGizmo(GizmoMode.Rotate);
        else if (EditorKeys.Scale.Matches(args)) _state.SelectGizmo(GizmoMode.Scale);
        else if (EditorKeys.Axes.Matches(args))
        {
            _state.LocalSpace.Value = !_state.LocalSpace.Peek;
            ShowHud(_state.LocalSpace.Peek ? "Local axes" : "World axes");
        }
        else if (EditorKeys.Frame.Matches(args)) FrameSelection();
        else if (EditorKeys.DropToGround.Matches(args)) DropSelectionToGround();
        else if (EditorKeys.TopDown.Matches(args) || EditorKeys.TopDownAlt.Matches(args)) ToggleTopDown();
        else HandleOtherKey(args);
    }

    /// <summary>Deletes the selected road detail or spline point, else the selected light, volume, emitter or water body, else the selected objects.</summary>
    private void DeleteSelected()
    {
        if (_state.Tool.Peek == EditorTool.Spline && _state.EditsJunctions.Peek)
        {
            LeaveToRoads();
            return;
        }
        if (!DeleteSelectedRoadDetail() && !DeleteSelectedSplinePoint() && !RemoveSelectedLane() && !DeleteSelectedMarker()) DeleteSelection();
    }

    private bool HandleCtrlKey(KeyboardKeyEventArgs args)
    {
        if (EditorKeys.Undo.Matches(args)) _state.OnUndo?.Invoke();
        else if (EditorKeys.Redo.Matches(args)) _state.OnRedo?.Invoke();
        else if (EditorKeys.Save.Matches(args)) _state.OnSaveLevel?.Invoke();
        else if (EditorKeys.Duplicate.Matches(args)) DuplicateSelection();
        else if (EditorKeys.Copy.Matches(args)) CopySelection();
        else if (EditorKeys.Paste.Matches(args)) PasteClipboard();
        else if (EditorKeys.Ungroup.Matches(args)) UngroupSelection();
        else if (EditorKeys.Group.Matches(args)) GroupSelection();
        else if (args.Key is >= Keys.D1 and <= Keys.D9)
        {
            _editorCamera.Bookmarks[args.Key - Keys.D1] = _editorCamera.Bookmark();
            ShowHud($"Saved camera {args.Key - Keys.D1 + 1}");
        }
        else return false;
        return true;
    }

    private void HandleOtherKey(KeyboardKeyEventArgs args)
    {
        switch (args.Key)
        {
            case Keys.LeftBracket:
                _state.BrushRadius.Value = Math.Clamp(_state.BrushRadius.Peek - 1.0, 1.0, 40.0);
                return;
            case Keys.RightBracket:
                _state.BrushRadius.Value = Math.Clamp(_state.BrushRadius.Peek + 1.0, 1.0, 40.0);
                return;
            case Keys.Escape when _dragStart is null && !IsMarkerGizmoDragging && !_volumeResize.IsDragging:
                if (_state.Tool.Peek == EditorTool.Spline && LeaveJunction()) return;
                _state.PlacingRoadDetail.Value = null;
                _state.SelectedLane.Value = -1;
                _selectedSplinePoint = -1;
                SelectRoadDetail(null);
                SetSelection([]);
                ClearMarkerSelection();
                return;
            case >= Keys.D0 and <= Keys.D9 when args is { Control: false, Shift: false }:
                _state.SelectTool(EditorKeys.ToolFor(args.Key));
                return;
            case >= Keys.D1 and <= Keys.D9 when !args.Control:
                if (_editorCamera.Bookmarks[args.Key - Keys.D1] is { } bookmark)
                {
                    _editorCamera.Restore(bookmark);
                    ShowHud($"Camera {args.Key - Keys.D1 + 1}");
                }
                return;
        }
    }

    private static bool IsShiftDown(KeyboardInput keys) => keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift);
    private static bool IsControlDown(KeyboardInput keys) => keys.IsKeyDown(Keys.LeftControl) || keys.IsKeyDown(Keys.RightControl);
    private static bool IsAltDown(KeyboardInput keys) => keys.IsKeyDown(Keys.LeftAlt) || keys.IsKeyDown(Keys.RightAlt);
}
