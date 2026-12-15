using System.Globalization;
using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Selection, the inspector, the outliner, and edits of several objects at once.
public sealed partial class EditorScene
{
    private const long DoubleClickMs = 400;

    private readonly List<Guid> _selection = [];
    private readonly HashSet<Guid> _hidden = [];
    private readonly HashSet<Guid> _locked = [];
    private List<LevelObject> _clipboard = [];
    private Guid _lastRowClick;
    private long _lastRowClickTime;

    private Guid? ActiveId => _selection.Count > 0 ? _selection[^1] : null;
    private LevelObject? ActiveObject => ActiveId is { } id ? _runtime.FindObject(id)?.Data : null;

    private void WireObjectCallbacks()
    {
        _state.OnInspectorField = ApplyInspectorField;
        _state.OnOutlinerClick = ClickOutlinerRow;
        _state.OnToggleHidden = ToggleHidden;
        _state.OnToggleLocked = id =>
        {
            if (!_locked.Remove(id)) _locked.Add(id);
            RefreshOutliner();
        };
        _state.OnSpawnClick = index =>
        {
            if (index < 0 || index >= ActiveLevel.Spawns.Count) return;
            StopWalking();
            _editorCamera.JumpToSpawn(ActiveLevel.Spawns[index], _runtime.World);
        };
        _state.OnOutlinerFilterChanged = RefreshOutliner;
        _state.OnFrameSelection = FrameSelection;
        _state.OnDropToGround = DropSelectionToGround;
        _state.OnDuplicate = DuplicateSelection;
        _state.OnGroup = GroupSelection;
        _state.OnUngroup = UngroupSelection;
        _state.OnToggleWalk = () =>
        {
            if (_walk is null) StartWalking();
            else StopWalking();
        };
        _state.OnToggleSimulate = () => Simulate(!_simulating);
        _state.OnViewModeChanged = ApplyViewMode;
        _state.OnPropertyEdit = EditProperty;
    }

    /// <summary>Selects <paramref name="ids" /> in order, the last one active, leaving out any no longer in the level.</summary>
    private void SetSelection(IEnumerable<Guid> ids, bool showInspector = true)
    {
        var kept = new List<Guid>();
        foreach (var id in ids)
            if (_runtime.FindObject(id) is not null && !kept.Contains(id))
                kept.Add(id);
        _selection.Clear();
        _selection.AddRange(kept);
        if (kept.Count > 0)
        {
            _selectedLightId = null;
            _selectedVolumeId = null;
            _selectedSpawnIndex = -1;
            _state.SyncSelectedLight(null);
            _state.SyncSelectedVolume(null);
            _state.SyncSelectedSpawn(null, null);
        }
        if (showInspector && kept.Count > 0) _state.RightTab.Value = "object";
        SyncSelectionUi();
        SyncSelectedPrefabInfo();
    }

    /// <summary>Selects <paramref name="id" /> alone, or with <paramref name="toggle" /> adds it or takes it out.</summary>
    private void Select(Guid id, bool toggle)
    {
        if (!toggle)
        {
            SetSelection([id]);
            return;
        }
        var ids = new List<Guid>(_selection);
        if (!ids.Remove(id)) ids.Add(id);
        SetSelection(ids);
    }

    private void SyncSelectionUi()
    {
        _state.SyncSelectedObject(ActiveObject);
        _state.ObjSplineName.Value = ActiveObject?.SplineLink is { } link ? ActiveLevel.FindSpline(link.SplineId)?.Name ?? "" : "";
        RebuildComponentsInspector();
        _state.SelectionText.Value = _selection.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $"{_selection.Count} selected, editing all")
            : "";
        RefreshOutliner();
    }

    /// <summary>The selection and everything under it, in level order: what a move, copy or delete takes along.</summary>
    private List<LevelObject> TransformSet()
    {
        var take = new HashSet<Guid>(_selection);
        var objects = ActiveLevel.Objects;
        // Parents can come after their children in the list, so repeat until nothing more joins.
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var obj in objects)
                if (obj.ParentId is { } parent && take.Contains(parent) && take.Add(obj.Id))
                    grew = true;
        }
        var set = new List<LevelObject>();
        foreach (var obj in objects)
            if (take.Contains(obj.Id))
                set.Add(obj);
        return set;
    }

    /// <summary>
    ///     Where the gizmo sits: the active object, or the middle of the selection. <paramref name="asDrawn" /> takes
    ///     objects where they are while simulating, not where they were placed.
    /// </summary>
    private Vector3 SelectionPivot(bool asDrawn = false)
    {
        if (_state.PivotActive.Peek && ActiveId is { } activeId && _runtime.FindObject(activeId) is { } active) return At(active);
        var sum = Vector3.Zero;
        var count = 0;
        foreach (var id in _selection)
        {
            if (_runtime.FindObject(id) is not { } live) continue;
            sum += At(live);
            count++;
        }
        return count > 0 ? sum / count : Vector3.Zero;

        Vector3 At(LevelObjectRuntime live) => asDrawn ? live.WorldMatrix.Row3.Xyz : live.Data.Position;
    }

    /// <summary>The gizmo's axes: the world's, or the active object's when local, as scaling always is.</summary>
    private Matrix3 SelectionAxes(GizmoMode mode) =>
        (_state.LocalSpace.Peek || mode == GizmoMode.Scale) && ActiveObject is { } active
            ? TransformMath.Rotation(active.Rotation)
            : Matrix3.Identity;

    private void PushObjectChanges(string description, List<ObjectChange> changes)
    {
        if (changes.Count == 0) return;
        _undo.Push(new ObjectsEditCommand(_runtime, description, changes));
        SyncUndoAndChunksUi();
        RefreshOutliner();
    }

    private void PlaceActiveMeshAt(Vector3 worldPos)
    {
        var relMesh = _state.ActivePlaceMesh.Peek;
        if (string.IsNullOrWhiteSpace(relMesh)) return;
        var rotation = _state.AlignToNormal.Peek
            ? TransformMath.AlignUp(Vector3.Zero, _runtime.QuerySurface(worldPos.X, worldPos.Z).Normal)
            : Vector3.Zero;
        var obj = new LevelObject
        {
            Name = Path.GetFileNameWithoutExtension(relMesh).Split('.')[0],
            Mesh = relMesh,
            Position = worldPos,
            Rotation = rotation
        };
        _runtime.AddObject(obj);
        SetSelection([obj.Id]);
        PushObjectChanges($"Place {obj.Name}", [new ObjectChange(obj.Id, null, obj, _runtime.IndexOf(obj.Id))]);
        _state.StatusMessage.Value = $"Placed {obj.Name}";
    }

    /// <summary>Applies the inspector's <paramref name="field" /> to every selected object; the name only to the active one.</summary>
    private void ApplyInspectorField(string field)
    {
        if (ActiveObject is not { } active) return;
        var changes = new List<ObjectChange>();
        foreach (var id in _selection)
        {
            if (_runtime.FindObject(id)?.Data is not { } current) continue;
            var updated = field switch
            {
                "name" when id == active.Id && _state.SelectedObjectName.Peek.Trim() is { Length: > 0 } name =>
                    current with { Name = name },
                "transform" => ApplyTransformFields(current, active),
                "layer" => current with { Layer = _state.ObjLayer.Peek.Trim() },
                "tags" when ParseTags(_state.ObjTags.Peek) is var tags && !tags.SequenceEqual(current.Tags) =>
                    current with { Tags = tags },
                "static" => current with { Static = _state.ObjStatic.Peek },
                "shadows" => current with { CastShadows = _state.ObjCastShadows.Peek },
                "collider" => current with { Collider = _state.ObjCollider.Peek },
                "vegpad" => current with { ClearVegetationPadding = MathF.Max(0f, (float)(_state.ObjClearVegPadding.Peek ?? 0.0)) },
                _ => current
            };
            if (ReferenceEquals(updated, current) || updated == current) continue;
            _runtime.UpdateObject(updated);
            RecordPrefabOverrideIfLinked(updated);
            changes.Add(new ObjectChange(id, current, updated, _runtime.IndexOf(id)));
        }
        PushObjectChanges(changes.Count > 1 ? $"Edit {changes.Count} objects" : $"Edit {active.Name}", changes);
        SyncSelectionUi();
    }

    // The transform fields the user changed from what the active object shows, set on current.
    private LevelObject ApplyTransformFields(LevelObject current, LevelObject active)
    {
        var position = current.Position;
        var rotation = current.Rotation;
        var scale = current.Scale;
        ReadOnlySpan<double?> pos = [_state.ObjPosX.Peek, _state.ObjPosY.Peek, _state.ObjPosZ.Peek];
        ReadOnlySpan<double?> rot = [_state.ObjRotX.Peek, _state.ObjRotY.Peek, _state.ObjRotZ.Peek];
        ReadOnlySpan<double?> sca = [_state.ObjScaleX.Peek, _state.ObjScaleY.Peek, _state.ObjScaleZ.Peek];
        for (var i = 0; i < 3; i++)
        {
            if (Changed(pos[i], active.Position[i], 2) is { } p) position[i] = p;
            if (Changed(rot[i], active.Rotation[i], 1) is { } r) rotation[i] = r;
            if (Changed(sca[i], active.Scale[i], 3) is not { } s) continue;
            s = MathF.Max(0.01f, s);
            if (_state.UniformScale.Peek) scale = current.Scale * (s / MathF.Max(1e-6f, active.Scale[i]));
            else scale[i] = s;
        }
        return current with { Position = position, Rotation = rotation, Scale = scale };

        // A field the user didn't touch keeps each object's exact value rather than the rounded one shown.
        static float? Changed(double? shown, float value, int digits) =>
            shown is { } v && Math.Round(value, digits) != v ? (float)v : null;
    }

    private static string[] ParseTags(string text)
    {
        var tags = new List<string>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!tags.Contains(part)) tags.Add(part);
        return [.. tags];
    }

    private void EditProperty(string? oldKey, string? newKey, string value)
    {
        if (ActiveObject is not { } current) return;
        var properties = new Dictionary<string, JsonElement>(current.Properties);
        if (oldKey is not null) properties.Remove(oldKey);
        if (newKey?.Trim() is { Length: > 0 } key)
        {
            JsonElement element;
            try
            {
                using var document = JsonDocument.Parse(value);
                element = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Anything that isn't JSON is kept as a string.
                element = JsonSerializer.SerializeToElement(value);
            }
            properties[key] = element;
        }
        var updated = current with { Properties = properties };
        _runtime.UpdateObject(updated);
        RecordPrefabOverrideIfLinked(updated);
        PushObjectChanges($"Edit {current.Name} properties", [new ObjectChange(current.Id, current, updated, _runtime.IndexOf(current.Id))]);
        SyncSelectionUi();
    }

    private void DeleteSelection()
    {
        var set = TransformSet();
        if (set.Count == 0) return;
        // Highest index first, so undoing, which re-adds them in reverse, puts each back where it was.
        set.Sort((a, b) => _runtime.IndexOf(b.Id).CompareTo(_runtime.IndexOf(a.Id)));
        var changes = new List<ObjectChange>(set.Count);
        foreach (var obj in set)
            if (_runtime.RemoveObject(obj.Id, out var index) is { } removed)
                changes.Add(new ObjectChange(obj.Id, removed, null, index));
        SetSelection([]);
        PushObjectChanges(changes.Count > 1 ? $"Delete {changes.Count} objects" : $"Delete {set[0].Name}", changes);
        _state.StatusMessage.Value = changes.Count > 1 ? $"Deleted {changes.Count} objects" : $"Deleted {set[0].Name}";
    }

    private void DuplicateSelection()
    {
        var copies = AddCopies(TransformSet(), Vector3.Zero, "Duplicate");
        if (copies > 0) _state.StatusMessage.Value = $"Duplicated {copies} objects";
    }

    private void CopySelection()
    {
        _clipboard = TransformSet();
        if (_clipboard.Count > 0) _state.StatusMessage.Value = $"Copied {_clipboard.Count} objects";
    }

    private void PasteClipboard()
    {
        if (_clipboard.Count == 0) return;
        var offset = Vector3.Zero;
        if (_hasCursorHit)
        {
            var center = Vector3.Zero;
            foreach (var obj in _clipboard) center += obj.Position;
            offset = _cursorHit - center / _clipboard.Count;
        }
        var count = AddCopies(_clipboard, offset, "Paste");
        if (count > 0) _state.StatusMessage.Value = $"Pasted {count} objects";
    }

    // Adds copies of objects with new IDs, keeping their hierarchy, and selects the copies of the top ones.
    private int AddCopies(IReadOnlyList<LevelObject> source, Vector3 offset, string description)
    {
        if (source.Count == 0) return 0;
        var ids = new Dictionary<Guid, Guid>();
        foreach (var obj in source) ids[obj.Id] = Guid.NewGuid();
        // A copied prefab is an instance of its own, which follows no spline. A copy that stays under the same instance is
        // an object put there, which the instance takes in when it's applied.
        var within = new HashSet<Guid>();
        foreach (var obj in source)
            if (obj.PrefabInstanceId is { } own && obj.ParentId is { } above && !ids.ContainsKey(above)
                && _runtime.FindObject(above)?.Data.PrefabInstanceId == own)
                within.Add(own);
        var instances = new Dictionary<Guid, Guid>();
        var prefabs = new PrefabChanges();
        foreach (var obj in source)
        {
            if (obj.PrefabInstanceId is not { } from || within.Contains(from) || instances.ContainsKey(from)
                || ActiveLevel.FindPrefabInstance(from) is not { } instance) continue;
            instances[from] = Guid.NewGuid();
            prefabs.Add(null, instance with
            {
                Id = instances[from],
                Position = instance.Position + offset,
                SplineLink = null,
                Overrides = new Dictionary<string, PrefabMemberOverride>(instance.Overrides, StringComparer.Ordinal)
            });
        }

        var changes = new List<ObjectChange>(source.Count);
        var top = new List<Guid>();
        foreach (var obj in source)
        {
            var parent = obj.ParentId is { } p && ids.TryGetValue(p, out var mapped) ? mapped : obj.ParentId;
            if (parent is { } pid && _runtime.FindObject(pid) is null && !ids.ContainsValue(pid)) parent = null;
            Guid? copied = obj.PrefabInstanceId is { } original && instances.TryGetValue(original, out var made) ? made : null;
            var copy = obj with
            {
                Id = ids[obj.Id], ParentId = parent, SplineLink = null, Position = obj.Position + offset,
                PrefabInstanceId = copied, PrefabMemberId = copied is null ? null : obj.PrefabMemberId
            };
            _runtime.AddObject(copy);
            changes.Add(new ObjectChange(copy.Id, null, copy, _runtime.IndexOf(copy.Id)));
            if (obj.ParentId is not { } op || !ids.ContainsKey(op)) top.Add(copy.Id);
        }
        var steps = new List<IUndoCommand> { new ObjectsEditCommand(_runtime, description, changes) };
        ApplyPrefabs(prefabs, steps);
        SetSelection(top);
        _undo.Push(new CompositeUndoCommand(description, steps));
        SyncUndoAndChunksUi();
        return changes.Count;
    }

    /// <summary>Puts the selected objects under a new empty group at their middle.</summary>
    private void GroupSelection()
    {
        if (_selection.Count == 0) return;
        var members = new List<LevelObject>();
        foreach (var id in _selection)
            if (_runtime.FindObject(id)?.Data is { } obj && (obj.ParentId is not { } p || !_selection.Contains(p)))
                members.Add(obj);
        Guid? sharedParent = members[0].ParentId;
        foreach (var obj in members)
            if (obj.ParentId != sharedParent) sharedParent = null;

        var group = new LevelObject { Name = "Group", Position = SelectionPivot(), ParentId = sharedParent };
        _runtime.AddObject(group);
        var changes = new List<ObjectChange> { new(group.Id, null, group, _runtime.IndexOf(group.Id)) };
        foreach (var obj in members)
        {
            var moved = obj with { ParentId = group.Id };
            _runtime.UpdateObject(moved);
            changes.Add(new ObjectChange(obj.Id, obj, moved, _runtime.IndexOf(obj.Id)));
        }
        SetSelection([group.Id]);
        PushObjectChanges($"Group {members.Count} objects", changes);
        _state.StatusMessage.Value = $"Grouped {members.Count} objects";
    }

    /// <summary>Moves the children of each selected group to the group's parent and deletes the group.</summary>
    private void UngroupSelection()
    {
        var changes = new List<ObjectChange>();
        var freed = new List<Guid>();
        foreach (var id in _selection.ToArray())
        {
            if (_runtime.FindObject(id)?.Data is not { Mesh.Length: 0 } group || IsLightOnly(group)) continue;
            foreach (var child in ActiveLevel.Objects.ToArray())
            {
                if (child.ParentId != group.Id) continue;
                var moved = child with { ParentId = group.ParentId };
                _runtime.UpdateObject(moved);
                changes.Add(new ObjectChange(child.Id, child, moved, _runtime.IndexOf(child.Id)));
                freed.Add(child.Id);
            }
            if (_runtime.RemoveObject(group.Id, out var index) is { } removed)
                changes.Add(new ObjectChange(group.Id, removed, null, index));
        }
        if (changes.Count == 0) return;
        SetSelection(freed);
        PushObjectChanges("Ungroup", changes);
    }

    /// <summary>Makes <paramref name="parent" /> the parent of <paramref name="ids" />, refusing to put one under itself.</summary>
    private void Reparent(IReadOnlyList<Guid> ids, Guid? parent)
    {
        var changes = new List<ObjectChange>();
        foreach (var id in ids)
        {
            if (_runtime.FindObject(id)?.Data is not { } obj || obj.ParentId == parent) continue;
            if (parent is { } p && IsSelfOrAncestor(id, p)) continue;
            var moved = obj with { ParentId = parent };
            _runtime.UpdateObject(moved);
            changes.Add(new ObjectChange(id, obj, moved, _runtime.IndexOf(id)));
        }
        PushObjectChanges(parent is null ? "Unparent" : "Reparent", changes);
        if (changes.Count > 0)
            _state.StatusMessage.Value = parent is { } target && _runtime.FindObject(target) is { } live
                ? $"Moved {changes.Count} under {live.Data.Name}"
                : $"Unparented {changes.Count}";
    }

    // Whether id is node or one of node's ancestors.
    private bool IsSelfOrAncestor(Guid id, Guid node)
    {
        var steps = 0;
        for (Guid? at = node; at is { } current && steps++ <= ActiveLevel.Objects.Count; at = _runtime.FindObject(current)?.Data.ParentId)
            if (current == id) return true;
        return false;
    }

    /// <summary>Rests each selected object's lowest bounds corner on the terrain, its children moving with it.</summary>
    private void DropSelectionToGround()
    {
        var changes = new List<ObjectChange>();
        var byId = new Dictionary<Guid, LevelObject>();
        foreach (var obj in TransformSet()) byId[obj.Id] = obj;
        foreach (var id in _selection)
        {
            if (_runtime.FindObject(id) is not { } live) continue;
            var obj = byId[id];
            var ground = _runtime.World.HeightAt(obj.Position.X, obj.Position.Z);
            if (_state.AlignToNormal.Peek)
                obj = obj with { Rotation = TransformMath.AlignUp(obj.Rotation, _runtime.QuerySurface(obj.Position.X, obj.Position.Z).Normal) };
            var lift = live.Asset is { } asset
                ? TransformMath.DropOffset(obj, asset.BoundsMin, asset.BoundsMax, ground)
                : ground - obj.Position.Y;
            byId[id] = obj with { Position = obj.Position + Vector3.UnitY * lift };
            foreach (var other in byId.Keys.ToArray())
                if (other != id && IsSelfOrAncestor(id, other) && !_selection.Contains(other))
                    byId[other] = byId[other] with { Position = byId[other].Position + Vector3.UnitY * lift };
        }
        foreach (var (id, after) in byId)
        {
            var before = _runtime.FindObject(id)!.Data;
            if (before == after) continue;
            _runtime.UpdateObject(after);
            changes.Add(new ObjectChange(id, before, after, _runtime.IndexOf(id)));
        }
        PushObjectChanges("Drop to ground", changes);
        SyncSelectionUi();
    }

    /// <summary>Points the camera at the selection, near enough that it fills the view.</summary>
    private void FrameSelection()
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var obj in TransformSet())
        {
            if (_runtime.FindObject(obj.Id) is not { } live) continue;
            if (live.Asset is not { } asset)
            {
                min = Vector3.ComponentMin(min, obj.Position);
                max = Vector3.ComponentMax(max, obj.Position);
                continue;
            }
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? asset.BoundsMin.X : asset.BoundsMax.X,
                    (i & 2) == 0 ? asset.BoundsMin.Y : asset.BoundsMax.Y, (i & 4) == 0 ? asset.BoundsMin.Z : asset.BoundsMax.Z);
                var world = Vector3.TransformPosition(corner, live.WorldMatrix);
                min = Vector3.ComponentMin(min, world);
                max = Vector3.ComponentMax(max, world);
            }
        }
        if (min.X > max.X) return;
        StopWalking();
        _editorCamera.Frame((min + max) * 0.5f, (max - min).Length * 0.5f, _camera.FieldOfViewY);
    }

    private void ToggleHidden(Guid id)
    {
        var hidden = !_hidden.Remove(id);
        if (hidden) _hidden.Add(id);
        _runtime.SetHidden(id, hidden);
        RefreshOutliner();
    }

    private void ClickOutlinerRow(Guid id)
    {
        var now = Environment.TickCount64;
        var doubleClick = id == _lastRowClick && now - _lastRowClickTime <= DoubleClickMs;
        _lastRowClick = id;
        _lastRowClickTime = doubleClick ? 0 : now;
        var toggle = _modifiers.IsKeyDown(Keys.LeftShift) || _modifiers.IsKeyDown(Keys.RightShift) ||
                     _modifiers.IsKeyDown(Keys.LeftControl) || _modifiers.IsKeyDown(Keys.RightControl);
        if (!doubleClick) Select(id, toggle);
        else FrameSelection();
        _state.Tool.Value = EditorTool.Select;
    }

    private void RefreshOutliner()
    {
        var objects = ActiveLevel.Objects;
        var children = new Dictionary<Guid, List<LevelObject>>();
        var roots = new List<LevelObject>();
        var ids = new HashSet<Guid>();
        foreach (var obj in objects) ids.Add(obj.Id);
        foreach (var obj in objects)
        {
            if (obj.ParentId is { } parent && ids.Contains(parent))
            {
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(obj);
            }
            else roots.Add(obj);
        }

        var filter = _state.OutlinerFilter.Peek.Trim();
        var rows = new List<OutlinerRow>(objects.Count);
        var active = ActiveId;
        foreach (var root in roots) Add(root, 0);
        _state.OutlinerRows.Value = rows;

        void Add(LevelObject obj, int depth)
        {
            if (filter.Length == 0 || obj.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                rows.Add(new OutlinerRow(obj.Id, obj.Name, filter.Length == 0 ? depth : 0, _selection.Contains(obj.Id),
                    obj.Id == active, _hidden.Contains(obj.Id), _locked.Contains(obj.Id), obj.Mesh.Length == 0, IsLightOnly(obj)));
            if (depth > objects.Count || !children.TryGetValue(obj.Id, out var list)) return;
            foreach (var child in list) Add(child, depth + 1);
        }
    }

    private void RefreshSpawnRows()
    {
        var rows = new List<SpawnRow>();
        var spawns = ActiveLevel.Spawns;
        for (var i = 0; i < spawns.Count; i++)
        {
            var val = _runtime.ValidateSpawn(spawns[i]);
            rows.Add(new SpawnRow(i, spawns[i].Id, spawns[i].Name, string.Join(", ", spawns[i].Tags),
                i == _selectedSpawnIndex, val.IsValid, val.IsValid ? "" : val.Summary));
        }
        _state.SpawnRows.Value = rows;
    }
}
