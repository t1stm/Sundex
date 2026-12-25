using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Terrain;

/// <summary>
///     What an edit adds (nothing before), changes or removes (nothing after) among a level's prefab instances and the
///     objects, lights and volumes in them. Each is in it once, with how it was first and how it ended up.
/// </summary>
public sealed class PrefabChanges
{
    /// <param name="Index">Where in the level's list it goes when it's added, or -1 for the end.</param>
    public readonly record struct Entry(object? Before, object? After, int Index = -1);

    private readonly List<Entry> _entries = [];
    private readonly Dictionary<Guid, int> _at = [];

    public int Count => _entries.Count;
    public IEnumerable<object> Ids => _at.Keys.Select(id => (object)id);

    public Entry this[int index]
    {
        get => _entries[index];
        set => _entries[index] = value;
    }

    public void Add(object? before, object? after, int index = -1)
    {
        var id = IdOf(before ?? after!);
        if (_at.TryGetValue(id, out var at))
        {
            _entries[at] = _entries[at] with { After = after, Index = index };
            return;
        }
        _at[id] = _entries.Count;
        _entries.Add(new Entry(before, after, index));
    }

    /// <summary>Takes in changes made after these.</summary>
    public void Add(PrefabChanges later)
    {
        foreach (var entry in later._entries) Add(entry.Before, entry.After, entry.Index);
    }

    private static Guid IdOf(object item) => item switch
    {
        LevelPrefabInstance instance => instance.Id,
        LevelObject obj => obj.Id,
        LevelLight light => light.Id,
        LevelVolume volume => volume.Id,
        _ => throw new ArgumentException($"{item.GetType().Name} isn't part of a prefab.", nameof(item))
    };
}

/// <summary>The prefab instances scattered along splines: what placing, following and removing them changes.</summary>
public static class SplinePrefabs
{
    /// <summary>
    ///     Scatters the prefab at <paramref name="prefabPath" /> along a spline. The same prefab already scattered on the
    ///     same side takes the new spacing and offset instead of getting a second row.
    /// </summary>
    public static PrefabChanges Scatter(World world, LevelSpline spline, string prefabPath, LevelPrefab prefab, Level level)
    {
        var changes = new PrefabChanges();
        var parts = PartsAlong(level, spline.Id);
        var row = new List<LevelPrefabInstance>();
        foreach (var instance in level.PrefabInstances)
        {
            if (instance.SplineLink is not { } existing || existing.SplineId != spline.Id ||
                MathF.Sign(existing.Offset.X) != MathF.Sign(spline.ScatterOffset.X) ||
                !string.Equals(instance.PrefabPath, prefabPath, StringComparison.OrdinalIgnoreCase))
                continue;
            // One with nothing left in it makes room for a whole one.
            if (parts.ContainsKey(instance.Id)) row.Add(instance);
            else changes.Add(instance, null);
        }
        Place(world, spline, SplineTool.LinkTo(spline, row.Count > 0 ? row[0].SplineLink!.SetId : Guid.NewGuid()),
            prefabPath, _ => prefab, row, parts, changes);
        return changes;
    }

    /// <summary>
    ///     What has to change for the prefabs along a spline to stand along it and on the ground again.
    ///     <paramref name="load" /> gets a prefab for places past a row's end, or null to leave them empty.
    /// </summary>
    public static PrefabChanges Follow(World world, LevelSpline spline, Level level, Func<string, LevelPrefab?> load)
    {
        var changes = new PrefabChanges();
        var rows = new Dictionary<Guid, List<LevelPrefabInstance>>();
        foreach (var instance in level.PrefabInstances)
        {
            if (instance.SplineLink is not { } link || link.SplineId != spline.Id) continue;
            if (!rows.TryGetValue(link.SetId, out var row)) rows[link.SetId] = row = [];
            row.Add(instance);
        }
        if (rows.Count == 0) return changes;
        var parts = PartsAlong(level, spline.Id);
        foreach (var row in rows.Values)
            Place(world, spline, row[0].SplineLink!, row[0].PrefabPath, load, row, parts, changes);
        return changes;
    }

    /// <summary>Removes every prefab scattered along the spline with <paramref name="splineId" />.</summary>
    public static PrefabChanges Remove(Level level, Guid splineId)
    {
        var changes = new PrefabChanges();
        var parts = PartsAlong(level, splineId);
        foreach (var instance in level.PrefabInstances)
            if (instance.SplineLink?.SplineId == splineId)
                Remove(instance, parts, changes);
        return changes;
    }

    private static void Remove(LevelPrefabInstance instance, Dictionary<Guid, List<object>> parts, PrefabChanges changes)
    {
        changes.Add(instance, null);
        if (!parts.TryGetValue(instance.Id, out var members)) return;
        foreach (var part in members) changes.Add(part, null);
    }

    // Moves a row of prefabs to their places along the spline, adds whole ones for places past its end, and drops the
    // ones past the spline's end. What was edited in one moves along with it.
    private static void Place(World world, LevelSpline spline, SplinePropLink link, string prefabPath,
        Func<string, LevelPrefab?> load, List<LevelPrefabInstance> row, Dictionary<Guid, List<object>> parts, PrefabChanges changes)
    {
        // Too few points to be a line: they wait where they are for the next one.
        if (spline.Points.Count < 2) return;
        var places = SplineTool.Places(world, spline, link);
        for (var i = 0; i < row.Count; i++)
        {
            if (i >= places.Count)
            {
                Remove(row[i], parts, changes);
                continue;
            }
            var before = row[i];
            var after = before with
            {
                SplineLink = link,
                Position = places[i].Position,
                Rotation = link.AlignTangent ? new Vector3(0f, places[i].Yaw, 0f) : before.Rotation
            };
            if (after == before) continue;
            changes.Add(before, after);
            if (after.Position == before.Position && after.Rotation == before.Rotation) continue;
            if (!parts.TryGetValue(before.Id, out var members)) continue;
            foreach (var part in members) changes.Add(part, Carry(part, before, after));
        }

        if (places.Count <= row.Count || load(prefabPath) is not { } prefab) return;
        for (var i = row.Count; i < places.Count; i++)
        {
            var instance = new LevelPrefabInstance
            {
                PrefabPath = prefabPath,
                Name = prefab.Name,
                Position = places[i].Position,
                Rotation = link.AlignTangent ? new Vector3(0f, places[i].Yaw, 0f) : Vector3.Zero,
                SplineLink = link
            };
            // ponytail: a prefab's vegetation exclusions stay out, since the level can't tell whose they are to move them.
            // The editor makes no prefabs with any; objects clear vegetation with their own padding, which does follow.
            var placed = prefab.Instantiate(prefabPath, instance.Position, instance.Rotation, existingInstance: instance);
            changes.Add(null, instance);
            foreach (var obj in placed.Objects) changes.Add(null, obj);
            foreach (var light in placed.Lights) changes.Add(null, light);
            foreach (var volume in placed.Volumes) changes.Add(null, volume);
        }
    }

    private static object Carry(object part, LevelPrefabInstance from, LevelPrefabInstance to)
    {
        switch (part)
        {
            case LevelObject obj:
            {
                var (position, rotation) = LevelPrefab.Carry(from, to, obj.Position, obj.Rotation);
                return obj with { Position = position, Rotation = rotation };
            }
            case LevelLight light:
            {
                var (position, rotation) = LevelPrefab.Carry(from, to, light.Position, light.Rotation);
                return light with { Position = position, Rotation = rotation };
            }
            case LevelVolume volume:
            {
                var (position, rotation) = LevelPrefab.Carry(from, to, volume.Position, volume.Rotation);
                return volume with { Position = position, Rotation = rotation };
            }
            default:
                return part;
        }
    }

    // What's in each prefab instance along the spline: its members and everything put under them since.
    private static Dictionary<Guid, List<object>> PartsAlong(Level level, Guid splineId)
    {
        var parts = new Dictionary<Guid, List<object>>();
        var along = new HashSet<Guid>();
        foreach (var instance in level.PrefabInstances)
            if (instance.SplineLink?.SplineId == splineId)
                along.Add(instance.Id);
        if (along.Count == 0) return parts;

        var owners = new Dictionary<Guid, Guid>();
        foreach (var obj in level.Objects)
            if (obj.PrefabInstanceId is { } id && along.Contains(id))
                owners[obj.Id] = id;
        // Parents can come after their children in the list, so repeat until nothing more joins.
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var obj in level.Objects)
                if (obj.ParentId is { } parent && owners.TryGetValue(parent, out var owner) && owners.TryAdd(obj.Id, owner))
                    grew = true;
        }

        foreach (var obj in level.Objects)
            if (owners.TryGetValue(obj.Id, out var owner))
                Add(owner, obj);
        foreach (var light in level.Lights)
            if (light.PrefabInstanceId is { } id && along.Contains(id))
                Add(id, light);
        foreach (var volume in level.Volumes)
            if (volume.PrefabInstanceId is { } id && along.Contains(id))
                Add(id, volume);
        return parts;

        void Add(Guid instance, object part)
        {
            if (!parts.TryGetValue(instance, out var list)) parts[instance] = list = [];
            list.Add(part);
        }
    }
}
