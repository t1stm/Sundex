using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Mcp;

/// <summary>A kind of thing in a level that has fields and an ID: how to list it, and how to put one in, change it or take it out.</summary>
/// <param name="Set">
///     Makes one that's there (or null) into another (or null) and gives the index it's at, or was at when it's taken out.
///     An index says where a new one goes, or -1 for the end.
/// </param>
internal sealed record EntityKind(
    string Name,
    string What,
    Type Type,
    Func<Level, IEnumerable<object>> All,
    Func<object, string> IdOf,
    Func<LevelRuntime, object?, object?, int, int> Set,
    Func<object> New)
{
    /// <summary>Splines, whose edits carry the ground, props and junctions along. The editor makes those itself.</summary>
    public const string SplineName = "spline";

    public static readonly EntityKind[] Everything =
    [
        Of("object", "A placed model, or an empty group with children. 'mesh' is an asset path from list_assets or an import. Children (parentId) are in world space, and are carried along when their parent moves.",
            l => l.Objects, o => o.Id,
            (r, o, i) => r.AddObject(o, i), (r, o) => r.UpdateObject(o), (r, id) => r.RemoveObject(id, out var at) is null ? -1 : at),
        Of("light", "A point or spot light. 'color' is linear RGB, 'intensity' candela (a lantern has about 60 to 200, a street lamp 500 to 1500), 'nightOnly' turns it off by day. A spot at rotation 0 shines along -Z; rotation [-90,0,0] points it down.",
            l => l.Lights, o => o.Id,
            (r, o, i) => r.AddLight(o, i), (r, o) => r.UpdateLight(o), (r, id) => r.RemoveLight(id, out var at) is null ? -1 : at),
        Of("volume", "A box, sphere or polygon region: Trigger, Blocker, Audio, Fog (properties.density), VegetationExclusion (keeps grass and trees out) or PostProcess (properties.exposure in EV, properties.tonemapper).",
            l => l.Volumes, o => o.Id,
            (r, o, i) => r.AddVolume(o, i), (r, o) => r.UpdateVolume(o), (r, id) => r.RemoveVolume(id, out var at) is null ? -1 : at),
        Of("audio_emitter", "A looping or one-shot sound at a place. 'clip' is an audio asset path.",
            l => l.AudioEmitters, o => o.Id,
            (r, o, i) => r.AddAudioEmitter(o, i), (r, o) => r.UpdateAudioEmitter(o), (r, id) => r.RemoveAudioEmitter(id, out var at) is null ? -1 : at),
        Of("water_body", "A lake (box from 'center' and 'halfExtents', or 'polygon' of [x,z]), an ocean, or river water that follows the spline 'splineId'. 'elevation' is the height of the surface; for a river it's relative to the spline. It doesn't dig its bed: sculpt the ground lower than the surface first.",
            l => l.WaterBodies, o => o.Id,
            (r, o, i) => r.AddWaterBody(o, i), (r, o) => r.UpdateWaterBody(o), (r, id) => r.RemoveWaterBody(id, out var at) is null ? -1 : at),
        Of("decal", "A texture projected onto whatever is in its box, along its -Y. 'scale' is the size of the box. Textures are asset paths, as import_texture gives.",
            l => l.Decals, o => o.Id,
            (r, o, i) => r.AddDecal(o, i), (r, o) => r.UpdateDecal(o), (r, id) => r.RemoveDecal(id, out var at) is null ? -1 : at),
        Of("probe", "A reflection probe for an interior: a box or sphere with its own baked reflections. Bake them with bake(what: \"probes\").",
            l => l.Probes, o => o.Id,
            (r, o, i) => r.AddProbe(o, i), (r, o) => r.UpdateProbe(o), (r, id) => r.RemoveProbe(id, out var at) is null ? -1 : at),
        new(SplineName, "A path: a road, trail, river, fence line or custom one. Make one with create_spline. 'road' holds the paving (see set_road). 'stamp' shows that it shapes the ground.",
            typeof(LevelSpline), l => l.Splines, o => ((LevelSpline)o).Id.ToString(),
            (_, _, _, _) => throw new InvalidOperationException("Splines are edited by the editor."), () => new LevelSpline()),
        InList("bookmark", "A named camera view that's saved in the level, for people to jump to. Give a 'target' [x, y, z] to look at instead of yaw and pitch.", l => l.Bookmarks, o => o.Id),
        InList("off_mesh_link", "A link that lets agents of the navigation mesh jump or climb between two places.", l => l.OffMeshLinks, o => o.Id),
        new("spawn", "Where a player starts, as [x, z] with a yaw. The first one is the level's default.",
            typeof(LevelSpawn), l => l.Spawns.Cast<object>(), o => ((LevelSpawn)o).Id,
            (r, before, after, index) => SetIn(r.Level.Spawns, s => s.Id == ((LevelSpawn)(after ?? before)!).Id, after is LevelSpawn spawn ? spawn : null, index),
            () => new LevelSpawn(default) { Id = Guid.NewGuid().ToString("N")[..8] })
    ];

    /// <summary>So many of them, in words: "3 water bodies".</summary>
    public string Counted(int count)
    {
        var name = Name.Replace('_', ' ');
        return count == 1 ? $"1 {name}" : $"{count} {(name.EndsWith('y') ? name[..^1] + "ies" : name + "s")}";
    }

    public static EntityKind Named(string name) =>
        Array.Find(Everything, k => string.Equals(k.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"There's no kind '{name}'. Kinds: {string.Join(", ", Everything.Select(k => k.Name))}.");

    private static EntityKind Of<T>(string name, string what, Func<Level, List<T>> all, Func<T, Guid> idOf,
        Action<LevelRuntime, T, int> add, Action<LevelRuntime, T> update, Func<LevelRuntime, Guid, int> remove) where T : class, new() =>
        new(name, what, typeof(T), all, o => idOf((T)o).ToString(), (runtime, before, after, index) =>
        {
            if (after is null) return remove(runtime, idOf((T)before!));
            if (before is null) add(runtime, (T)after, index);
            else update(runtime, (T)after);
            return index;
        }, () => new T());

    // For what nothing has to be told about.
    private static EntityKind InList<T>(string name, string what, Func<Level, List<T>> all, Func<T, Guid> idOf) where T : class, new() =>
        new(name, what, typeof(T), all, o => idOf((T)o).ToString(),
            (runtime, before, after, index) => SetIn(all(runtime.Level), o => idOf(o) == idOf((T)(after ?? before)!), (T?)after, index), () => new T());

    private static int SetIn<T>(List<T> list, Predicate<T> isIt, object? after, int index)
    {
        var at = list.FindIndex(isIt);
        if (after is null)
        {
            if (at >= 0) list.RemoveAt(at);
            return at;
        }
        if (at >= 0) list[at] = (T)after;
        else list.Insert(index >= 0 && index <= list.Count ? index : list.Count, (T)after);
        return index;
    }
}

/// <summary>Things of any kind but splines that were added (nothing before), changed or removed (nothing after) together.</summary>
internal sealed class EntitiesCommand(LevelRuntime runtime, string description, Action onApplied) : IUndoCommand
{
    private readonly List<(EntityKind Kind, object? Before, object? After, int Index)> _changes = [];

    public string Description { get; } = description;
    public int Count => _changes.Count;

    /// <summary>What it changes as it was after, or before if it took it out.</summary>
    public IEnumerable<object> Items => _changes.Select(c => (c.After ?? c.Before)!);
    public IEnumerable<object> Touched => _changes.Select(c => Guid.TryParse(c.Kind.IdOf((c.After ?? c.Before)!), out var id) ? (object)id : c.Kind.IdOf((c.After ?? c.Before)!));

    /// <summary>Makes the change, and keeps it to undo.</summary>
    public void Apply(EntityKind kind, object? before, object? after) =>
        _changes.Add((kind, before, after, kind.Set(runtime, before, after, -1)));

    public void Undo()
    {
        for (var i = _changes.Count - 1; i >= 0; i--)
        {
            var (kind, before, after, index) = _changes[i];
            var at = kind.Set(runtime, after, before, index);
            if (before is null) _changes[i] = (kind, before, after, at);
        }
        onApplied();
    }

    public void Redo()
    {
        for (var i = 0; i < _changes.Count; i++)
        {
            var (kind, before, after, index) = _changes[i];
            var at = kind.Set(runtime, before, after, index);
            if (after is null) _changes[i] = (kind, before, after, at);
        }
        onApplied();
    }
}
