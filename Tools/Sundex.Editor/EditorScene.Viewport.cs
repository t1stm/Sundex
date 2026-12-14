using System.Globalization;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Panels;
using Sundex.Editor.Gizmos;
using Sundex.Engine.Input;
using Sundex.Engine.Scenes.Arguments;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Viewport input: camera modes, picking, the gizmo, box selection, walking, and keyboard shortcuts.
public sealed partial class EditorScene
{
    private const float ClickSlopPixels = 4f;
    private const string UnparentId = "unparent";
    private static readonly GizmoSnap SnapSteps = new(0.5f, 15f, 0.1f);

    private KeyboardInput _modifiers;
    private WalkPreview? _walk;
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

    private bool GizmoVisible => _walk is null && _state.Tool.Peek == EditorTool.Select && (_selection.Count > 0 || HasPhase3GizmoTarget);

    private GizmoView CurrentView() => new(_camera.Position, Vector3.Normalize(_camera.Front),
        Vector3.Normalize(Vector3.Cross(_camera.Front, _camera.Up)),
        Vector3.Normalize(Vector3.Cross(Vector3.Cross(_camera.Front, _camera.Up), _camera.Front)),
        _camera.FieldOfViewY, MathF.Max(1f, Runtime.ClientSize.Y));

    public override void Update(UpdateArguments updateArgs)
    {
        _objects.DrainMainThreadQueue();
        DrainPendingThumbnails();
        var dt = (float)updateArgs.Delta;
        _toastHost?.Update(dt);
        var uiBlockingKeys = HasOpenModal() || _ui.FocusedElement is not null;
        if (_walk is { } walk)
        {
            if (!uiBlockingKeys) walk.Update(_keys, dt);
            walk.ApplyTo(_camera);
            if (_runtime.Physics is { TriggerEvents.Count: > 0 } phys)
            {
                var last = phys.TriggerEvents[^1];
                var volName = ActiveLevel.FindVolume(last.VolumeId)?.Name ?? "Trigger";
                _state.StatusMessage.Value = $"{(last.Entered ? "Entered" : "Exited")} trigger '{volName}'";
            }
            _state.HudText.Value = string.Create(CultureInfo.InvariantCulture,
                $"Walking  {walk.Speed:F1} m/s{(walk.Grounded ? "" : "  in the air")}   Tab or Esc to stop");
        }
        else
        {
            if (!uiBlockingKeys && !_orbiting && (_rmbCaptured || !_lastPointer.IsButtonDown(MouseButton.Left)))
                _editorCamera.Update(_keys, dt);
            _editorCamera.ApplyTo(_camera);
        }

        // Apply active terrain brush or prop scatter stroke on LMB hold.
        if (_lmbStrokeActive && _hasCursorHit)
        {
            var tool = _state.Tool.Peek;
            var radius = (float)_state.BrushRadius.Peek;
            var strength = (float)_state.BrushStrength.Peek;
            var opts = CurrentBrushOptions();
            if (_brush.TryAdvanceDab(_cursorHit.Xz, radius, opts.Spacing, opts.Jitter, out var dabXZ))
            {
                if (tool == EditorTool.Sculpt)
                    _brush.ApplySculpt(_runtime.World, ActiveLevel, dabXZ, radius, strength, _state.SculptMode.Peek, dt, opts);
                else if (tool == EditorTool.Paint)
                    _brush.ApplyPaint(ActiveLevel, dabXZ, radius, strength, _state.SelectedMaterialId.Peek, dt, opts);
            }

            _brush.FlushFrame(ActiveLevel);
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
        if (_state.DayPlaying.Peek)
            _state.SetLiveTimeOfDay(_runtime.DayNight.TimeOfDay);
        BroadcastLiveCameraIfActive();
        _keys = default;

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
        if (_fpsTimer >= 0.25)
        {
            _state.FpsText.Value = $"{_fpsFrames / _fpsTimer:F0} fps";
            _fpsTimer = 0;
            _fpsFrames = 0;
            if (_state.ShowGpuTimings.Peek) RefreshGpuTimings();
        }
        _overlay.Layout();
    }

    private void ShowHud(string text, float seconds = 1.5f)
    {
        _state.HudText.Value = text;
        _hudTimer = seconds;
    }

    private void RefreshGpuTimings()
    {
        var timings = Runtime.Device.LastPassTimings;
        var sorted = new List<(string Name, double GpuMs)>(timings);
        sorted.Sort((a, b) => b.GpuMs.CompareTo(a.GpuMs));
        var total = 0.0;
        foreach (var (_, ms) in timings) total += ms;
        var rows = new List<string>(13) { string.Create(CultureInfo.InvariantCulture, $"GPU {total:F2} ms") };
        for (var i = 0; i < Math.Min(12, sorted.Count); i++)
            rows.Add(string.Create(CultureInfo.InvariantCulture, $"{sorted[i].GpuMs,6:F2}  {sorted[i].Name}"));
        _state.GpuTimings.Value = rows;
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
            else walk.Look(mouseState.Delta);
            return;
        }

        if (_rmbCaptured)
        {
            if (_skipFirstDelta) _skipFirstDelta = false;
            else _editorCamera.Look(mouseState.Delta);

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
        // Releasing the button ends a slider drag, so the next drag is its own undo step.
        if (mouseState.IsButtonReleased(MouseButton.Left)) _undo.EndGesture();
        TrackOutlinerDrag(mouseState, pointer);
        TrackContentBrowserDrag(mouseState, pointer, overUi);

        if (!overUi && !modal)
        {
            if (mouseState.IsButtonPressed(MouseButton.Right))
            {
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
            if (mouseState.ScrollDelta.Y != 0f)
            {
                _editorCamera.Scroll(mouseState.ScrollDelta.Y);
                ShowHud(_editorCamera.TopDown
                    ? string.Create(CultureInfo.InvariantCulture, $"Height {_editorCamera.Position.Y:F0} m")
                    : string.Create(CultureInfo.InvariantCulture, $"Speed {_editorCamera.Speed:F1} m/s"));
            }
        }

        var (rayOrigin, rayDir) = EditorCamera.BuildPickRay(pointer, Runtime.ClientSize, _camera);
        if (!overUi && !modal)
        {
            _hasCursorHit = EditorCamera.RayMarchTerrain(_runtime.World, rayOrigin, rayDir, 600f, out _cursorHit);
            if (_hasCursorHit)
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
        }

        var view = CurrentView();
        if (GizmoVisible && _dragStart is null && !IsPhase3GizmoDragging && !_volumeResize.IsDragging) PlaceGizmo();
        if (GizmoVisible) _gizmo.UpdateHover(view, rayOrigin, rayDir);
        if (SelectedVolume is { } hoverVol && !IsPhase3GizmoDragging)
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
                        if (TerrainBrush.ApplyRamp(_runtime.World, ActiveLevel, start, _cursorHit,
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
                    _brush.BeginStroke(desc, _cursorHit.Y);
                    _lmbStrokeActive = true;
                }
            }
            else if (tool == EditorTool.Spline)
            {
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
                PlaceLightAt(_cursorHit + Vector3.UnitY * 2.5f, _state.LightType.Peek);
            }
            else if (tool == EditorTool.Volume && _hasCursorHit)
            {
                PlaceVolumeAt(_cursorHit + Vector3.UnitY * 3f, _state.VolumeKind.Peek);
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
                    else BeginPhase3GizmoDrag();
                }
                else
                {
                    _selectPressed = true;
                    _pressPosition = pointer;
                    _pressedObject = PickObject(rayOrigin, rayDir, out var hit) ? hit : null;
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
                }
            }
        }

        if (mouseState.IsButtonDown(MouseButton.Left))
        {
            if (_draggingSpline) HandleSplineDrag();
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
            else if (IsPhase3GizmoDragging) ContinuePhase3GizmoDrag(rayOrigin, rayDir);
            else if (_dragStart is not null) ContinueTransformDrag(rayOrigin, rayDir);
            else if (_selectPressed && (pointer - _pressPosition).Length > ClickSlopPixels)
            {
                _selectPressed = false;
                if (_pressedObject is not null && _selection.Contains(_pressedObject.Value) && _hasCursorHit)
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
            if (_draggingSpline) HandleSplineRelease();
            if (_volumeResize.IsDragging)
            {
                var before = _volumeResize.End();
                if (before is not null && ActiveLevel.FindVolume(before.Id) is { } after && after != before)
                {
                    RecordPrefabOverrideIfLinked(after);
                    var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == before.Id);
                    _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
                    SyncPhase3Ui();
                    SyncUndoAndChunksUi();
                }
            }
            if (IsPhase3GizmoDragging) EndPhase3GizmoDrag();
            if (_dragStart is not null) EndTransformDrag();
            if (_boxSelecting) FinishBoxSelect(pointer, IsShiftDown(keyboardState) || IsControlDown(keyboardState));
            else if (_selectPressed && !IsShiftDown(keyboardState) && !IsControlDown(keyboardState))
            {
                // A plain click on empty ground clears the selection; on one of several selected objects, keeps only it.
                SetSelection(_pressedObject is { } clicked ? [clicked] : []);
                if (_pressedObject is null) ClearPhase3Selection();
            }
            _selectPressed = false;
            _boxSelecting = false;
        }

        if (_lmbStrokeActive && (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left)))
        {
            _lmbStrokeActive = false;
            if (_brush.EndStroke(ActiveLevel) is { } cmd)
            {
                _undo.Push(cmd);
                SyncUndoAndChunksUi();
            }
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
            candidate => _hidden.Contains(candidate) || _locked.Contains(candidate), out var hit);
        id = hit.Id;
        return picked;
    }

    // Orbit and pan turn about the selection, else the ground under the cursor, else a point ahead.
    private Vector3 OrbitPivot()
    {
        if (_selection.Count > 0) return SelectionPivot();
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
        else if (TryGetPhase3GizmoFrame(out var origin, out var axes))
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

    private void StartWalking()
    {
        if (_walk is not null || _runtime.Physics is not { } physics) return;
        if (_editorCamera.TopDown) _editorCamera.ToggleTopDown(_runtime.World);
        var position = _editorCamera.Position;
        var ground = _runtime.World.HeightAt(position.X, position.Z);
        _walk = new WalkPreview(physics, new Vector3(position.X, ground, position.Z), _editorCamera.Yaw, _editorCamera.Pitch);
        _skipFirstDelta = true;
        Runtime.Host.CursorCaptured = true;
        _state.Walking.Value = true;
        _state.StatusMessage.Value = "Walking: WASD, Shift to run, Space to jump, Ctrl to crouch";
    }

    private void StopWalking()
    {
        if (_walk is not { } walk) return;
        _walk = null;
        _editorCamera.Position = walk.Eyes;
        _editorCamera.Yaw = walk.Yaw;
        _editorCamera.Pitch = walk.Pitch;
        walk.Dispose();
        Runtime.Host.CursorCaptured = false;
        _state.Walking.Value = false;
        _state.HudText.Value = "";
    }

    private void ApplyViewMode()
    {
        var mode = _state.ViewMode.Peek;
        _renderer.ShadingView = mode switch
        {
            EditorViewMode.Albedo => Render3D.ShadingView.Albedo,
            EditorViewMode.Normals => Render3D.ShadingView.Normals,
            EditorViewMode.Roughness => Render3D.ShadingView.Roughness,
            EditorViewMode.Cascades => Render3D.ShadingView.ShadowCascades,
            _ => Render3D.ShadingView.Lit
        };
        _renderer.RtDebugMode = mode == EditorViewMode.RtNormals && _renderer.SupportsRayTracing
            ? Render3D.RtDebugMode.PrimaryNormals
            : Render3D.RtDebugMode.Off;
    }

    public override void KeyDown(KeyboardKeyEventArgs args)
    {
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
            return;
        }

        if (args.Control && !args.IsRepeat)
        {
            switch (args.Key)
            {
                case Keys.Z: _state.OnUndo?.Invoke(); return;
                case Keys.Y: _state.OnRedo?.Invoke(); return;
                case Keys.S: _state.OnSaveLevel?.Invoke(); return;
                case Keys.D: DuplicateSelection(); return;
                case Keys.C: CopySelection(); return;
                case Keys.V: PasteClipboard(); return;
                case Keys.G when args.Shift: UngroupSelection(); return;
                case Keys.G: GroupSelection(); return;
                case >= Keys.D1 and <= Keys.D9:
                    _editorCamera.Bookmarks[args.Key - Keys.D1] = _editorCamera.Bookmark();
                    ShowHud($"Saved camera {args.Key - Keys.D1 + 1}");
                    return;
            }
        }

        if (args.IsRepeat && args.Key is not (Keys.LeftBracket or Keys.RightBracket)) return;
        switch (args.Key)
        {
            case Keys.LeftBracket:
                _state.BrushRadius.Value = Math.Clamp(_state.BrushRadius.Peek - 1.0, 1.0, 40.0);
                return;
            case Keys.RightBracket:
                _state.BrushRadius.Value = Math.Clamp(_state.BrushRadius.Peek + 1.0, 1.0, 40.0);
                return;
            case Keys.Home:
                _editorCamera.JumpToSpawn(ActiveLevel.Spawn, _runtime.World);
                return;
            case Keys.Delete:
                if (!DeleteSelectedSplinePoint() && !DeleteSelectedPhase3Entity()) DeleteSelection();
                return;
            case Keys.Escape when _dragStart is null && !IsPhase3GizmoDragging && !_volumeResize.IsDragging:
                SetSelection([]);
                ClearPhase3Selection();
                return;
            case Keys.Tab:
                StartWalking();
                return;
            case Keys.T:
                _state.SelectGizmo(GizmoMode.Translate);
                return;
            case Keys.R:
                _state.SelectGizmo(GizmoMode.Rotate);
                return;
            case Keys.Y:
                _state.SelectGizmo(GizmoMode.Scale);
                return;
            case Keys.X:
                _state.LocalSpace.Value = !_state.LocalSpace.Peek;
                ShowHud(_state.LocalSpace.Peek ? "Local axes" : "World axes");
                return;
            case Keys.F:
                FrameSelection();
                return;
            case Keys.End:
                DropSelectionToGround();
                return;
            case Keys.KeyPad7:
                _editorCamera.ToggleTopDown(_runtime.World);
                ShowHud(_editorCamera.TopDown ? "Top-down view" : "Perspective view");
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
