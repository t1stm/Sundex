using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Session;

/// <summary>
///     One person's copy of a level that several edit at once. The host's copy decides: a guest changes its own at once
///     and sends the change, the host puts all changes in one order and sends everybody how the changed things are now.
///     Knows nothing of the network. Used on the main thread only.
/// </summary>
internal sealed class SharedLevel
{
    private readonly Level _level;
    private readonly LevelRuntime? _runtime;
    private readonly bool _decides;

    // A guest's: the ground as the host knows it from this copy, and the changes that the host hasn't answered yet.
    private readonly Dictionary<Vector2i, ChunkGround> _known = [];
    private readonly Queue<(long Id, IReadOnlyList<object> Keys)> _waiting = [];
    private readonly Dictionary<object, int> _waitingKeys = [];
    private long _lastId;

    public SharedLevel(Level level, LevelRuntime? runtime, bool decides)
    {
        (_level, _runtime, _decides) = (level, runtime, decides);
        if (decides) return;
        foreach (var chunk in level.Chunks.Concat(level.ChunksOnTop)) _known.TryAdd(chunk.Coord, ChunkGround.Of(level, chunk.Coord));
    }

    /// <summary>The changes of a guest that the host hasn't answered yet.</summary>
    public int Waiting => _waiting.Count;

    /// <summary>Reads how things that were changed here are now, to send it. The ID is what the host's answer will name.</summary>
    public (long Id, LevelPatch Patch) Read(IEnumerable<object> keys)
    {
        var all = WithPrefabs(keys);
        if (_decides) return (0, LevelPatch.Read(_level, all));
        var patch = LevelPatch.Read(_level, all, coord => _known.GetValueOrDefault(coord));
        foreach (var key in patch.Keys)
        {
            _waitingKeys[key] = _waitingKeys.GetValueOrDefault(key) + 1;
            if (key is Vector2i coord) _known[coord] = ChunkGround.Of(_level, coord);
        }
        _waiting.Enqueue((++_lastId, patch.Keys));
        return (_lastId, patch);
    }

    /// <summary>The host takes a guest's change. Returns what everybody has to hear, that guest included.</summary>
    public LevelPatch Take(LevelPatch patch, out string? refused)
    {
        refused = null;
        try
        {
            // The host's libraries are folders of their computer, which nobody else may choose.
            return LevelPatch.Read(_level, patch.Apply(_level, _runtime, decides: true, skip: key => key is LevelPatch.ImportsKey));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever a guest sends, the host's editor goes on. The guest gets the things back as they are here.
            refused = ex.Message;
            return LevelPatch.Read(_level, patch.Keys);
        }
    }

    /// <summary>A guest follows the host. Things that it changed again since are left until the host answers that.</summary>
    /// <param name="answers">The ID of this guest's change that this answers, or 0.</param>
    public void Follow(LevelPatch patch, long answers)
    {
        while (answers > 0 && _waiting.Count > 0 && _waiting.Peek().Id <= answers)
            foreach (var key in _waiting.Dequeue().Keys)
                if (_waitingKeys[key] == 1) _waitingKeys.Remove(key);
                else _waitingKeys[key]--;
        foreach (var key in patch.Apply(_level, _runtime, decides: false, skip: _waitingKeys.ContainsKey))
            if (key is Vector2i coord) _known[coord] = ChunkGround.Of(_level, coord);
    }

    // Editing a member of a prefab instance changes the instance's overrides along with it.
    private HashSet<object> WithPrefabs(IEnumerable<object> keys)
    {
        var all = keys.ToHashSet();
        if (_level.PrefabInstances.Count == 0) return all;
        var instances = new HashSet<Guid>();
        foreach (var obj in _level.Objects)
            if (obj.PrefabInstanceId is { } id && all.Contains(obj.Id)) instances.Add(id);
        foreach (var light in _level.Lights)
            if (light.PrefabInstanceId is { } id && all.Contains(light.Id)) instances.Add(id);
        foreach (var volume in _level.Volumes)
            if (volume.PrefabInstanceId is { } id && all.Contains(volume.Id)) instances.Add(id);
        foreach (var id in instances) all.Add(id);
        return all;
    }
}
