using System.Globalization;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Phase 3: Lights, Volumes, Spawns, Prefabs, and expanded Environment authoring.
public sealed partial class EditorScene
{
    private readonly VolumeResizeGizmo _volumeResize = new();
    private Guid? _selectedLightId;
    private Guid? _selectedVolumeId;
    private int _selectedSpawnIndex = -1;

    // Active transform drag snapshots for lights, volumes, and spawns when using TransformGizmo.
    private LevelLight? _dragLightStart;
    private LevelVolume? _dragVolumeStart;
    private LevelSpawn? _dragSpawnStart;
    private int _dragSpawnIndex = -1;

    private LevelLight? SelectedLight => _selectedLightId is { } id ? ActiveLevel.FindLight(id) : null;
    private LevelVolume? SelectedVolume => _selectedVolumeId is { } id ? ActiveLevel.FindVolume(id) : null;
    private LevelSpawn? SelectedSpawn =>
        _selectedSpawnIndex >= 0 && _selectedSpawnIndex < ActiveLevel.Spawns.Count
            ? ActiveLevel.Spawns[_selectedSpawnIndex]
            : null;

    private bool HasPhase3GizmoTarget =>
        _selectedLightId.HasValue || _selectedVolumeId.HasValue || _selectedAudioEmitterId.HasValue
        || _selectedWaterBodyId.HasValue || SelectedSpawn.HasValue;

    private void WirePhase3Callbacks()
    {
        // Expanded environment callbacks
        _state.OnEnvironmentChanged = ApplyExpandedEnvironmentFromUi;
        _state.OnCycleWeather = () => EditEnvironment(ActiveLevel.Environment with
        {
            Weather = (WeatherMode)(((int)ActiveLevel.Environment.Weather + 1) % 6)
        });
        _state.OnCycleTonemapper = () => EditEnvironment(ActiveLevel.Environment with
        {
            Tonemapper = (Tonemapper)(((int)ActiveLevel.Environment.Tonemapper + 1) % 4)
        });
        _state.OnToggleDayPlay = () =>
        {
            var playing = !_state.DayPlaying.Peek;
            _state.DayPlaying.Value = playing;
            var speed = playing ? (float)Math.Clamp(_state.DayLengthMinutes.Peek, 0.25, 1440.0) : 0f;
            EditEnvironment(ActiveLevel.Environment with { DayLengthMinutes = speed });
        };
        _state.OnSetTimePreset = hour =>
        {
            _state.TimeOfDay.Value = hour;
            EditEnvironment(ActiveLevel.Environment with { Time = (float)hour });
        };
        _state.OnSetSeasonPreset = season =>
        {
            _state.Season.Value = season;
            EditEnvironment(ActiveLevel.Environment with { Season = Seasons.Wrap((float)season) });
        };
        _state.OnSetSkyPreset = preset =>
        {
            var (coverage, density, shadow) = preset switch
            {
                "Partly cloudy" => (0.56f, 0.92f, 0.52f),
                "Dramatic cumulus" => (0.68f, 1.15f, 0.65f),
                "Overcast" => (0.84f, 1.25f, 0.72f),
                "Clear sky" => (0.0f, 0.80f, 0.0f),
                _ => (ActiveLevel.Environment.CloudCoverage, ActiveLevel.Environment.CloudDensity, ActiveLevel.Environment.CloudShadowStrength)
            };
            EditEnvironment(ActiveLevel.Environment with
            {
                CloudCoverage = coverage,
                CloudDensity = density,
                CloudShadowStrength = shadow
            });
            _renderer.ResetTemporalHistory();
        };
        _state.OnResetMoonPhaseAuto = () =>
        {
            _state.MoonAgeAuto.Value = true;
            EditEnvironment(ActiveLevel.Environment with { MoonAge = null });
        };

        // Light callbacks
        _state.OnAddLight = type =>
        {
            PlaceLightAt(AddTarget(2.5f, 6f), type);
        };
        _state.OnSelectLight = id => SelectLight(id);
        _state.OnLightChanged = ApplyLightFromUi;
        _state.OnLightKelvinPreset = kelvin =>
        {
            var rgb = LevelLight.KelvinToLinearRgb(kelvin);
            _state.LightColor.Value = rgb;
            ApplyLightFromUi();
        };
        _state.OnDeleteSelectedLight = DeleteSelectedLight;

        // Volume callbacks
        _state.OnAddVolume = kind =>
        {
            PlaceVolumeAt(AddTarget(3f, 8f), kind);
        };
        _state.OnSelectVolume = id => SelectVolume(id);
        _state.OnVolumeChanged = ApplyVolumeFromUi;
        _state.OnDeleteSelectedVolume = DeleteSelectedVolume;
        _state.OnVolumePropertyEdit = EditVolumeProperty;

        // Spawn callbacks
        _state.OnSpawnClick = index => SelectSpawn(index, jump: false);
        _state.OnDropSpawnAtCamera = DropSpawnAtCamera;
        _state.OnAddSpawnAtCamera = AddSpawnAtCamera;
        _state.OnJumpToSelectedSpawn = JumpToSelectedSpawn;
        _state.OnSpawnChanged = ApplySpawnFromUi;
        _state.OnDeleteSelectedSpawn = DeleteSelectedSpawn;

        // Prefab callbacks
        _state.OnCreatePrefab = PromptCreatePrefab;
        _state.OnSelectPlacePrefab = path =>
        {
            _state.ActivePlacePrefab.Value = path;
            _state.ActivePlaceMesh.Value = "";
            _state.Tool.Value = EditorTool.Place;
            _state.StatusMessage.Value = $"Click terrain to place prefab '{Path.GetFileNameWithoutExtension(path).Split('.')[0]}'";
        };
        _state.OnApplyPrefabOverrides = ApplySelectedInstanceToPrefab;
        _state.OnRevertPrefabOverrides = RevertSelectedPrefabOverrides;
        _state.OnUnpackPrefab = UnpackSelectedPrefab;
    }

    private void ClearPhase3Selection()
    {
        _selectedLightId = null;
        _selectedVolumeId = null;
        _selectedAudioEmitterId = null;
        _selectedSpawnIndex = -1;
        SyncPhase3Ui();
    }

    private void SelectLight(Guid id, bool showInspector = true)
    {
        if (ActiveLevel.FindLight(id) is not { } light) return;
        // Shift-selecting keeps object/volume selections intact so mixed-type prefabs can be created.
        if (!IsShiftDown(_modifiers))
        {
            _selection.Clear();
            _selectedVolumeId = null;
            _selectedAudioEmitterId = null;
            _state.SyncSelectedObject(null);
        }
        _selectedSpawnIndex = -1;
        _selectedLightId = id;
        if (showInspector) _state.RightTab.Value = "light";
        SyncPhase3Ui();
        RefreshOutliner();
    }

    private void SelectVolume(Guid id, bool showInspector = true)
    {
        if (ActiveLevel.FindVolume(id) is not { } vol) return;
        if (!IsShiftDown(_modifiers))
        {
            _selection.Clear();
            _selectedLightId = null;
            _selectedAudioEmitterId = null;
            _state.SyncSelectedObject(null);
        }
        _selectedSpawnIndex = -1;
        _selectedVolumeId = id;
        if (showInspector) _state.RightTab.Value = "volume";
        SyncPhase3Ui();
        RefreshOutliner();
    }

    private void SelectSpawn(int index, bool jump = false)
    {
        if (index < 0 || index >= ActiveLevel.Spawns.Count) return;
        _selection.Clear();
        _selectedLightId = null;
        _selectedVolumeId = null;
        _selectedAudioEmitterId = null;
        _selectedSpawnIndex = index;
        _state.SyncSelectedObject(null);
        _state.RightTab.Value = "spawn";
        if (jump)
        {
            StopWalking();
            _editorCamera.JumpToSpawn(ActiveLevel.Spawns[index], _runtime.World);
        }
        SyncPhase3Ui();
        RefreshOutliner();
    }

    private void SyncPhase3Ui()
    {
        // Lights list & inspector
        var lightRows = new List<LightRow>(ActiveLevel.Lights.Count);
        foreach (var l in ActiveLevel.Lights)
            lightRows.Add(new LightRow(l.Id, l.Name, l.Type == LevelLightType.Spot ? "spot" : "point",
                l.Id == _selectedLightId, l.Enabled));
        _state.LightRows.Value = lightRows;
        _state.SyncSelectedLight(SelectedLight);

        // Volumes list & inspector
        var volRows = new List<VolumeRow>(ActiveLevel.Volumes.Count);
        foreach (var v in ActiveLevel.Volumes)
            volRows.Add(new VolumeRow(v.Id, v.Name, v.Kind.ToString().ToLowerInvariant(), v.Id == _selectedVolumeId));
        _state.VolumeRows.Value = volRows;
        _state.SyncSelectedVolume(SelectedVolume);

        // Audio emitters list & inspector
        SyncAudioEmittersUi();
        SyncWaterBodiesUi();

        // Spawns list & inspector with live validation
        RefreshSpawnRows();
        if (SelectedSpawn is { } sp)
            _state.SyncSelectedSpawn(sp, _runtime.ValidateSpawn(sp));
        else
            _state.SyncSelectedSpawn(null, null);

        // Prefabs list & active instance info
        _state.PrefabPaths.Value = _runtime.DiscoverPrefabs();
        SyncSelectedPrefabInfo();
    }

    private void SyncSelectedPrefabInfo()
    {
        var instId = ActiveObject?.PrefabInstanceId
                     ?? SelectedLight?.PrefabInstanceId
                     ?? SelectedVolume?.PrefabInstanceId;
        if (instId is { } id && ActiveLevel.FindPrefabInstance(id) is { } inst)
        {
            _state.HasSelectedPrefabInstance.Value = true;
            var ovCount = inst.Overrides.Count;
            _state.SelectedPrefabInfo.Value = ovCount > 0
                ? $"Prefab: {inst.Name} ({ovCount} override{(ovCount == 1 ? "" : "s")})"
                : $"Prefab: {inst.Name} (linked)";
            if (inst.SplineLink is { } link && ActiveLevel.FindSpline(link.SplineId) is { } spline)
                _state.SelectedPrefabInfo.Value += $", follows {spline.Name}";
        }
        else
        {
            _state.HasSelectedPrefabInstance.Value = false;
            _state.SelectedPrefabInfo.Value = "";
        }
    }

    // --- Lights ---

    private void PlaceLightAt(Vector3 worldPos, LevelLightType type)
    {
        var n = ActiveLevel.Lights.Count + 1;
        var light = new LevelLight
        {
            Name = type == LevelLightType.Spot ? $"Spot Light {n}" : $"Point Light {n}",
            Type = type,
            Position = worldPos,
            Color = LevelLight.KelvinToLinearRgb(LevelLight.LanternKelvin),
            Intensity = LevelLight.DefaultIntensityCandela,
            Radius = 16f
        };
        _runtime.AddLight(light);
        var idx = ActiveLevel.Lights.FindIndex(l => l.Id == light.Id);
        _undo.Push(new LightEditCommand(_runtime, null, light, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SelectLight(light.Id);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Placed {light.Name}";
    }

    private void ApplyLightFromUi()
    {
        if (SelectedLight is not { } before) return;
        var outer = Math.Clamp((float)_state.LightOuterCone.Peek, 1f, 89f);
        var inner = Math.Clamp((float)_state.LightInnerCone.Peek, 0.5f, outer);
        LightTimeCurve? curve = _state.LightUseTimeCurve.Peek
            ? new LightTimeCurve(
                (float)_state.LightStartHour.Peek,
                (float)_state.LightEndHour.Peek,
                (float)_state.LightFadeHours.Peek)
            : null;
        var after = before with
        {
            Name = _state.LightName.Peek.Trim() is { Length: > 0 } name ? name : before.Name,
            Type = _state.LightType.Peek,
            Position = new Vector3(
                (float)(_state.LightPosX.Peek ?? before.Position.X),
                (float)(_state.LightPosY.Peek ?? before.Position.Y),
                (float)(_state.LightPosZ.Peek ?? before.Position.Z)),
            Rotation = new Vector3(
                (float)(_state.LightRotX.Peek ?? before.Rotation.X),
                (float)(_state.LightRotY.Peek ?? before.Rotation.Y),
                (float)(_state.LightRotZ.Peek ?? before.Rotation.Z)),
            Color = _state.LightColor.Peek,
            Intensity = MathF.Max(0f, (float)_state.LightIntensity.Peek),
            Radius = MathF.Max(0.25f, (float)_state.LightRadius.Peek),
            InnerConeDegrees = inner,
            OuterConeDegrees = outer,
            NightOnly = _state.LightNightOnly.Peek,
            TimeCurve = curve,
            Enabled = _state.LightEnabled.Peek,
            Tags = ParseTags(_state.LightTags.Peek)
        };
        if (after == before) return;
        var idx = ActiveLevel.Lights.FindIndex(l => l.Id == before.Id);
        _runtime.UpdateLight(after);
        RecordPrefabOverrideIfLinked(after);
        _undo.Push(new LightEditCommand(_runtime, before, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedLight()
    {
        if (SelectedLight is not { } before) return;
        var removed = _runtime.RemoveLight(before.Id, out var idx);
        if (removed is null) return;
        _selectedLightId = null;
        _undo.Push(new LightEditCommand(_runtime, removed, null, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Deleted {removed.Name}";
    }

    private bool PickLight(Vector3 origin, Vector3 direction, out Guid id)
    {
        id = Guid.Empty;
        var bestDist = float.MaxValue;
        var view = CurrentView();
        foreach (var l in ActiveLevel.Lights)
            if (HitsLightMarker(l.Position, origin, direction, view, ref bestDist))
                id = l.Id;
        return id != Guid.Empty;
    }

    // Whether the ray meets the marker of a light at position, closer than nearest, which becomes its distance.
    private static bool HitsLightMarker(Vector3 position, Vector3 origin, Vector3 direction, in GizmoView view, ref float nearest)
    {
        var t = Vector3.Dot(position - origin, direction);
        if (t <= 0f || t >= nearest) return false;
        var closest = origin + direction * t;
        var pickRadius = MathF.Max(0.45f, view.WorldPerPixel(position) * 16f);
        if ((closest - position).LengthSquared > pickRadius * pickRadius) return false;
        nearest = t;
        return true;
    }

    // --- Volumes ---

    private void PlaceVolumeAt(Vector3 worldPos, LevelVolumeKind kind)
    {
        var n = ActiveLevel.Volumes.Count + 1;
        var volume = new LevelVolume
        {
            Name = $"{kind} {n}",
            Kind = kind,
            Shape = LevelVolumeShape.Box,
            Position = worldPos,
            Extents = new Vector3(4f, 3f, 4f)
        };
        _runtime.AddVolume(volume);
        var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == volume.Id);
        _undo.Push(new VolumeEditCommand(_runtime, null, volume, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SelectVolume(volume.Id);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Placed {volume.Name}";
    }

    private void ApplyVolumeFromUi()
    {
        if (SelectedVolume is not { } before) return;
        var nextShape = _state.VolumeShape.Peek;
        var nextExtents = new Vector3(
            MathF.Max(0.25f, (float)(_state.VolumeExtX.Peek ?? before.Extents.X)),
            MathF.Max(0.25f, (float)(_state.VolumeExtY.Peek ?? before.Extents.Y)),
            MathF.Max(0.25f, (float)(_state.VolumeExtZ.Peek ?? before.Extents.Z)));
        var nextPolygon = before.Polygon;
        if (nextShape == LevelVolumeShape.Polygon && nextPolygon.Count < 3)
        {
            var hx = nextExtents.X;
            var hz = nextExtents.Z;
            nextPolygon = [new Vector2(-hx, -hz), new Vector2(hx, -hz), new Vector2(hx, hz), new Vector2(-hx, hz)];
        }
        var after = before with
        {
            Name = _state.VolumeName.Peek.Trim() is { Length: > 0 } name ? name : before.Name,
            Kind = _state.VolumeKind.Peek,
            Shape = nextShape,
            Position = new Vector3(
                (float)(_state.VolumePosX.Peek ?? before.Position.X),
                (float)(_state.VolumePosY.Peek ?? before.Position.Y),
                (float)(_state.VolumePosZ.Peek ?? before.Position.Z)),
            Rotation = new Vector3(
                (float)(_state.VolumeRotX.Peek ?? before.Rotation.X),
                (float)(_state.VolumeRotY.Peek ?? before.Rotation.Y),
                (float)(_state.VolumeRotZ.Peek ?? before.Rotation.Z)),
            Extents = nextExtents,
            Polygon = nextPolygon,
            Tags = ParseTags(_state.VolumeTags.Peek)
        };
        if (after == before) return;
        var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == before.Id);
        _runtime.UpdateVolume(after);
        RecordPrefabOverrideIfLinked(after);
        _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
    }

    private void EditVolumeProperty(string? oldKey, string? newKey, string value)
    {
        if (SelectedVolume is not { } before) return;
        var props = new Dictionary<string, JsonElement>(before.Properties);
        if (oldKey is not null) props.Remove(oldKey);
        if (newKey?.Trim() is { Length: > 0 } key)
        {
            JsonElement element;
            try
            {
                using var doc = JsonDocument.Parse(value);
                element = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                element = JsonSerializer.SerializeToElement(value);
            }
            props[key] = element;
        }
        var after = before with { Properties = props };
        var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == before.Id);
        _runtime.UpdateVolume(after);
        RecordPrefabOverrideIfLinked(after);
        _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedVolume()
    {
        if (SelectedVolume is not { } before) return;
        var removed = _runtime.RemoveVolume(before.Id, out var idx);
        if (removed is null) return;
        _selectedVolumeId = null;
        _undo.Push(new VolumeEditCommand(_runtime, removed, null, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Deleted {removed.Name}";
    }

    private bool PickVolume(Vector3 origin, Vector3 direction, out Guid id)
    {
        id = Guid.Empty;
        var bestT = float.MaxValue;
        foreach (var v in ActiveLevel.Volumes)
        {
            if (IntersectVolumeRay(v, origin, direction, out var t) && t < bestT)
            {
                bestT = t;
                id = v.Id;
            }
        }
        return id != Guid.Empty;
    }

    private static bool IntersectVolumeRay(LevelVolume volume, Vector3 origin, Vector3 dir, out float tHit)
    {
        tHit = 0f;
        var relOrigin = origin - volume.Position;
        if (volume.Shape == LevelVolumeShape.Sphere)
        {
            var r = MathF.Max(0.1f, volume.Extents.X);
            var b = Vector3.Dot(relOrigin, dir);
            var c = Vector3.Dot(relOrigin, relOrigin) - r * r;
            var disc = b * b - c;
            if (disc < 0f) return false;
            var t = -b - MathF.Sqrt(disc);
            if (t < 0f) t = -b + MathF.Sqrt(disc);
            if (t < 0f) return false;
            tHit = t;
            return true;
        }

        var rot = volume.BuildRotationMatrix3();
        var lo = new Vector3(Vector3.Dot(relOrigin, rot.Row0), Vector3.Dot(relOrigin, rot.Row1), Vector3.Dot(relOrigin, rot.Row2));
        var ld = new Vector3(Vector3.Dot(dir, rot.Row0), Vector3.Dot(dir, rot.Row1), Vector3.Dot(dir, rot.Row2));
        var tMin = 0f;
        var tMax = 600f;
        for (var a = 0; a < 3; a++)
        {
            var ext = volume.Extents[a];
            if (MathF.Abs(ld[a]) < 1e-6f)
            {
                if (MathF.Abs(lo[a]) > ext) return false;
            }
            else
            {
                var inv = 1f / ld[a];
                var t0 = (-ext - lo[a]) * inv;
                var t1 = (ext - lo[a]) * inv;
                if (t0 > t1) (t0, t1) = (t1, t0);
                tMin = MathF.Max(tMin, t0);
                tMax = MathF.Min(tMax, t1);
                if (tMin > tMax) return false;
            }
        }
        tHit = tMin;
        return true;
    }

    // --- Spawns ---

    private void DropSpawnAtCamera()
    {
        var idx = _selectedSpawnIndex >= 0 && _selectedSpawnIndex < ActiveLevel.Spawns.Count ? _selectedSpawnIndex : 0;
        if (ActiveLevel.Spawns.Count == 0)
        {
            AddSpawnAtCamera();
            return;
        }
        var before = ActiveLevel.Spawns[idx];
        var after = before with
        {
            Position = _editorCamera.Position.Xz,
            Yaw = _editorCamera.Yaw,
            Pitch = _editorCamera.Pitch
        };
        ActiveLevel.Spawns[idx] = after;
        _undo.Push(new SpawnEditCommand(ActiveLevel, before, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SelectSpawn(idx);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Dropped '{after.Name}' at camera";
    }

    private void AddSpawnAtCamera()
    {
        var n = ActiveLevel.Spawns.Count + 1;
        var id = $"spawn_{n}";
        while (ActiveLevel.Spawns.Any(s => string.Equals(s.Id, id, StringComparison.Ordinal)))
            id = $"spawn_{++n}";
        var spawn = new LevelSpawn(_editorCamera.Position.Xz, _editorCamera.Yaw, _editorCamera.Pitch)
        {
            Id = id,
            Name = $"Spawn {n}",
            Tags = ["player"]
        };
        var idx = ActiveLevel.Spawns.Count;
        ActiveLevel.Spawns.Add(spawn);
        _undo.Push(new SpawnEditCommand(ActiveLevel, null, spawn, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SelectSpawn(idx);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Added '{spawn.Name}' at camera";
    }

    private void JumpToSelectedSpawn()
    {
        var idx = _selectedSpawnIndex >= 0 && _selectedSpawnIndex < ActiveLevel.Spawns.Count ? _selectedSpawnIndex : 0;
        if (idx >= ActiveLevel.Spawns.Count) return;
        StopWalking();
        _editorCamera.JumpToSpawn(ActiveLevel.Spawns[idx], _runtime.World);
        _state.StatusMessage.Value = $"Jumped to '{ActiveLevel.Spawns[idx].Name}'";
    }

    private void ApplySpawnFromUi()
    {
        if (SelectedSpawn is not { } before) return;
        var idx = _selectedSpawnIndex;
        var id = _state.SpawnId.Peek.Trim();
        if (id.Length == 0 || ActiveLevel.Spawns.Where((_, i) => i != idx).Any(s => s.Id == id))
            id = before.Id;
        var after = before with
        {
            Id = id,
            Name = _state.SpawnName.Peek.Trim() is { Length: > 0 } name ? name : before.Name,
            Tags = ParseTags(_state.SpawnTags.Peek),
            Position = new Vector2(
                (float)(_state.SpawnPosX.Peek ?? before.Position.X),
                (float)(_state.SpawnPosZ.Peek ?? before.Position.Y)),
            Yaw = (float)(_state.SpawnYaw.Peek ?? before.Yaw),
            Pitch = Math.Clamp((float)(_state.SpawnPitch.Peek ?? before.Pitch), -89f, 89f)
        };
        if (after == before) return;
        ActiveLevel.Spawns[idx] = after;
        _undo.Push(new SpawnEditCommand(ActiveLevel, before, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedSpawn()
    {
        if (SelectedSpawn is not { } before || ActiveLevel.Spawns.Count <= 1)
        {
            _state.StatusMessage.Value = "A level must keep at least one spawn";
            return;
        }
        var idx = _selectedSpawnIndex;
        ActiveLevel.Spawns.RemoveAt(idx);
        _selectedSpawnIndex = Math.Min(idx, ActiveLevel.Spawns.Count - 1);
        _undo.Push(new SpawnEditCommand(ActiveLevel, before, null, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Deleted spawn '{before.Name}'";
    }

    private bool PickSpawn(Vector3 origin, Vector3 direction, out int index)
    {
        index = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < ActiveLevel.Spawns.Count; i++)
        {
            var sp = ActiveLevel.Spawns[i];
            var ground = _runtime.World.HeightAt(sp.Position.X, sp.Position.Y);
            var center = new Vector3(sp.Position.X, ground + 0.9f, sp.Position.Y);
            var t = Vector3.Dot(center - origin, direction);
            if (t <= 0f || t >= bestDist) continue;
            var closest = origin + direction * t;
            if ((closest - center).LengthSquared <= 0.85f * 0.85f)
            {
                bestDist = t;
                index = i;
            }
        }
        return index >= 0;
    }

    // --- Prefabs ---

    private void PromptCreatePrefab()
    {
        var objects = TransformSet();
        var lights = new List<LevelLight>();
        if (SelectedLight is { } sl) lights.Add(sl);
        var volumes = new List<LevelVolume>();
        if (SelectedVolume is { } sv) volumes.Add(sv);
        if (objects.Count == 0 && lights.Count == 0 && volumes.Count == 0)
        {
            _state.StatusMessage.Value = "Select an object, light, or volume first to create a prefab";
            return;
        }

        var defaultName = objects.Count > 0 ? objects[0].Name
            : lights.Count > 0 ? lights[0].Name : volumes[0].Name;
        EditorDialogs.ShowTextPrompt(_ui, _overlay, "Create Prefab", "Name:", defaultName, "Create", name =>
        {
            CreatePrefabFromSelection(name, objects, lights, volumes);
        });
    }

    private void CreatePrefabFromSelection(
        string name,
        IReadOnlyList<LevelObject> objects,
        IReadOnlyList<LevelLight> lights,
        IReadOnlyList<LevelVolume> volumes)
    {
        var slug = SanitizeFolderName(name).ToLowerInvariant().Replace(' ', '_');
        var relPath = $"{LevelPrefab.PrefabsDirName}/{slug}{LevelPrefab.FileExtension}";
        var fullPath = Path.Combine(_objects.GetAssetsRoot(ActiveLevel), relPath);
        var before = PrefabStateCommand.Capture(ActiveLevel, fullPath);
        var (prefab, pivot) = LevelPrefab.CreateFromSelection(name, objects, lights, volumes);
        LevelPrefab.Save(prefab, fullPath);

        // Link the source selection to a prefab instance so subsequent edits track overrides.
        var instance = new LevelPrefabInstance
        {
            Id = Guid.NewGuid(),
            PrefabPath = relPath,
            Name = prefab.Name,
            Position = pivot
        };
        ActiveLevel.PrefabInstances.Add(instance);
        for (var i = 0; i < objects.Count; i++)
        {
            var linked = objects[i] with { PrefabInstanceId = instance.Id, PrefabMemberId = prefab.Objects[i].LocalId, SplineLink = null };
            _runtime.UpdateObject(linked);
        }
        for (var i = 0; i < lights.Count; i++)
        {
            var linked = lights[i] with { PrefabInstanceId = instance.Id, PrefabMemberId = prefab.Lights[i].LocalId };
            _runtime.UpdateLight(linked);
        }
        for (var i = 0; i < volumes.Count; i++)
        {
            var linked = volumes[i] with { PrefabInstanceId = instance.Id, PrefabMemberId = prefab.Volumes[i].LocalId };
            _runtime.UpdateVolume(linked);
        }

        var after = PrefabStateCommand.Capture(ActiveLevel, fullPath);
        _undo.Push(new PrefabStateCommand(_runtime, $"Create prefab {prefab.Name}", before, after, OnPrefabStateApplied));

        _state.ActivePlacePrefab.Value = relPath;
        OnPrefabStateApplied();
        _state.StatusMessage.Value = $"Saved prefab '{relPath}'";
    }

    private void OnPrefabStateApplied()
    {
        SyncPhase3Ui();
        SyncSelectionUi();
        SyncUndoAndChunksUi();
        RefreshContentBrowser();
    }

    private void PlacePrefabAt(string prefabPath, Vector3 worldPos)
    {
        try
        {
            var inst = _runtime.InstantiatePrefab(prefabPath, worldPos);
            _undo.Push(new PrefabInstanceCommand(_runtime, inst, () =>
            {
                SyncPhase3Ui();
                SyncSelectionUi();
                SyncUndoAndChunksUi();
            }));
            // The top ones take everything under them along when they're moved.
            if (inst.Objects.Count > 0) SetSelection(inst.Objects.Where(o => o.ParentId is null).Select(o => o.Id));
            else if (inst.Lights.Count > 0) SelectLight(inst.Lights[0].Id);
            else if (inst.Volumes.Count > 0) SelectVolume(inst.Volumes[0].Id);
            SyncPhase3Ui();
            SyncUndoAndChunksUi();
            _state.StatusMessage.Value = $"Placed prefab '{inst.Instance.Name}'";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            Logger.Error(ex, "Failed to place prefab '{Path}'", prefabPath);
            _state.StatusMessage.Value = $"Prefab error: {ex.Message}";
        }
    }

    private void RecordPrefabOverrideIfLinked(LevelObject updated)
    {
        if (updated.PrefabInstanceId is not { } instId || ActiveLevel.FindPrefabInstance(instId) is not { } inst) return;
        try
        {
            var prefab = _runtime.LoadPrefab(inst.PrefabPath);
            prefab.RecordObjectOverride(inst, updated);
            SyncSelectedPrefabInfo();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { }
    }

    private void RecordPrefabOverrideIfLinked(LevelLight updated)
    {
        if (updated.PrefabInstanceId is not { } instId || ActiveLevel.FindPrefabInstance(instId) is not { } inst) return;
        try
        {
            var prefab = _runtime.LoadPrefab(inst.PrefabPath);
            prefab.RecordLightOverride(inst, updated);
            SyncSelectedPrefabInfo();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { }
    }

    private void RecordPrefabOverrideIfLinked(LevelVolume updated)
    {
        if (updated.PrefabInstanceId is not { } instId || ActiveLevel.FindPrefabInstance(instId) is not { } inst) return;
        try
        {
            var prefab = _runtime.LoadPrefab(inst.PrefabPath);
            prefab.RecordVolumeOverride(inst, updated);
            SyncSelectedPrefabInfo();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { }
    }

    private void ApplySelectedInstanceToPrefab()
    {
        var instId = ActiveObject?.PrefabInstanceId ?? SelectedLight?.PrefabInstanceId ?? SelectedVolume?.PrefabInstanceId;
        if (instId is not { } id || ActiveLevel.FindPrefabInstance(id) is not { } inst) return;
        try
        {
            var fullPath = _runtime.ResolveAsset(inst.PrefabPath);
            var before = PrefabStateCommand.Capture(ActiveLevel, fullPath);
            var (updatedPrefab, applied, joined) = _runtime.LoadPrefab(inst.PrefabPath).UpdateFromInstance(ActiveLevel, inst);
            LevelPrefab.Save(updatedPrefab, fullPath);
            ActiveLevel.PrefabInstances[ActiveLevel.PrefabInstances.FindIndex(p => p.Id == id)] = applied;
            foreach (var obj in joined) _runtime.UpdateObject(obj);
            var count = LevelPrefab.PropagateToLevel(ActiveLevel, inst.PrefabPath, updatedPrefab, _runtime);
            var after = PrefabStateCommand.Capture(ActiveLevel, fullPath);
            _undo.Push(new PrefabStateCommand(_runtime, $"Apply prefab {inst.Name}", before, after, OnPrefabStateApplied));
            OnPrefabStateApplied();
            _state.StatusMessage.Value = $"Updated prefab '{inst.Name}' across {count} instance(s)";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            _state.StatusMessage.Value = $"Apply prefab failed: {ex.Message}";
        }
    }

    private void RevertSelectedPrefabOverrides()
    {
        var instId = ActiveObject?.PrefabInstanceId ?? SelectedLight?.PrefabInstanceId ?? SelectedVolume?.PrefabInstanceId;
        if (instId is not { } id || ActiveLevel.FindPrefabInstance(id) is not { } inst) return;
        try
        {
            var before = PrefabStateCommand.Capture(ActiveLevel);
            var prefab = _runtime.LoadPrefab(inst.PrefabPath);
            inst.Overrides.Clear();
            LevelPrefab.PropagateToLevel(ActiveLevel, inst.PrefabPath, prefab, _runtime);
            var after = PrefabStateCommand.Capture(ActiveLevel);
            _undo.Push(new PrefabStateCommand(_runtime, $"Revert prefab {inst.Name}", before, after, OnPrefabStateApplied));
            OnPrefabStateApplied();
            _state.StatusMessage.Value = $"Reverted overrides on '{inst.Name}'";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            _state.StatusMessage.Value = $"Revert failed: {ex.Message}";
        }
    }

    private void UnpackSelectedPrefab()
    {
        var instId = ActiveObject?.PrefabInstanceId ?? SelectedLight?.PrefabInstanceId ?? SelectedVolume?.PrefabInstanceId;
        if (instId is not { } id || ActiveLevel.FindPrefabInstance(id) is not { } inst) return;
        var before = PrefabStateCommand.Capture(ActiveLevel);
        foreach (var o in ActiveLevel.Objects.Where(x => x.PrefabInstanceId == id).ToArray())
            _runtime.UpdateObject(o with { PrefabInstanceId = null, PrefabMemberId = null });
        foreach (var l in ActiveLevel.Lights.Where(x => x.PrefabInstanceId == id).ToArray())
            _runtime.UpdateLight(l with { PrefabInstanceId = null, PrefabMemberId = null });
        foreach (var v in ActiveLevel.Volumes.Where(x => x.PrefabInstanceId == id).ToArray())
            _runtime.UpdateVolume(v with { PrefabInstanceId = null, PrefabMemberId = null });
        ActiveLevel.PrefabInstances.RemoveAll(p => p.Id == id);
        var after = PrefabStateCommand.Capture(ActiveLevel);
        _undo.Push(new PrefabStateCommand(_runtime, $"Unpack prefab {inst.Name}", before, after, OnPrefabStateApplied));
        OnPrefabStateApplied();
        _state.StatusMessage.Value = $"Unpacked prefab '{inst.Name}'";
    }

    // --- Expanded Environment ---

    private void ApplyExpandedEnvironmentFromUi()
    {
        var dayLen = _state.DayPlaying.Peek ? (float)Math.Clamp(_state.DayLengthMinutes.Peek, 0.25, 1440.0) : 0f;
        var year = Math.Clamp((int)Math.Round(_state.EnvYear.Peek ?? ActiveLevel.Environment.Year), 1900, 2200);
        float? moonAge = _state.MoonAgeAuto.Peek
            ? null
            : Math.Clamp((float)_state.MoonAge.Peek, 0f, Ephemeris.SynodicMonth - 0.01f);
        EditEnvironment(ActiveLevel.Environment with
        {
            Time = (float)Math.Clamp(_state.TimeOfDay.Peek, 0.0, 23.999),
            Season = Seasons.Wrap((float)_state.Season.Peek),
            Year = year,
            DayLengthMinutes = dayLen,
            MoonAge = moonAge,
            FollowCalendar = _state.FollowCalendar.Peek,
            NightSkyBrightness = (float)Math.Clamp(_state.NightSkyBrightness.Peek, 0.0, 2.0),
            PrecipitationAmount = (float)Math.Clamp(_state.PrecipitationAmount.Peek, 0.0, 1.0),
            FallingLeafAmount = (float)Math.Clamp(_state.FallingLeafAmount.Peek, 0.0, 1.0),
            WindDirectionDeg = (float)_state.WindDirectionDeg.Peek,
            WindStrength = (float)Math.Clamp(_state.WindStrength.Peek, 0.0, 5.0),
            HazeDensity = (float)Math.Clamp(_state.HazeDensity.Peek, 0.0, 0.05),
            HazeHeightFalloff = (float)Math.Clamp(_state.HazeHeightFalloff.Peek, 0.001, 1.0),
            CloudCoverage = (float)Math.Clamp(_state.CloudCoverage.Peek, 0.0, 1.0),
            CloudDensity = (float)Math.Clamp(_state.CloudDensity.Peek, 0.0, 2.0),
            CloudShadowStrength = (float)Math.Clamp(_state.CloudShadowStrength.Peek, 0.0, 1.0),
            SkyIntensity = (float)Math.Clamp(_state.SkyIntensity.Peek, 0.25, 2.0),
            MieAnisotropy = (float)Math.Clamp(_state.MieAnisotropy.Peek, 0.6, 0.9),
            AutoExposure = _state.AutoExposure.Peek,
            ExposureEv = (float)Math.Clamp(_state.ExposureEv.Peek, -2.0, 2.0),
            NightVision = _state.NightVision.Peek,
            BloomIntensity = (float)Math.Clamp(_state.BloomIntensity.Peek, 0.0, 2.0),
            BloomThreshold = (float)Math.Clamp(_state.BloomThreshold.Peek, 0.5, 4.0)
        });
    }

    // --- Phase 3 3D Gizmos & Overlay Drawing ---

    private void DrawPhase3Overlays()
    {
        DrawLightsOverlay();
        DrawLightEmittersOverlay();
        DrawVolumesOverlay();
        DrawAudioEmittersOverlay();
        DrawWaterBodiesOverlay();
    }

    private void DrawLightsOverlay()
    {
        var sunAlt = Ephemeris.Altitude(_runtime.DayNight.Sky.TowardSun);
        var timeOfDay = _runtime.DayNight.TimeOfDay;
        foreach (var light in ActiveLevel.Lights)
        {
            var selected = light.Id == _selectedLightId;
            var col = DrawLightMarker(light.Position, light.Direction, light.Type, light.Radius, light.InnerConeDegrees,
                light.OuterConeDegrees, light.Color, lit: light.EvaluateIntensity(timeOfDay, sunAlt) > 1e-3f, selected);
            if (selected && light.Type != LevelLightType.Spot)
                _debug.WireSphere(light.Position, light.Radius, col with { W = 0.55f }, DebugDepth.Tested, 1.5f);
        }
    }

    // A light's bulb and, for a spot, its cone. Returns the colour it's drawn in.
    private Vector4 DrawLightMarker(Vector3 position, Vector3 direction, LevelLightType type, float radius,
        float innerCone, float outerCone, Vector3 color, bool lit, bool selected)
    {
        var display = LinearToDisplay(color);
        var col = new Vector4(display.X, display.Y, display.Z, lit ? 1f : 0.35f);

        // Bright bulb marker
        var core = selected ? 0.35f : 0.24f;
        _debug.WireSphere(position, core, selected ? ActiveColor : col, DebugDepth.OnTop, selected ? 2.5f : 1.5f);
        DrawCross(position, core * 1.4f, col);
        if (type != LevelLightType.Spot) return col;

        var previewDist = selected ? radius : MathF.Min(radius, 4f);
        var tip = position + direction * previewDist;
        var outerR = previewDist * MathF.Tan(MathHelper.DegreesToRadians(Math.Clamp(outerCone, 1f, 85f)));
        _debug.Cone(tip, position, outerR, col with { W = selected ? 0.85f : 0.45f }, solid: false);
        if (selected)
        {
            var innerR = previewDist * MathF.Tan(MathHelper.DegreesToRadians(Math.Clamp(innerCone, 0.5f, 85f)));
            _debug.Cone(tip, position, innerR, ActiveColor with { W = 0.7f }, solid: false);
            _debug.Arrow(position, position + direction * MathF.Min(3f, previewDist), ActiveColor, 0.35f, 0.12f);
        }
        return col;
    }

    private void DrawVolumesOverlay()
    {
        var view = CurrentView();
        foreach (var vol in ActiveLevel.Volumes)
        {
            var selected = vol.Id == _selectedVolumeId;
            var baseCol = VolumeKindColor(vol.Kind);
            var wireCol = selected ? ActiveColor : baseCol;
            var fillCol = baseCol with { W = selected ? 0.14f : 0.07f };

            if (vol.Shape == LevelVolumeShape.Sphere)
            {
                _debug.WireSphere(vol.Position, vol.Extents.X, wireCol, DebugDepth.Tested, selected ? 2.5f : 1.5f);
            }
            else if (vol.Shape == LevelVolumeShape.Polygon && vol.Polygon.Count >= 3)
            {
                DrawPolygonVolume(vol, wireCol, selected ? 2f : 1.5f);
            }
            else
            {
                var world = vol.BuildWorldMatrix();
                _debug.WireBox(world, -vol.Extents, vol.Extents, wireCol, DebugDepth.Tested, selected ? 2.5f : 1.5f);
                _debug.SolidBox(world, -vol.Extents, vol.Extents, fillCol, DebugDepth.Tested);
            }

            if (selected)
                _volumeResize.Draw(_debug, view, vol);
        }
    }

    private void DrawPolygonVolume(LevelVolume vol, Vector4 wireCol, float width)
    {
        var world = vol.BuildWorldMatrix();
        var n = vol.Polygon.Count;
        Span<Vector3> bot = n <= 64 ? stackalloc Vector3[n] : new Vector3[n];
        Span<Vector3> top = n <= 64 ? stackalloc Vector3[n] : new Vector3[n];
        for (var i = 0; i < n; i++)
        {
            bot[i] = Vector3.TransformPosition(new Vector3(vol.Polygon[i].X, -vol.Extents.Y, vol.Polygon[i].Y), world);
            top[i] = Vector3.TransformPosition(new Vector3(vol.Polygon[i].X, vol.Extents.Y, vol.Polygon[i].Y), world);
            _debug.Line(bot[i], top[i], wireCol, width: width);
        }
        _debug.Polyline(bot, wireCol, closed: true, width: width);
        _debug.Polyline(top, wireCol, closed: true, width: width);
    }

    private static Vector4 VolumeKindColor(LevelVolumeKind kind) => kind switch
    {
        LevelVolumeKind.Trigger => new Vector4(0.30f, 0.92f, 0.45f, 0.90f),
        LevelVolumeKind.Blocker => new Vector4(0.95f, 0.35f, 0.30f, 0.90f),
        LevelVolumeKind.Audio => new Vector4(0.75f, 0.45f, 0.98f, 0.90f),
        LevelVolumeKind.Fog => new Vector4(0.45f, 0.85f, 0.95f, 0.90f),
        LevelVolumeKind.VegetationExclusion => new Vector4(0.25f, 0.95f, 0.80f, 0.90f),
        LevelVolumeKind.PostProcess => new Vector4(0.98f, 0.78f, 0.25f, 0.90f),
        _ => new Vector4(0.8f, 0.8f, 0.8f, 0.9f)
    };

    private static Vector3 LinearToDisplay(Vector3 linear) => new(
        MathF.Pow(Math.Clamp(linear.X, 0f, 1f), 1f / 2.2f),
        MathF.Pow(Math.Clamp(linear.Y, 0f, 1f), 1f / 2.2f),
        MathF.Pow(Math.Clamp(linear.Z, 0f, 1f), 1f / 2.2f));

    // --- Phase 3 Gizmo Transform Integration ---

    private bool TryGetPhase3GizmoFrame(out Vector3 origin, out Matrix3 axes)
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

    private void BeginPhase3GizmoDrag()
    {
        _dragLightStart = SelectedLight;
        _dragVolumeStart = SelectedVolume;
        _dragAudioStart = SelectedAudioEmitter;
        _dragWaterStart = SelectedWaterBody;
        _dragSpawnStart = SelectedSpawn;
        _dragSpawnIndex = _selectedSpawnIndex;
        if (TryGetPhase3GizmoFrame(out var pivot, out var axes))
        {
            _dragPivot = pivot;
            _dragAxes = axes;
        }
    }

    private bool IsPhase3GizmoDragging =>
        _dragLightStart is not null || _dragVolumeStart is not null || _dragAudioStart is not null
        || _dragWaterStart is not null || _dragSpawnStart.HasValue;

    private void ContinuePhase3GizmoDrag(Vector3 rayOrigin, Vector3 rayDir)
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

    private void EndPhase3GizmoDrag()
    {
        _gizmo.End();
        if (_dragLightStart is { } ls)
        {
            _dragLightStart = null;
            if (ActiveLevel.FindLight(ls.Id) is { } after && after != ls)
            {
                RecordPrefabOverrideIfLinked(after);
                var idx = ActiveLevel.Lights.FindIndex(l => l.Id == ls.Id);
                _undo.Push(new LightEditCommand(_runtime, ls, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragVolumeStart is { } vs)
        {
            _dragVolumeStart = null;
            if (ActiveLevel.FindVolume(vs.Id) is { } after && after != vs)
            {
                RecordPrefabOverrideIfLinked(after);
                var idx = ActiveLevel.Volumes.FindIndex(v => v.Id == vs.Id);
                _undo.Push(new VolumeEditCommand(_runtime, vs, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragAudioStart is { } aes)
        {
            _dragAudioStart = null;
            if (ActiveLevel.FindAudioEmitter(aes.Id) is { } after && after != aes)
            {
                var idx = ActiveLevel.AudioEmitters.FindIndex(e => e.Id == aes.Id);
                _undo.Push(new AudioEmitterEditCommand(_runtime, aes, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragWaterStart is { } ws)
        {
            _dragWaterStart = null;
            if (ActiveLevel.FindWaterBody(ws.Id) is { } after && after != ws)
            {
                var idx = ActiveLevel.WaterBodies.FindIndex(w => w.Id == ws.Id);
                _undo.Push(new WaterBodyEditCommand(_runtime, ws, after, idx, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
            }
        }
        else if (_dragSpawnStart is { } ss && _dragSpawnIndex >= 0 && _dragSpawnIndex < ActiveLevel.Spawns.Count)
        {
            _dragSpawnStart = null;
            var after = ActiveLevel.Spawns[_dragSpawnIndex];
            if (after != ss)
                _undo.Push(new SpawnEditCommand(ActiveLevel, ss, after, _dragSpawnIndex, () => { SyncPhase3Ui(); SyncUndoAndChunksUi(); }));
        }
        SyncPhase3Ui();
        SyncUndoAndChunksUi();
    }

    private bool DeleteSelectedPhase3Entity()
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
