using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Audio;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Spatial Audio Emitter authoring, Audio volume presets, 3D attenuation gizmos, and Walk Preview audio.
public sealed partial class EditorScene
{
    private static readonly Vector4 AudioCoreColor = new(0.25f, 0.88f, 0.92f, 0.95f);
    private static readonly Vector4 AudioMinSphereColor = new(0.25f, 0.95f, 0.78f, 0.85f);
    private static readonly Vector4 AudioMaxSphereColor = new(0.25f, 0.78f, 0.98f, 0.45f);

    private Guid? _selectedAudioEmitterId;
    private LevelAudioEmitter? _dragAudioStart;

    private LevelAudioEmitter? SelectedAudioEmitter =>
        _selectedAudioEmitterId is { } id ? ActiveLevel.FindAudioEmitter(id) : null;

    private void WireAudioCallbacks()
    {
        _state.OnAddAudioEmitter = () =>
        {
            PlaceAudioEmitterAt(AddTarget(1.2f, 6f));
        };
        _state.OnSelectAudioEmitter = id => SelectAudioEmitter(id);
        _state.OnAudioEmitterChanged = ApplyAudioEmitterFromUi;
        _state.OnDeleteSelectedAudioEmitter = DeleteSelectedAudioEmitter;
        _state.OnAuditionSelectedAudioEmitter = AuditionSelectedAudioEmitter;
        _state.OnVolumeAudioPreset = ApplyAudioVolumePreset;
    }

    private void SelectAudioEmitter(Guid id, bool showInspector = true)
    {
        if (ActiveLevel.FindAudioEmitter(id) is not { }) return;
        if (!IsShiftDown(_modifiers))
        {
            _selection.Clear();
            _selectedLightId = null;
            _selectedVolumeId = null;
            _selectedWaterBodyId = null;
            _state.SyncSelectedObject(null);
        }
        _selectedSpawnIndex = -1;
        _selectedAudioEmitterId = id;
        if (showInspector) _state.RightTab.Value = "audio";
        SyncMarkersUi();
        RefreshOutliner();
    }

    private void SyncAudioEmittersUi()
    {
        var rows = new List<AudioEmitterRow>(ActiveLevel.AudioEmitters.Count);
        foreach (var em in ActiveLevel.AudioEmitters)
        {
            var clipLabel = string.IsNullOrWhiteSpace(em.Clip)
                ? "procedural"
                : Path.GetFileName(em.Clip);
            rows.Add(new AudioEmitterRow(em.Id, em.Name, clipLabel, em.Id == _selectedAudioEmitterId, em.Enabled));
        }
        _state.AudioEmitterRows.Value = rows;
        _state.SyncSelectedAudioEmitter(SelectedAudioEmitter);
    }

    private void PlaceAudioEmitterAt(Vector3 worldPos)
    {
        var n = ActiveLevel.AudioEmitters.Count + 1;
        var emitter = new LevelAudioEmitter
        {
            Name = $"Audio Emitter {n}",
            Position = worldPos,
            Volume = 0.85f,
            Pitch = 1.0f,
            MinDistance = 2.0f,
            MaxDistance = 28.0f,
            Rolloff = 1.2f,
            Attenuation = AudioAttenuationModel.Inverse,
            Looping = true,
            Occlude = true
        };
        _runtime.AddAudioEmitter(emitter);
        var idx = ActiveLevel.AudioEmitters.FindIndex(e => e.Id == emitter.Id);
        _undo.Push(new AudioEmitterEditCommand(_runtime, null, emitter, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SelectAudioEmitter(emitter.Id);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Placed {emitter.Name}";
    }

    private void ApplyAudioEmitterFromUi()
    {
        if (SelectedAudioEmitter is not { } before) return;
        var minDist = MathF.Max(0.1f, (float)(_state.AudioEmitterMinDist.Peek ?? before.MinDistance));
        var maxDist = MathF.Max(minDist, (float)(_state.AudioEmitterMaxDist.Peek ?? before.MaxDistance));
        var after = before with
        {
            Name = _state.AudioEmitterName.Peek.Trim() is { Length: > 0 } name ? name : before.Name,
            Clip = _state.AudioEmitterClip.Peek.Trim().Replace('\\', '/'),
            Position = new Vector3(
                (float)(_state.AudioEmitterPosX.Peek ?? before.Position.X),
                (float)(_state.AudioEmitterPosY.Peek ?? before.Position.Y),
                (float)(_state.AudioEmitterPosZ.Peek ?? before.Position.Z)),
            Volume = Math.Clamp((float)_state.AudioEmitterVolume.Peek, 0f, 2f),
            Pitch = Math.Clamp((float)_state.AudioEmitterPitch.Peek, 0.1f, 4f),
            MinDistance = minDist,
            MaxDistance = maxDist,
            Rolloff = Math.Clamp((float)_state.AudioEmitterRolloff.Peek, 0f, 10f),
            Attenuation = _state.AudioEmitterAttenuation.Peek,
            Looping = _state.AudioEmitterLooping.Peek,
            Occlude = _state.AudioEmitterOcclude.Peek,
            NightOnly = _state.AudioEmitterNightOnly.Peek,
            Enabled = _state.AudioEmitterEnabled.Peek,
            Tags = ParseTags(_state.AudioEmitterTags.Peek)
        };
        if (after == before) return;
        var idx = ActiveLevel.AudioEmitters.FindIndex(e => e.Id == before.Id);
        _runtime.UpdateAudioEmitter(after);
        _undo.Push(new AudioEmitterEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedAudioEmitter()
    {
        if (SelectedAudioEmitter is not { } before) return;
        var removed = _runtime.RemoveAudioEmitter(before.Id, out var idx);
        if (removed is null) return;
        _selectedAudioEmitterId = null;
        _undo.Push(new AudioEmitterEditCommand(_runtime, removed, null, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Deleted {removed.Name}";
    }

    private void AuditionSelectedAudioEmitter()
    {
        if (SelectedAudioEmitter is not { } em || _runtime.Audio is not { } audio) return;
        if (string.IsNullOrWhiteSpace(em.Clip))
        {
            _state.StatusMessage.Value = $"Auditioning '{em.Name}' (procedural fallback — enter a clip path to preview audio file)";
            return;
        }
        if (audio.AuditionClip(em.Clip, em.Volume))
            _state.StatusMessage.Value = $"Auditioning '{em.Clip}'";
        else
            _state.StatusMessage.Value = $"Could not load audio clip '{em.Clip}'";
    }

    private void ApplyAudioVolumePreset(string presetName)
    {
        if (SelectedVolume is not { } before) return;
        var props = new Dictionary<string, JsonElement>(before.Properties)
        {
            ["reverbPreset"] = JsonSerializer.SerializeToElement(presetName)
        };
        if (presetName is "wood_room" or "stone_hall" or "cave")
        {
            props["muffleRain"] = JsonSerializer.SerializeToElement(true);
            props["muffleWind"] = JsonSerializer.SerializeToElement(true);
        }
        else if (presetName is "forest_open" or "none")
        {
            props["muffleRain"] = JsonSerializer.SerializeToElement(false);
            props["muffleWind"] = JsonSerializer.SerializeToElement(false);
        }
        var after = before with { Properties = props };
        if (after == before) return;
        var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == before.Id);
        _runtime.UpdateVolume(after);
        RecordPrefabOverrideIfLinked(after);
        _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }

    private bool PickAudioEmitter(Vector3 origin, Vector3 direction, out Guid id)
    {
        id = Guid.Empty;
        var bestDist = float.MaxValue;
        var view = CurrentView();
        foreach (var em in ActiveLevel.AudioEmitters)
        {
            var t = Vector3.Dot(em.Position - origin, direction);
            if (t <= 0f || t >= bestDist) continue;
            var closest = origin + direction * t;
            var pickRadius = MathF.Max(0.45f, view.WorldPerPixel(em.Position) * 16f);
            if ((closest - em.Position).LengthSquared <= pickRadius * pickRadius)
            {
                bestDist = t;
                id = em.Id;
            }
        }
        return id != Guid.Empty;
    }

    private void DrawAudioEmittersOverlay()
    {
        foreach (var em in ActiveLevel.AudioEmitters)
        {
            var selected = em.Id == _selectedAudioEmitterId;
            var alpha = em.Enabled ? 1f : 0.35f;
            var coreCol = (selected ? ActiveColor : AudioCoreColor) with { W = alpha };
            var coreRadius = selected ? 0.36f : 0.24f;
            _debug.WireSphere(em.Position, coreRadius, coreCol, DebugDepth.OnTop, selected ? 2.5f : 1.5f, MarkerSegments);
            DrawCross(em.Position, coreRadius * 1.4f, coreCol);

            if (selected)
            {
                _debug.WireSphere(em.Position, em.MinDistance, AudioMinSphereColor, DebugDepth.Tested, 2.0f);
                _debug.WireSphere(em.Position, em.MaxDistance, AudioMaxSphereColor, DebugDepth.Tested, 1.5f);
            }
        }
    }

    private void UpdateEditorAudio(float dt)
    {
        if (_runtime.Audio is not { } audio) return;
        if (_walk is { } walk)
        {
            audio.AmbientVolume = 1f;
            audio.WeatherVolume = 0.7f;
            audio.FootstepsVolume = 0.75f;
            audio.Update(dt, _camera.Position, _camera.Front, _camera.Up, walk.Velocity);
            audio.Footsteps.Update(dt, walk.Feet, walk.Speed, walk.Grounded, walk.Sprinting, walk.LandingSpeed);
        }
        else
        {
            // Keep world beds silent while editing, while leaving 2D AuditionClip active.
            audio.AmbientVolume = 0f;
            audio.WeatherVolume = 0f;
        }
    }
}
