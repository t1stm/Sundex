using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Prefab authoring: creating, placing, unpacking, and tracking, applying and reverting an instance's overrides.
public sealed partial class EditorScene
{
    private void WirePrefabCallbacks()
    {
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

    private void SyncPrefabsUi()
    {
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
        SyncMarkersUi();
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
                SyncMarkersUi();
                SyncSelectionUi();
                SyncUndoAndChunksUi();
            }));
            // The top ones take everything under them along when they're moved.
            if (inst.Objects.Count > 0) SetSelection(inst.Objects.Where(o => o.ParentId is null).Select(o => o.Id));
            else if (inst.Lights.Count > 0) SelectLight(inst.Lights[0].Id);
            else if (inst.Volumes.Count > 0) SelectVolume(inst.Volumes[0].Id);
            SyncMarkersUi();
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

    private Guid? SelectedPrefabInstanceId =>
        ActiveObject?.PrefabInstanceId ?? SelectedLight?.PrefabInstanceId ?? SelectedVolume?.PrefabInstanceId;

    private void ApplySelectedInstanceToPrefab()
    {
        if (SelectedPrefabInstanceId is { } id) ApplyInstanceToPrefab(id);
    }

    private void ApplyInstanceToPrefab(Guid id)
    {
        if (ActiveLevel.FindPrefabInstance(id) is not { } inst) return;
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
        if (SelectedPrefabInstanceId is { } id) RevertPrefabOverrides(id);
    }

    private void RevertPrefabOverrides(Guid id)
    {
        if (ActiveLevel.FindPrefabInstance(id) is not { } inst) return;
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
        if (SelectedPrefabInstanceId is { } id) UnpackPrefab(id);
    }

    private void UnpackPrefab(Guid id)
    {
        if (ActiveLevel.FindPrefabInstance(id) is not { } inst) return;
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
}
