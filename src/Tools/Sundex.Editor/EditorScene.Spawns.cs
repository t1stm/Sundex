using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Spawn point authoring: dropping at the camera, jumping to a spawn, Inspector editing, live validation and picking.
public sealed partial class EditorScene
{
    private int _selectedSpawnIndex = -1;
    private LevelSpawn? _dragSpawnStart;
    private int _dragSpawnIndex = -1;

    private LevelSpawn? SelectedSpawn =>
        _selectedSpawnIndex >= 0 && _selectedSpawnIndex < ActiveLevel.Spawns.Count
            ? ActiveLevel.Spawns[_selectedSpawnIndex]
            : null;

    private void WireSpawnCallbacks()
    {
        _state.OnSpawnClick = index => SelectSpawn(index, jump: false);
        _state.OnDropSpawnAtCamera = DropSpawnAtCamera;
        _state.OnAddSpawnAtCamera = AddSpawnAtCamera;
        _state.OnJumpToSelectedSpawn = JumpToSelectedSpawn;
        _state.OnSpawnChanged = ApplySpawnFromUi;
        _state.OnDeleteSelectedSpawn = DeleteSelectedSpawn;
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
        SyncMarkersUi();
        RefreshOutliner();
    }

    private void SyncSpawnsUi()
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

        if (SelectedSpawn is { } sp)
            _state.SyncSelectedSpawn(sp, _runtime.ValidateSpawn(sp));
        else
            _state.SyncSelectedSpawn(null, null);
    }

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
        _undo.Push(new SpawnEditCommand(ActiveLevel, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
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
        _undo.Push(new SpawnEditCommand(ActiveLevel, null, spawn, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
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
        _undo.Push(new SpawnEditCommand(ActiveLevel, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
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
        _undo.Push(new SpawnEditCommand(ActiveLevel, before, null, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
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
}
