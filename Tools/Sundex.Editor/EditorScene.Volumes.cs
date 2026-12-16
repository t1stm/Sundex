using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Volume authoring: placing, Inspector editing, custom properties, picking, resize handles and the viewport overlay.
public sealed partial class EditorScene
{
    private readonly VolumeResizeGizmo _volumeResize = new();
    private Guid? _selectedVolumeId;
    private LevelVolume? _dragVolumeStart;

    private LevelVolume? SelectedVolume => _selectedVolumeId is { } id ? ActiveLevel.FindVolume(id) : null;

    private void WireVolumeCallbacks()
    {
        _state.OnAddVolume = kind =>
        {
            PlaceVolumeAt(AddTarget(3f, 8f), kind);
        };
        _state.OnSelectVolume = id => SelectVolume(id);
        _state.OnVolumeChanged = ApplyVolumeFromUi;
        _state.OnDeleteSelectedVolume = DeleteSelectedVolume;
        _state.OnVolumePropertyEdit = EditVolumeProperty;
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
        SyncMarkersUi();
        RefreshOutliner();
    }

    private void SyncVolumesUi()
    {
        var volRows = new List<VolumeRow>(ActiveLevel.Volumes.Count);
        foreach (var v in ActiveLevel.Volumes)
            volRows.Add(new VolumeRow(v.Id, v.Name, v.Kind.ToString().ToLowerInvariant(), v.Id == _selectedVolumeId));
        _state.VolumeRows.Value = volRows;
        _state.SyncSelectedVolume(SelectedVolume);
    }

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
        _undo.Push(new VolumeEditCommand(_runtime, null, volume, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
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
        _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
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
        _undo.Push(new VolumeEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedVolume()
    {
        if (SelectedVolume is not { } before) return;
        var removed = _runtime.RemoveVolume(before.Id, out var idx);
        if (removed is null) return;
        _selectedVolumeId = null;
        _undo.Push(new VolumeEditCommand(_runtime, removed, null, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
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
}
