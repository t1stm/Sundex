using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Point and spot light authoring: placing, Inspector editing, picking and the light markers in the viewport.
public sealed partial class EditorScene
{
    private Guid? _selectedLightId;
    private LevelLight? _dragLightStart;

    private LevelLight? SelectedLight => _selectedLightId is { } id ? ActiveLevel.FindLight(id) : null;

    private void WireLightCallbacks()
    {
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
        SyncMarkersUi();
        RefreshOutliner();
    }

    private void SyncLightsUi()
    {
        var lightRows = new List<LightRow>(ActiveLevel.Lights.Count);
        foreach (var l in ActiveLevel.Lights)
            lightRows.Add(new LightRow(l.Id, l.Name, l.Type == LevelLightType.Spot ? "spot" : "point",
                l.Id == _selectedLightId, l.Enabled));
        _state.LightRows.Value = lightRows;
        _state.SyncSelectedLight(SelectedLight);
    }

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
        _undo.Push(new LightEditCommand(_runtime, null, light, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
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
        _undo.Push(new LightEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedLight()
    {
        if (SelectedLight is not { } before) return;
        var removed = _runtime.RemoveLight(before.Id, out var idx);
        if (removed is null) return;
        _selectedLightId = null;
        _undo.Push(new LightEditCommand(_runtime, removed, null, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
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
        _debug.WireSphere(position, core, selected ? ActiveColor : col, DebugDepth.OnTop, selected ? 2.5f : 1.5f, MarkerSegments);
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

    private static Vector3 LinearToDisplay(Vector3 linear) => new(
        MathF.Pow(Math.Clamp(linear.X, 0f, 1f), 1f / 2.2f),
        MathF.Pow(Math.Clamp(linear.Y, 0f, 1f), 1f / 2.2f),
        MathF.Pow(Math.Clamp(linear.Z, 0f, 1f), 1f / 2.2f));
}
