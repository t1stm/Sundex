using Sundex.Engine.Renderer.Scene;

namespace Sundex.Render3D;

/// <summary>
///     Levels of detail: links from a mesh to a cheaper one that its instances draw once they look small. Size is
///     an instance's bounding-sphere diameter over the screen height, seen from the camera, so shadow cascades
///     pick the same level as the view. Links chain.
/// </summary>
public sealed class MeshLods
{
    // Culling follows at most this many links from an instance's own mesh.
    internal const int MaxChain = 8;

    private readonly Dictionary<int, (int Next, float MinScreenSize)> _links = [];

    /// <summary>Number of registered mesh-to-LOD links.</summary>
    public int Count => _links.Count;

    internal int Version { get; private set; }

    /// <summary>
    ///     Draws <paramref name="next" /> in place of <paramref name="mesh" /> for instances that cover less than
    ///     <paramref name="minScreenSize" /> of the screen's height.
    /// </summary>
    public void Link(MeshHandle mesh, MeshHandle next, float minScreenSize)
    {
        _links[mesh.Id] = (next.Id, minScreenSize);
        Version++;
    }

    /// <summary>
    ///     The screen size to give <see cref="Link" /> for a cooked level with <paramref name="screenError" />, its error over its
    ///     size: where the error is about 2 pixels high at 1080p. Always below <paramref name="previous" />, that of the level before it.
    /// </summary>
    public static float ScreenSize(float screenError, int extraLodIndex, float previous)
    {
        var raw = screenError > 1e-4f
            ? 0.0025f / screenError
            : 0.18f / (1 << Math.Min(extraLodIndex, 6));
        var clamped = Math.Clamp(raw, 0.005f, 0.5f);
        if (clamped >= previous)
            clamped = MathF.Max(0.002f, previous * 0.5f);
        return clamped;
    }

    /// <summary>Removes every registered LOD link.</summary>
    public void Clear()
    {
        if (_links.Count == 0) return;
        _links.Clear();
        Version++;
    }

    /// <summary>Removes any LOD link whose source or target mesh ID is at or above <paramref name="minMeshId" />.</summary>
    public void RemoveFrom(int minMeshId)
    {
        if (_links.Count == 0) return;
        List<int>? stale = null;
        foreach (var (meshId, link) in _links)
        {
            if (meshId >= minMeshId || link.Next >= minMeshId)
                (stale ??= []).Add(meshId);
        }
        if (stale is null) return;
        foreach (var id in stale) _links.Remove(id);
        Version++;
    }

    /// <summary>What <see cref="Link" /> has set for a mesh.</summary>
    public bool TryGetNext(int mesh, out int next, out float minScreenSize)
    {
        var found = _links.TryGetValue(mesh, out var link);
        (next, minScreenSize) = link;
        return found;
    }
}
