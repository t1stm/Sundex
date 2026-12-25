using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>What was chosen for the junctions of a level, by place. Any thread may look while one syncs it.</summary>
internal sealed class JunctionIndex
{
    // How far a junction may be from the place that something was chosen for.
    public const float Reach = 6f;

    private LevelJunction[] _all = [];
    private volatile Dictionary<(int X, int Z), List<LevelJunction>> _cells = [];

    /// <summary>Takes up those of the level.</summary>
    /// <returns>Those that came, went or changed, or null when none did.</returns>
    public HashSet<LevelJunction>? Sync(ReadOnlySpan<LevelJunction> junctions)
    {
        var isSame = junctions.Length == _all.Length;
        for (var i = 0; i < junctions.Length && isSame; i++) isSame = ReferenceEquals(junctions[i], _all[i]);
        if (isSame) return null;
        var changed = new HashSet<LevelJunction>(_all, ReferenceEqualityComparer.Instance);
        changed.SymmetricExceptWith(junctions.ToArray());
        var cells = new Dictionary<(int X, int Z), List<LevelJunction>>();
        foreach (var junction in junctions)
            (CollectionsMarshal.GetValueRefOrAddDefault(cells, CellAt(junction.Position), out _) ??= []).Add(junction);
        (_all, _cells) = (junctions.ToArray(), cells);
        return changed;
    }

    /// <summary>What was chosen for the junction at a place, or null.</summary>
    public LevelJunction? At(Vector2 at)
    {
        var cells = _cells;
        if (cells.Count == 0) return null;
        var (x, z) = CellAt(at);
        LevelJunction? found = null;
        var best = Reach * Reach;
        for (var dz = -1; dz <= 1; dz++)
        for (var dx = -1; dx <= 1; dx++)
            if (cells.TryGetValue((x + dx, z + dz), out var there))
                foreach (var junction in there)
                    if ((junction.Position - at).LengthSquared is var away && away < best) (found, best) = (junction, away);
        return found;
    }

    /// <summary>The cell of a place, 32 m wide.</summary>
    public static (int X, int Z) CellAt(Vector2 at) => ((int)MathF.Floor(at.X / 32f), (int)MathF.Floor(at.Y / 32f));
}
