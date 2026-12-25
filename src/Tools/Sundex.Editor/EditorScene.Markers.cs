using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// What lights, volumes, audio emitters, water bodies and spawns share as things placed in the level that aren't objects:
// clearing and deleting the selected one, refreshing their panels, and moving them with the transform gizmo.
public sealed partial class EditorScene
{
    // Lines per circle of a marker's small sphere.
    private const int MarkerSegments = 16;

    private bool HasMarkerGizmoTarget =>
        _selectedLightId.HasValue || _selectedVolumeId.HasValue || _selectedAudioEmitterId.HasValue
        || _selectedWaterBodyId.HasValue || SelectedSpawn.HasValue;

    private void ClearMarkerSelection()
    {
        _selectedLightId = null;
        _selectedVolumeId = null;
        _selectedAudioEmitterId = null;
        _selectedSpawnIndex = -1;
        SyncMarkersUi();
    }

    private void SyncMarkersUi()
    {
        SyncLightsUi();
        SyncVolumesUi();
        SyncAudioEmittersUi();
        SyncWaterBodiesUi();
        SyncSpawnsUi();
        SyncPrefabsUi();
    }

    private void DrawMarkerOverlays()
    {
        DrawLightsOverlay();
        DrawLightEmittersOverlay();
        DrawGrownTreesOverlay();
        DrawVolumesOverlay();
        DrawAudioEmittersOverlay();
        DrawWaterBodiesOverlay();
    }

    private bool TryGetMarkerGizmoFrame(out Vector3 origin, out Matrix3 axes)
    {
        if (SelectedLight is { } light)
        {
            origin = light.Position;
            axes = _state.LocalSpace.Peek ? TransformMath.Rotation(light.Rotation) : Matrix3.Identity;
            return true;
        }
        if (SelectedVolume is { } vol)
        {
            origin = vol.Position;
            axes = _state.LocalSpace.Peek ? vol.BuildRotationMatrix3() : Matrix3.Identity;
            return true;
        }
        if (SelectedAudioEmitter is { } emitter)
        {
            origin = emitter.Position;
            axes = Matrix3.Identity;
            return true;
        }
        if (SelectedWaterBody is { } wb)
        {
            origin = WaterBodyGizmoOrigin(wb);
            axes = Matrix3.Identity;
            return true;
        }
        if (SelectedSpawn is { } sp)
        {
            origin = new Vector3(sp.Position.X, _runtime.World.HeightAt(sp.Position.X, sp.Position.Y) + 0.9f, sp.Position.Y);
            axes = Matrix3.Identity;
            return true;
        }
        origin = Vector3.Zero;
        axes = Matrix3.Identity;
        return false;
    }

    private void BeginMarkerGizmoDrag()
    {
        _dragLightStart = SelectedLight;
        _dragVolumeStart = SelectedVolume;
        _dragAudioStart = SelectedAudioEmitter;
        _dragWaterStart = SelectedWaterBody;
        _dragSpawnStart = SelectedSpawn;
        _dragSpawnIndex = _selectedSpawnIndex;
        if (TryGetMarkerGizmoFrame(out var pivot, out var axes))
        {
            _dragPivot = pivot;
            _dragAxes = axes;
        }
    }

    private bool IsMarkerGizmoDragging =>
        _dragLightStart is not null || _dragVolumeStart is not null || _dragAudioStart is not null
        || _dragWaterStart is not null || _dragSpawnStart.HasValue;

    private void ContinueMarkerGizmoDrag(Vector3 rayOrigin, Vector3 rayDir)
    {
        var snap = IsControlDown(_modifiers) ? SnapSteps : default;
        var mode = _gizmo.Mode;
        var delta = _gizmo.Drag(rayOrigin, rayDir, snap);

        if (_dragLightStart is { } ls)
        {
            var updated = mode switch
            {
                GizmoMode.Translate => ls with { Position = ls.Position + delta.Translation },
                GizmoMode.Rotate => ls with { Rotation = TransformMath.Euler(TransformMath.Rotation(ls.Rotation) * delta.Rotation, ls.Rotation) },
                GizmoMode.Scale => ls with { Radius = MathF.Max(0.25f, ls.Radius * MathF.Max(delta.Scale.X, MathF.Max(delta.Scale.Y, delta.Scale.Z))) },
                _ => ls
            };
            _runtime.UpdateLight(updated);
            _state.SyncSelectedLight(updated);
            _gizmo.Origin = updated.Position;
        }
        else if (_dragVolumeStart is { } vs)
        {
            var updated = mode switch
            {
                GizmoMode.Translate => vs with { Position = vs.Position + delta.Translation },
                GizmoMode.Rotate => vs with { Rotation = TransformMath.Euler(TransformMath.Rotation(vs.Rotation) * delta.Rotation, vs.Rotation) },
                GizmoMode.Scale => vs with
                {
                    Extents = new Vector3(
                        MathF.Max(0.25f, vs.Extents.X * delta.Scale.X),
                        MathF.Max(0.25f, vs.Extents.Y * delta.Scale.Y),
                        MathF.Max(0.25f, vs.Extents.Z * delta.Scale.Z))
                },
                _ => vs
            };
            _runtime.UpdateVolume(updated);
            _state.SyncSelectedVolume(updated);
            _gizmo.Origin = updated.Position;
        }
        else if (_dragAudioStart is { } aes)
        {
            var updated = mode switch
            {
                GizmoMode.Translate => aes with { Position = aes.Position + delta.Translation },
                GizmoMode.Scale => aes with { MaxDistance = MathF.Max(aes.MinDistance, aes.MaxDistance * MathF.Max(delta.Scale.X, MathF.Max(delta.Scale.Y, delta.Scale.Z))) },
                _ => aes
            };
            _runtime.UpdateAudioEmitter(updated);
            _state.SyncSelectedAudioEmitter(updated);
            _gizmo.Origin = updated.Position;
        }
        else if (_dragWaterStart is { } ws)
        {
            var updated = mode switch
            {
                GizmoMode.Translate => ws.Kind == WaterBodyKind.Lake
                    ? ws with
                    {
                        Center = ws.Center + delta.Translation.Xz,
                        Elevation = ws.Elevation + delta.Translation.Y
                    }
                    : ws with { Elevation = ws.Elevation + delta.Translation.Y },
                GizmoMode.Scale when ws.Kind == WaterBodyKind.Lake => ws with
                {
                    HalfExtents = new Vector2(
                        MathF.Max(0.5f, ws.HalfExtents.X * delta.Scale.X),
                        MathF.Max(0.5f, ws.HalfExtents.Y * delta.Scale.Z))
                },
                _ => ws
            };
            if (updated != SelectedWaterBody)
            {
                _runtime.UpdateWaterBody(updated);
                SyncSelectedWaterBodyUi(updated);
                _gizmo.Origin = WaterBodyGizmoOrigin(updated);
            }
        }
        else if (_dragSpawnStart is { } ss && _dragSpawnIndex >= 0 && _dragSpawnIndex < ActiveLevel.Spawns.Count)
        {
            var updated = mode switch
            {
                GizmoMode.Translate => ss with { Position = ss.Position + delta.Translation.Xz },
                GizmoMode.Rotate => ss with { Yaw = ss.Yaw - delta.AngleDegrees },
                _ => ss
            };
            ActiveLevel.Spawns[_dragSpawnIndex] = updated;
            _state.SyncSelectedSpawn(updated, _runtime.ValidateSpawn(updated));
            _gizmo.Origin = new Vector3(updated.Position.X, _runtime.World.HeightAt(updated.Position.X, updated.Position.Y) + 0.9f, updated.Position.Y);
        }
    }

    private void EndMarkerGizmoDrag()
    {
        _gizmo.End();
        if (_dragLightStart is { } ls)
        {
            _dragLightStart = null;
            if (ActiveLevel.FindLight(ls.Id) is { } after && after != ls)
            {
                RecordPrefabOverrideIfLinked(after);
                var idx = ActiveLevel.Lights.FindIndex(l => l.Id == ls.Id);
                _undo.Push(new LightEditCommand(_runtime, ls, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragVolumeStart is { } vs)
        {
            _dragVolumeStart = null;
            if (ActiveLevel.FindVolume(vs.Id) is { } after && after != vs)
            {
                RecordPrefabOverrideIfLinked(after);
                var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == vs.Id);
                _undo.Push(new VolumeEditCommand(_runtime, vs, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragAudioStart is { } aes)
        {
            _dragAudioStart = null;
            if (ActiveLevel.FindAudioEmitter(aes.Id) is { } after && after != aes)
            {
                var idx = ActiveLevel.AudioEmitters.FindIndex(e => e.Id == aes.Id);
                _undo.Push(new AudioEmitterEditCommand(_runtime, aes, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragWaterStart is { } ws)
        {
            _dragWaterStart = null;
            if (ActiveLevel.FindWaterBody(ws.Id) is { } after && after != ws)
            {
                var idx = ActiveLevel.WaterBodies.FindIndex(w => w.Id == ws.Id);
                _undo.Push(new WaterBodyEditCommand(_runtime, ws, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragSpawnStart is { } ss && _dragSpawnIndex >= 0 && _dragSpawnIndex < ActiveLevel.Spawns.Count)
        {
            _dragSpawnStart = null;
            var after = ActiveLevel.Spawns[_dragSpawnIndex];
            if (after != ss)
                _undo.Push(new SpawnEditCommand(ActiveLevel, ss, after, _dragSpawnIndex, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        }
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }

    private bool DeleteSelectedMarker()
    {
        if (_selectedLightId.HasValue)
        {
            DeleteSelectedLight();
            return true;
        }
        if (_selectedVolumeId.HasValue)
        {
            DeleteSelectedVolume();
            return true;
        }
        if (_selectedAudioEmitterId.HasValue)
        {
            DeleteSelectedAudioEmitter();
            return true;
        }
        if (_selectedWaterBodyId.HasValue)
        {
            DeleteSelectedWaterBody();
            return true;
        }
        if (_selectedSpawnIndex >= 0 && ActiveLevel.Spawns.Count > 1)
        {
            DeleteSelectedSpawn();
            return true;
        }
        return false;
    }
}
