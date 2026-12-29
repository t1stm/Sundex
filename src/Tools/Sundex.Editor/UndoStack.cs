using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public interface IUndoCommand
{
    string Description { get; }
    void Undo();
    void Redo();

    /// <summary>
    ///     What it changes: the IDs of things in the level and the coordinates of its chunks. An edit can be taken back out
    ///     of order when no later one touches the same. Null when it can't tell, and so may touch anything.
    /// </summary>
    IEnumerable<object>? Touched => null;
}

/// <summary>Takes back an earlier edit that others came after.</summary>
public sealed class TakeBackCommand(IUndoCommand edit) : IUndoCommand
{
    public IUndoCommand Edit => edit;
    public string Description { get; } = $"Undo: {edit.Description}";
    public IEnumerable<object>? Touched => edit.Touched;
    public void Undo() => edit.Redo();
    public void Redo() => edit.Undo();
}

/// <summary>A command a later edit of the same thing can fold into, so one slider drag is one undo step.</summary>
public interface IMergeableUndoCommand : IUndoCommand
{
    /// <summary>Takes <paramref name="next" />'s result as this command's own when both edit the same thing.</summary>
    bool TryMerge(IUndoCommand next);
}

/// <summary>Undo/redo command holding immutable before/after <see cref="LevelChunk" /> references for one brush stroke.</summary>
public sealed class ChunkEditCommand(
    Level level,
    string description,
    IReadOnlyList<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)> changes) : IUndoCommand
{
    public IEnumerable<object>? Touched => changes.Select(c => (object)c.Coord);
    public string Description { get; } = description;

    public void Undo()
    {
        foreach (var (coord, before, _) in changes)
            level.TryRestoreChunk(coord, before);
    }

    public void Redo()
    {
        foreach (var (coord, _, after) in changes)
            level.TryRestoreChunk(coord, after);
    }
}

/// <summary>
///     One placed object before and after an edit, by ID. A null <see cref="Before" /> is an add, a null
///     <see cref="After" /> a delete; <see cref="Index" /> is where the object sits in the level when it exists.
/// </summary>
public readonly record struct ObjectChange(Guid Id, LevelObject? Before, LevelObject? After, int Index);

/// <summary>Adds, deletes or edits placed objects by ID, so undoing one edit never touches another object.</summary>
public sealed class ObjectsEditCommand(LevelRuntime runtime, string description, IReadOnlyList<ObjectChange> changes)
    : IMergeableUndoCommand
{
    private ObjectChange[] _changes = [.. changes];

    public IEnumerable<object>? Touched => _changes.Select(c => (object)c.Id);
    public string Description { get; } = description;

    public void Undo()
    {
        for (var i = _changes.Length - 1; i >= 0; i--)
            Apply(_changes[i].Id, _changes[i].Before, _changes[i].Index);
    }

    public void Redo()
    {
        foreach (var change in _changes)
            Apply(change.Id, change.After, change.Index);
    }

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not ObjectsEditCommand edit || edit.Description != Description || edit._changes.Length != _changes.Length)
            return false;
        for (var i = 0; i < _changes.Length; i++)
        {
            var cur = _changes[i];
            var nxt = edit._changes[i];
            if (cur.Before is null || cur.After is null || nxt.Before is null || nxt.After is null || cur.Id != nxt.Id)
                return false;
        }
        for (var i = 0; i < _changes.Length; i++)
            _changes[i] = _changes[i] with { After = edit._changes[i].After };
        return true;
    }

    private void Apply(Guid id, LevelObject? state, int index)
    {
        if (state is null) runtime.RemoveObject(id, out _);
        else if (runtime.FindObject(id) is not null) runtime.UpdateObject(state);
        else runtime.AddObject(state, index);
    }
}

/// <summary>Adds, removes or edits one surface material. Consecutive edits of one material merge.</summary>
public sealed class MaterialEditCommand(Level level, SurfaceMaterial? before, SurfaceMaterial? after, Action onApplied)
    : IMergeableUndoCommand
{
    private readonly SurfaceMaterial? _before = before;
    private SurfaceMaterial? _after = after;

    public IEnumerable<object>? Touched => [LevelPatch.MaterialKey((_after ?? _before)!.Id)];
    public string Description => _before is null ? $"Add material {_after?.Name}" : $"Edit material {_before.Name}";

    public void Undo() => Apply(_after, _before);
    public void Redo() => Apply(_before, _after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not MaterialEditCommand { _before: { } nextBefore } edit || _before is null || _after is null ||
            nextBefore.Id != _after.Id) return false;
        _after = edit._after;
        return true;
    }

    private void Apply(SurfaceMaterial? from, SurfaceMaterial? to)
    {
        var id = (to ?? from)!.Id;
        if (to is null) level.Materials.RemoveCustom(id);
        else level.Materials.Set(to);
        var vegetation = from is null || to is null || from.Variant != to.Variant ||
                         from.Grass != to.Grass || from.Trees != to.Trees || from.GrassHeight != to.GrassHeight;
        level.NotifyMaterialChanged(vegetation, affectsBark: from?.IsBark == true || to?.IsBark == true);
        onApplied();
    }
}

/// <summary>Changes the level's environment. Consecutive environment edits merge.</summary>
public sealed class EnvironmentEditCommand(
    LevelRuntime runtime,
    LevelEnvironment before,
    LevelEnvironment after,
    Action onApplied) : IMergeableUndoCommand
{
    private LevelEnvironment _after = after;

    public IEnumerable<object>? Touched => [LevelPatch.EnvironmentKey];
    public string Description => "Edit environment";

    public void Undo() => Apply(before);
    public void Redo() => Apply(_after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not EnvironmentEditCommand edit) return false;
        _after = edit._after;
        return true;
    }

    private void Apply(LevelEnvironment env)
    {
        runtime.Level.Environment = env;
        runtime.ApplyEnvironment();
        onApplied();
    }
}

/// <summary>Replaces the whole level, as baking does.</summary>
public sealed class SwitchLevelCommand(string description, Level before, Level after, Action<Level> switchTo)
    : IUndoCommand
{
    public string Description { get; } = description;
    public void Undo() => switchTo(before);
    public void Redo() => switchTo(after);
}

/// <summary>Groups multiple undo commands into one atomic step (e.g. deleting a custom material and remapping its chunks).</summary>
public sealed class CompositeUndoCommand(string description, IReadOnlyList<IUndoCommand> commands) : IUndoCommand
{
    public IEnumerable<object>? Touched => commands.Any(c => c.Touched is null) ? null : commands.SelectMany(c => c.Touched!);
    public string Description { get; } = description;
    public IReadOnlyList<IUndoCommand> Commands => commands;

    public void Undo()
    {
        for (var i = commands.Count - 1; i >= 0; i--)
            commands[i].Undo();
    }

    public void Redo()
    {
        for (var i = 0; i < commands.Count; i++)
            commands[i].Redo();
    }
}

/// <summary>Changes the bark material ID assigned to one tree species (0=Oak, 1=Birch, 2=Spruce).</summary>
public sealed class TreeBarkEditCommand(Level level, int speciesIndex, byte before, byte after, Action onApplied) : IUndoCommand
{
    public IEnumerable<object>? Touched => [LevelPatch.TreeBarkKey];
    public string Description => "Change tree bark";

    public void Undo()
    {
        level.SetTreeBark(speciesIndex, before);
        onApplied();
    }

    public void Redo()
    {
        level.SetTreeBark(speciesIndex, after);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelSpline" /> by ID.</summary>
public sealed class SplineEditCommand(Level level, LevelSpline? before, LevelSpline? after, int index, Action onApplied)
    : IMergeableUndoCommand
{
    private readonly LevelSpline? _before = before;
    private LevelSpline? _after = after;

    public IEnumerable<object>? Touched => [(_after ?? _before)!.Id];
    public string Description => _before is null ? $"Add spline {_after?.Name}"
        : _after is null ? $"Delete spline {_before.Name}" : $"Edit spline {_before.Name}";

    public void Undo()
    {
        PutBack();
        Finish();
    }

    public void Redo()
    {
        Apply(_after);
        Finish();
    }

    /// <summary>Undoes the edit but leaves the terrain to <see cref="Finish" />, for undoing several at once.</summary>
    internal void PutBack() => Apply(_before);

    internal void Finish()
    {
        level.SyncSplines();
        onApplied();
    }

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not SplineEditCommand { _before: { } nb, _after: { } na } edit || _before is null || _after is null
            || nb.Id != _after.Id)
            return false;
        _after = na;
        return true;
    }

    private void Apply(LevelSpline? state)
    {
        var id = (_after ?? _before)!.Id;
        var existingIdx = level.Splines.FindIndex(s => s.Id == id);
        if (state is null)
        {
            if (existingIdx >= 0) level.Splines.RemoveAt(existingIdx);
        }
        else if (existingIdx >= 0)
        {
            level.Splines[existingIdx] = state;
        }
        else
        {
            level.Splines.Insert(Math.Clamp(index, 0, level.Splines.Count), state);
        }
    }
}

/// <summary>
///     One edit of a spline with the terrain, props and water that follow it. While a drag or a scrub goes on, each
///     step first takes the last one back, so it starts from what the gesture found, and then replaces it here.
/// </summary>
public sealed class SplineChangeCommand(Guid splineId, string description, IReadOnlyList<IUndoCommand> steps, Action onApplied)
    : IMergeableUndoCommand
{
    private IReadOnlyList<IUndoCommand> _steps = steps;

    public IEnumerable<object>? Touched => _steps.Any(s => s.Touched is null) ? null : _steps.SelectMany(s => s.Touched!).Append(SplineId);
    public string Description { get; } = description;
    public Guid SplineId { get; } = splineId;

    public void Undo()
    {
        TakeBack();
        onApplied();
    }

    public void Redo()
    {
        foreach (var step in _steps) step.Redo();
        onApplied();
    }

    /// <summary>Undoes the edit for the gesture's next step, which refreshes the UI itself.</summary>
    public void TakeBack()
    {
        SplineEditCommand? last = null;
        for (var i = _steps.Count - 1; i >= 0; i--)
            if (_steps[i] is SplineEditCommand edit) (last = edit).PutBack();
            else _steps[i].Undo();
        last?.Finish();
    }

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not SplineChangeCommand change || change.SplineId != SplineId) return false;
        _steps = change._steps;
        return true;
    }
}

/// <summary>A level's height range and the heights its trees end and its snow stays at.</summary>
public readonly record struct LevelHeights(LevelHeightRange Range, float TreeLine, float SnowLine)
{
    public static LevelHeights Of(Level level) => new(level.HeightRange, level.TreeLine, level.SnowLine);

    public void ApplyTo(Level level)
    {
        level.HeightRange = Range;
        if (level.TreeLine == TreeLine && level.SnowLine == SnowLine) return;
        level.TreeLine = TreeLine;
        level.SnowLine = SnowLine;
        level.NotifyStructureChanged();
    }
}

/// <summary>Changes a level's <see cref="LevelHeights" />.</summary>
public sealed class HeightRangeEditCommand(Level level, LevelHeights before, LevelHeights after, Action onApplied)
    : IMergeableUndoCommand
{
    private LevelHeights _after = after;

    public IEnumerable<object>? Touched => [LevelPatch.HeightsKey];
    public string Description => "Edit height range";

    public void Undo()
    {
        before.ApplyTo(level);
        onApplied();
    }

    public void Redo()
    {
        _after.ApplyTo(level);
        onApplied();
    }

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not HeightRangeEditCommand edit) return false;
        _after = edit._after;
        return true;
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelLight" /> by ID.</summary>
public sealed class LightEditCommand(
    LevelRuntime runtime,
    LevelLight? before,
    LevelLight? after,
    int index,
    Action onApplied) : IMergeableUndoCommand
{
    private readonly LevelLight? _before = before;
    private LevelLight? _after = after;

    public IEnumerable<object>? Touched => [(_after ?? _before)!.Id];
    public string Description => _before is null ? $"Add light {_after?.Name}"
        : _after is null ? $"Delete light {_before.Name}" : $"Edit light {_before.Name}";

    public void Undo() => Apply(_before);
    public void Redo() => Apply(_after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not LightEditCommand { _before: { } nb, _after: { } na } || _before is null || _after is null
            || nb.Id != _after.Id)
            return false;
        _after = na;
        return true;
    }

    private void Apply(LevelLight? state)
    {
        var id = (_after ?? _before)!.Id;
        if (state is null) runtime.RemoveLight(id, out _);
        else if (runtime.Level.FindLight(id) is not null) runtime.UpdateLight(state);
        else runtime.AddLight(state, index);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelVolume" /> by ID.</summary>
public sealed class VolumeEditCommand(
    LevelRuntime runtime,
    LevelVolume? before,
    LevelVolume? after,
    int index,
    Action onApplied) : IMergeableUndoCommand
{
    private readonly LevelVolume? _before = before;
    private LevelVolume? _after = after;

    public IEnumerable<object>? Touched => [(_after ?? _before)!.Id];
    public string Description => _before is null ? $"Add volume {_after?.Name}"
        : _after is null ? $"Delete volume {_before.Name}" : $"Edit volume {_before.Name}";

    public void Undo() => Apply(_before);
    public void Redo() => Apply(_after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not VolumeEditCommand { _before: { } nb, _after: { } na } || _before is null || _after is null
            || nb.Id != _after.Id)
            return false;
        _after = na;
        return true;
    }

    private void Apply(LevelVolume? state)
    {
        var id = (_after ?? _before)!.Id;
        if (state is null) runtime.RemoveVolume(id, out _);
        else if (runtime.Level.FindVolume(id) is not null) runtime.UpdateVolume(state);
        else runtime.AddVolume(state, index);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelAudioEmitter" /> by ID.</summary>
public sealed class AudioEmitterEditCommand(
    LevelRuntime runtime,
    LevelAudioEmitter? before,
    LevelAudioEmitter? after,
    int index,
    Action onApplied) : IMergeableUndoCommand
{
    private readonly LevelAudioEmitter? _before = before;
    private LevelAudioEmitter? _after = after;

    public IEnumerable<object>? Touched => [(_after ?? _before)!.Id];
    public string Description => _before is null ? $"Add audio emitter {_after?.Name}"
        : _after is null ? $"Delete audio emitter {_before.Name}" : $"Edit audio emitter {_before.Name}";

    public void Undo() => Apply(_before);
    public void Redo() => Apply(_after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not AudioEmitterEditCommand { _before: { } nb, _after: { } na } || _before is null || _after is null
            || nb.Id != _after.Id)
            return false;
        _after = na;
        return true;
    }

    private void Apply(LevelAudioEmitter? state)
    {
        var id = (_after ?? _before)!.Id;
        if (state is null) runtime.RemoveAudioEmitter(id, out _);
        else if (runtime.Level.FindAudioEmitter(id) is not null) runtime.UpdateAudioEmitter(state);
        else runtime.AddAudioEmitter(state, index);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelWaterBody" /> by ID.</summary>
public sealed class WaterBodyEditCommand(
    LevelRuntime runtime,
    LevelWaterBody? before,
    LevelWaterBody? after,
    int index,
    Action onApplied) : IMergeableUndoCommand
{
    private readonly LevelWaterBody? _before = before;
    private LevelWaterBody? _after = after;

    public IEnumerable<object>? Touched => [(_after ?? _before)!.Id];
    public string Description => _before is null ? $"Add water {_after?.Name}"
        : _after is null ? $"Delete water {_before.Name}" : $"Edit water {_before.Name}";

    public void Undo() => Apply(_before);
    public void Redo() => Apply(_after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not WaterBodyEditCommand { _before: { } nb, _after: { } na } || _before is null || _after is null
            || nb.Id != _after.Id)
            return false;
        _after = na;
        return true;
    }

    private void Apply(LevelWaterBody? state)
    {
        var id = (_after ?? _before)!.Id;
        if (state is null) runtime.RemoveWaterBody(id, out _);
        else if (runtime.Level.FindWaterBody(id) is not null) runtime.UpdateWaterBody(state);
        else runtime.AddWaterBody(state, index);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelBookmark" />.</summary>
public sealed class BookmarkEditCommand(Level level, LevelBookmark? before, LevelBookmark? after, Action onApplied) : IUndoCommand
{
    private int _index = before is { } old ? level.Bookmarks.FindIndex(b => b.Id == old.Id) : level.Bookmarks.Count;

    public IEnumerable<object>? Touched => [(after ?? before)!.Id];
    public string Description => before is null ? $"Add bookmark {after?.Name}"
        : after is null ? $"Delete bookmark {before.Name}" : $"Edit bookmark {after.Name}";

    public void Undo() => Apply(before);
    public void Redo() => Apply(after);

    private void Apply(LevelBookmark? state)
    {
        var id = (before ?? after)!.Id;
        var at = level.Bookmarks.FindIndex(b => b.Id == id);
        if (at >= 0)
        {
            _index = at;
            level.Bookmarks.RemoveAt(at);
        }
        if (state is not null) level.Bookmarks.Insert(Math.Clamp(_index, 0, level.Bookmarks.Count), state);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes what was chosen for a junction.</summary>
public sealed class JunctionEditCommand(Level level, LevelJunction? before, LevelJunction? after, Action onApplied) : IUndoCommand
{
    public IEnumerable<object>? Touched => [(after ?? before)!.Id];
    public string Description => after is null ? "Reset junction" : "Edit junction";

    public void Undo() => Apply(before);
    public void Redo() => Apply(after);

    private void Apply(LevelJunction? state)
    {
        var id = (before ?? after)!.Id;
        var at = level.Junctions.FindIndex(j => j.Id == id);
        if (at >= 0 && state is not null) level.Junctions[at] = state;
        else if (at >= 0) level.Junctions.RemoveAt(at);
        else if (state is not null) level.Junctions.Add(state);
        onApplied();
    }
}

/// <summary>Adds, edits, or removes one <see cref="LevelSpawn" /> by ID.</summary>
public sealed class SpawnEditCommand(
    Level level,
    LevelSpawn? before,
    LevelSpawn? after,
    int index,
    Action onApplied) : IMergeableUndoCommand
{
    private readonly LevelSpawn? _before = before;
    private LevelSpawn? _after = after;

    public IEnumerable<object>? Touched => [(_after ?? _before)!.Value.Id];
    public string Description => _before is null ? $"Add spawn {_after?.Name}"
        : _after is null ? $"Delete spawn {_before?.Name}" : $"Edit spawn {_before?.Name}";

    public void Undo() => Apply(_before);
    public void Redo() => Apply(_after);

    public bool TryMerge(IUndoCommand next)
    {
        if (next is not SpawnEditCommand edit || _before is null || _after is null || edit._before is null || edit._after is null)
            return false;
        if (!string.Equals(edit._before.Value.Id, _after.Value.Id, StringComparison.Ordinal)) return false;
        _after = edit._after;
        return true;
    }

    private void Apply(LevelSpawn? state)
    {
        var id = (_after ?? _before)!.Value.Id;
        var existingIdx = level.Spawns.FindIndex(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (state is null)
        {
            if (existingIdx >= 0) level.Spawns.RemoveAt(existingIdx);
            else if (index >= 0 && index < level.Spawns.Count) level.Spawns.RemoveAt(index);
        }
        else if (existingIdx >= 0)
        {
            level.Spawns[existingIdx] = state.Value;
        }
        else
        {
            level.Spawns.Insert(Math.Clamp(index, 0, level.Spawns.Count), state.Value);
        }
        onApplied();
    }
}

/// <summary>Snapshots <see cref="Level.VegetationExclusions" /> before and after an edit.</summary>
public sealed class ExclusionsEditCommand(
    Level level,
    string description,
    IReadOnlyList<VegetationExclusion> before,
    IReadOnlyList<VegetationExclusion> after,
    Action? onApplied = null) : IUndoCommand
{
    public IEnumerable<object>? Touched => [LevelPatch.ExclusionsKey];
    public string Description { get; } = description;

    public void Undo() => Apply(before);
    public void Redo() => Apply(after);

    private void Apply(IReadOnlyList<VegetationExclusion> snapshot)
    {
        level.VegetationExclusions.Clear();
        level.VegetationExclusions.AddRange(snapshot);
        level.NotifyExclusionsChanged();
        onApplied?.Invoke();
    }
}

/// <summary>Snapshots <see cref="Level.Imports" /> before and after an edit.</summary>
public sealed class ImportsEditCommand(
    LevelRuntime runtime,
    string description,
    IReadOnlyList<LevelImport> before,
    IReadOnlyList<LevelImport> after,
    Action onApplied) : IUndoCommand
{
    public IEnumerable<object>? Touched => [LevelPatch.ImportsKey];
    public string Description { get; } = description;

    public void Undo() => Apply(before);
    public void Redo() => Apply(after);

    private void Apply(IReadOnlyList<LevelImport> snapshot)
    {
        runtime.Level.Imports.Clear();
        runtime.Level.Imports.AddRange(snapshot);
        runtime.InvalidateAssetResolver();
        onApplied();
    }
}

/// <summary>Makes <see cref="PrefabChanges" /> to the level, and takes them back.</summary>
public sealed class PrefabInstancesCommand(LevelRuntime runtime, string description, PrefabChanges changes) : IUndoCommand
{
    public IEnumerable<object>? Touched => changes.Ids;
    public string Description { get; } = description;

    public void Undo()
    {
        for (var i = changes.Count - 1; i >= 0; i--)
        {
            var (before, after, index) = changes[i];
            changes[i] = changes[i] with { Index = Set(after, before, index) };
        }
    }

    public void Redo()
    {
        for (var i = 0; i < changes.Count; i++)
        {
            var (before, after, index) = changes[i];
            changes[i] = changes[i] with { Index = Set(before, after, index) };
        }
    }

    // Puts one thing in the level as it should be, or takes it out. Returns the index it had when it's taken out.
    private int Set(object? from, object? to, int index)
    {
        var level = runtime.Level;
        switch (to ?? from)
        {
            case LevelPrefabInstance instance:
                var at = level.PrefabInstances.FindIndex(p => p.Id == instance.Id);
                if (to is null)
                {
                    if (at >= 0) level.PrefabInstances.RemoveAt(at);
                    return at;
                }
                // Its overrides are kept by the edits to its members, not by moving it.
                if (at >= 0) level.PrefabInstances[at] = instance with { Overrides = level.PrefabInstances[at].Overrides };
                else level.PrefabInstances.Insert(index >= 0 && index <= level.PrefabInstances.Count ? index : level.PrefabInstances.Count, instance);
                break;
            case LevelObject obj:
                if (to is null) runtime.RemoveObject(obj.Id, out index);
                else if (runtime.FindObject(obj.Id) is not null) runtime.UpdateObject(obj);
                else runtime.AddObject(obj, index);
                break;
            case LevelLight light:
                if (to is null) runtime.RemoveLight(light.Id, out index);
                else if (level.FindLight(light.Id) is not null) runtime.UpdateLight(light);
                else runtime.AddLight(light, index);
                break;
            case LevelVolume volume:
                if (to is null) runtime.RemoveVolume(volume.Id, out index);
                else if (level.FindVolume(volume.Id) is not null) runtime.UpdateVolume(volume);
                else runtime.AddVolume(volume, index);
                break;
        }
        return index;
    }
}

/// <summary>Captures a before/after snapshot of prefab-affected entities, instance metadata, and optional prefab file.</summary>
public sealed class PrefabStateCommand(
    LevelRuntime runtime,
    string description,
    PrefabLevelSnapshot before,
    PrefabLevelSnapshot after,
    Action onApplied) : IUndoCommand
{
    private readonly HashSet<Guid> _changed =
    [
        .. Changed(before.Objects, after.Objects, o => o.Id, ReferenceEquals), .. Changed(before.Lights, after.Lights, l => l.Id, ReferenceEquals),
        .. Changed(before.Volumes, after.Volumes, v => v.Id, ReferenceEquals), .. Changed(before.Instances, after.Instances, i => i.Id, Same)
    ];

    public IEnumerable<object>? Touched => _changed.Select(id => (object)id);
    public string Description { get; } = description;

    public void Undo() => Apply(before, after);
    public void Redo() => Apply(after, before);

    private void Apply(PrefabLevelSnapshot snap, PrefabLevelSnapshot from)
    {
        if (snap.PrefabFilePath is not null)
        {
            if (snap.PrefabFileBytes is null)
            {
                if (File.Exists(snap.PrefabFilePath)) File.Delete(snap.PrefabFilePath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(snap.PrefabFilePath)!);
                File.WriteAllBytes(snap.PrefabFilePath, snap.PrefabFileBytes);
            }
        }

        // Only what the edit changed: agents and others in the session may have changed the rest since.
        var instances = runtime.Level.PrefabInstances;
        foreach (var inst in from.Instances)
            if (_changed.Contains(inst.Id) && !snap.Instances.Any(i => i.Id == inst.Id)) instances.RemoveAll(i => i.Id == inst.Id);
        foreach (var inst in snap.Instances)
        {
            if (!_changed.Contains(inst.Id)) continue;
            var at = instances.FindIndex(i => i.Id == inst.Id);
            if (at >= 0) instances[at] = CloneInstance(inst);
            else instances.Add(CloneInstance(inst));
        }

        var kept = new HashSet<Guid>();
        foreach (var obj in snap.Objects) kept.Add(obj.Id);
        foreach (var light in snap.Lights) kept.Add(light.Id);
        foreach (var vol in snap.Volumes) kept.Add(vol.Id);
        foreach (var obj in from.Objects)
            if (!kept.Contains(obj.Id)) runtime.RemoveObject(obj.Id, out _);
        foreach (var light in from.Lights)
            if (!kept.Contains(light.Id)) runtime.RemoveLight(light.Id, out _);
        foreach (var vol in from.Volumes)
            if (!kept.Contains(vol.Id)) runtime.RemoveVolume(vol.Id, out _);

        foreach (var obj in snap.Objects)
        {
            if (!_changed.Contains(obj.Id)) continue;
            if (runtime.FindObject(obj.Id) is not null) runtime.UpdateObject(obj);
            else runtime.AddObject(obj);
        }
        foreach (var light in snap.Lights)
        {
            if (!_changed.Contains(light.Id)) continue;
            if (runtime.Level.FindLight(light.Id) is not null) runtime.UpdateLight(light);
            else runtime.AddLight(light);
        }
        foreach (var vol in snap.Volumes)
        {
            if (!_changed.Contains(vol.Id)) continue;
            if (runtime.Level.FindVolume(vol.Id) is not null) runtime.UpdateVolume(vol);
            else runtime.AddVolume(vol);
        }

        onApplied();
    }

    // The IDs of what's only on one side, or not the same on both.
    private static IEnumerable<Guid> Changed<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, Guid> idOf, Func<T, T, bool> same)
    {
        var old = before.ToDictionary(idOf);
        foreach (var item in after)
            if (!old.Remove(idOf(item), out var was) || !same(was, item)) yield return idOf(item);
        foreach (var id in old.Keys) yield return id;
    }

    // Snapshots hold copies of the instances, whose overrides are changed in place.
    private static bool Same(LevelPrefabInstance a, LevelPrefabInstance b)
    {
        if (a with { Overrides = b.Overrides } != b || a.Overrides.Count != b.Overrides.Count) return false;
        foreach (var (member, change) in a.Overrides)
            if (!b.Overrides.TryGetValue(member, out var other) || change with { Tags = null, Properties = null } != other with { Tags = null, Properties = null } ||
                !(change.Tags ?? []).SequenceEqual(other.Tags ?? []) || change.Tags is null != other.Tags is null ||
                JsonSerializer.Serialize(change.Properties) != JsonSerializer.Serialize(other.Properties)) return false;
        return true;
    }

    public static PrefabLevelSnapshot Capture(
        Level level,
        string? prefabFilePath = null)
    {
        byte[]? fileBytes = prefabFilePath is not null && File.Exists(prefabFilePath)
            ? File.ReadAllBytes(prefabFilePath)
            : null;
        return new PrefabLevelSnapshot(
            level.Objects.ToArray(),
            level.Lights.ToArray(),
            level.Volumes.ToArray(),
            level.PrefabInstances.Select(CloneInstance).ToArray(),
            prefabFilePath,
            fileBytes);
    }

    private static LevelPrefabInstance CloneInstance(LevelPrefabInstance src) => src with
    {
        Overrides = src.Overrides.ToDictionary(kv => kv.Key, kv => kv.Value with
        {
            Tags = kv.Value.Tags?.ToArray(),
            Properties = kv.Value.Properties is null ? null : new Dictionary<string, JsonElement>(kv.Value.Properties)
        })
    };
}

public sealed record PrefabLevelSnapshot(
    IReadOnlyList<LevelObject> Objects,
    IReadOnlyList<LevelLight> Lights,
    IReadOnlyList<LevelVolume> Volumes,
    IReadOnlyList<LevelPrefabInstance> Instances,
    string? PrefabFilePath,
    byte[]? PrefabFileBytes);

/// <summary>Atomically adds or removes a placed prefab instance and all of its instantiated entities.</summary>
public sealed class PrefabInstanceCommand(
    LevelRuntime runtime,
    PrefabInstantiation instantiation,
    Action onApplied) : IUndoCommand
{
    public IEnumerable<object>? Touched
    {
        get
        {
            yield return instantiation.Instance.Id;
            foreach (var obj in instantiation.Objects) yield return obj.Id;
            foreach (var light in instantiation.Lights) yield return light.Id;
            foreach (var volume in instantiation.Volumes) yield return volume.Id;
            if (instantiation.Exclusions.Count > 0) yield return LevelPatch.ExclusionsKey;
        }
    }

    public string Description => $"Place prefab {instantiation.Instance.Name}";

    public void Undo()
    {
        foreach (var obj in instantiation.Objects) runtime.RemoveObject(obj.Id, out _);
        foreach (var light in instantiation.Lights) runtime.RemoveLight(light.Id, out _);
        foreach (var vol in instantiation.Volumes) runtime.RemoveVolume(vol.Id, out _);
        foreach (var ex in instantiation.Exclusions) runtime.Level.VegetationExclusions.Remove(ex);
        if (instantiation.Exclusions.Count > 0) runtime.Level.NotifyExclusionsChanged();
        runtime.Level.PrefabInstances.RemoveAll(p => p.Id == instantiation.Instance.Id);
        onApplied();
    }

    public void Redo()
    {
        if (runtime.Level.FindPrefabInstance(instantiation.Instance.Id) is null)
            runtime.Level.PrefabInstances.Add(instantiation.Instance);
        foreach (var obj in instantiation.Objects)
            if (runtime.FindObject(obj.Id) is null) runtime.AddObject(obj);
        foreach (var light in instantiation.Lights)
            if (runtime.Level.FindLight(light.Id) is null) runtime.AddLight(light);
        foreach (var vol in instantiation.Volumes)
            if (runtime.Level.FindVolume(vol.Id) is null) runtime.AddVolume(vol);
        if (instantiation.Exclusions.Count > 0)
        {
            runtime.Level.VegetationExclusions.AddRange(instantiation.Exclusions);
            runtime.Level.NotifyExclusionsChanged();
        }
        onApplied();
    }
}

/// <summary>
///     Bounded undo/redo stack tracking dirty (unsaved) state. A mergeable command pushed while a gesture is open
///     folds into the one before it; <see cref="EndGesture" /> closes it.
/// </summary>
public sealed class UndoStack(int maxDepth = 128)
{
    /// <summary>How many edits it keeps.</summary>
    public int MaxDepth { get; set; } = maxDepth;

    // The saved state can no longer be reached by undo or redo.
    private const int Unreachable = -1;

    private readonly List<IUndoCommand> _undo = [];
    private readonly List<IUndoCommand> _redo = [];
    private int _savedIndex;
    private bool _gestureOpen;

    // When each command was last done or undone, and when others last changed each thing.
    private readonly ConditionalWeakTable<IUndoCommand, StrongBox<long>> _doneAt = [];
    private readonly Dictionary<object, (long At, string Who)> _others = [];
    private long _clock;

    /// <summary>Raised with the things of the level that an edit, an undo or a redo changed, or null when it can't tell which.</summary>
    public event Action<IReadOnlyCollection<object>?>? Changed;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool IsDirty => _undo.Count != _savedIndex;
    public int Count => _undo.Count;

    /// <summary>The command that <see cref="Undo" /> would take back next, or null.</summary>
    public IUndoCommand? Last => _undo.Count > 0 ? _undo[^1] : null;

    /// <summary>The commands that can be undone, oldest first.</summary>
    public IReadOnlyList<IUndoCommand> Done => _undo;

    /// <summary>The last command while a later one could still fold into it, or null.</summary>
    public IUndoCommand? OpenCommand => _gestureOpen && _undo.Count > 0 ? _undo[^1] : null;

    /// <summary>Records an edit that has already been applied.</summary>
    public void Push(IUndoCommand command)
    {
        _redo.Clear();
        // What the gesture's last step changed may not be what this one does.
        var last = Changed is not null && _gestureOpen ? Last?.Touched?.ToArray() : null;
        if (_gestureOpen && command is IMergeableUndoCommand && _undo.Count > 0 &&
            _undo[^1] is IMergeableUndoCommand top && top.TryMerge(command))
        {
            if (_savedIndex == _undo.Count) _savedIndex = Unreachable;
            if (last is not null) Changed?.Invoke(last);
            Tell(command);
            return;
        }

        if (_savedIndex > _undo.Count) _savedIndex = Unreachable;
        if (_undo.Count >= MaxDepth)
        {
            _undo.RemoveAt(0);
            _savedIndex = _savedIndex <= 0 ? Unreachable : _savedIndex - 1;
        }
        _undo.Add(command);
        _gestureOpen = command is IMergeableUndoCommand;
        Tell(command);
    }

    /// <summary>Stops the next mergeable command from folding into the last one, as releasing a slider does.</summary>
    public void EndGesture() => _gestureOpen = false;

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _gestureOpen = false;
        var cmd = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        cmd.Undo();
        _redo.Add(cmd);
        Tell(cmd);
        return true;
    }

    /// <summary>
    ///     Takes back one of the <see cref="Done" /> edits and keeps those that came after it. That's a step of its own to
    ///     undo. Returns the later edit that stands in the way when it can't, or null.
    /// </summary>
    public IUndoCommand? TakeBack(IUndoCommand edit)
    {
        var at = _undo.LastIndexOf(edit);
        if (at < 0) throw new ArgumentException("It isn't one of the edits that can be undone.", nameof(edit));
        if (at == _undo.Count - 1)
        {
            Undo();
            return null;
        }
        // An edit and what took it back later leave things as they were.
        var gone = new HashSet<IUndoCommand>();
        foreach (var command in _undo)
            if (command is TakeBackCommand back) gone.UnionWith([back, back.Edit]);
        var touched = edit.Touched?.ToHashSet();
        for (var i = at + 1; i < _undo.Count; i++)
            if (!gone.Contains(_undo[i]) && (touched is null || _undo[i].Touched?.Any(touched.Contains) != false))
                return _undo[i];
        var takeBack = new TakeBackCommand(edit);
        takeBack.Redo();
        _gestureOpen = false;
        Push(takeBack);
        return null;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _gestureOpen = false;
        var cmd = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        cmd.Redo();
        _undo.Add(cmd);
        Tell(cmd);
        return true;
    }

    private void Tell(IUndoCommand command)
    {
        _doneAt.AddOrUpdate(command, new StrongBox<long>(++_clock));
        Changed?.Invoke(command.Touched?.ToArray());
    }

    /// <summary>Notes that somebody else changed these things. Undoing an edit of them from before would take that back too.</summary>
    public void NoteOthers(IEnumerable<object> things, string who)
    {
        _clock++;
        foreach (var thing in things) _others[thing] = (_clock, who);
        _gestureOpen = false;
        MarkUnsaved();
    }

    /// <summary>Who changed what <paramref name="edit" /> touches after it was done or undone, or null.</summary>
    public string? ChangedSince(IUndoCommand edit)
    {
        if (_others.Count == 0) return null;
        var at = _doneAt.TryGetValue(edit, out var done) ? done.Value : 0;
        if (edit.Touched is { } touched)
        {
            foreach (var thing in touched)
                if (_others.TryGetValue(thing, out var other) && other.At > at) return other.Who;
            return null;
        }
        foreach (var other in _others.Values)
            if (other.At > at) return other.Who;
        return null;
    }

    /// <summary>
    ///     Forgets the edit that is next to undo or redo when somebody else changed the same things since. Returns who did,
    ///     or null when it can be undone or redone.
    /// </summary>
    public string? DropChangedByOthers(bool redo = false)
    {
        var from = redo ? _redo : _undo;
        if (from.Count == 0 || ChangedSince(from[^1]) is not { } who) return null;
        var edit = from[^1];
        from.RemoveAt(from.Count - 1);
        // Edits from before it would take back what it did.
        NoteOthers(edit.Touched ?? [], who);
        return who;
    }

    public void MarkSaved()
    {
        _gestureOpen = false;
        _savedIndex = _undo.Count;
    }

    /// <summary>Marks the level as differing from what is on disk with nothing to undo, as recovering an autosave does.</summary>
    public void MarkUnsaved() => _savedIndex = Unreachable;

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _others.Clear();
        _savedIndex = 0;
        _gestureOpen = false;
    }
}
