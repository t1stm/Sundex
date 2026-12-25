using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Graphs;

/// <summary>Adds, changes or removes one of the level's graphs, as its text before and after.</summary>
public sealed class GraphFileCommand(LevelRuntime runtime, string path, string description, string? before, string? after) : IUndoCommand
{
    public string Description { get; } = description;
    public IEnumerable<object> Touched => [path];
    public void Undo() => Apply(before);
    public void Redo() => Apply(after);

    private void Apply(string? json)
    {
        if (json is null) runtime.Level.Graphs.Remove(path);
        else runtime.Level.Graphs[path] = json;
    }
}
