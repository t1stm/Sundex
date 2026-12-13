using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public interface IUndoCommand
{
    string Description { get; }
    void Undo();
    void Redo();
}

/// <summary>Undo/redo command holding immutable before/after <see cref="LevelChunk" /> references for one brush stroke.</summary>
public sealed class ChunkEditCommand(
    Level level,
    string description,
    IReadOnlyList<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)> changes) : IUndoCommand
{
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

/// <summary>Undo/redo command for arbitrary state transitions (objects, materials, etc.).</summary>
public sealed class ActionUndoCommand(string description, Action undo, Action redo) : IUndoCommand
{
    public string Description { get; } = description;
    public void Undo() => undo();
    public void Redo() => redo();
}

/// <summary>Bounded undo/redo stack tracking dirty (unsaved) state.</summary>
public sealed class UndoStack(int maxDepth = 128)
{
    private readonly List<IUndoCommand> _undo = [];
    private readonly List<IUndoCommand> _redo = [];
    private int _savedIndex;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool IsDirty => _undo.Count != _savedIndex;

    public void Push(IUndoCommand command)
    {
        _redo.Clear();
        if (_undo.Count >= maxDepth)
        {
            _undo.RemoveAt(0);
            _savedIndex = Math.Max(-1, _savedIndex - 1);
        }
        _undo.Add(command);
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        var cmd = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        cmd.Undo();
        _redo.Add(cmd);
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var cmd = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        cmd.Redo();
        _undo.Add(cmd);
        return true;
    }

    public void MarkSaved() => _savedIndex = _undo.Count;

    public void MarkDirty() => _savedIndex = -1;

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _savedIndex = 0;
    }
}
