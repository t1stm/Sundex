using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>One object entry stored inside a <see cref="LevelPrefab" />, with transforms relative to the prefab pivot.</summary>
public sealed record PrefabObjectEntry
{
    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public string LocalId { get; init; } = "";
    public string? ParentLocalId { get; init; }
    public string Name { get; init; } = "Object";
    public string Mesh { get; init; } = "";
    public Vector3 Position { get; init; }
    public Vector3 Rotation { get; init; }
    public Vector3 Scale { get; init; } = Vector3.One;
    public string Layer { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool Static { get; init; } = true;
    public bool CastShadows { get; init; } = true;
    public ColliderMode Collider { get; init; } = ColliderMode.None;
    public float ClearVegetationPadding { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;
    public IReadOnlyList<LevelComponentData> Components { get; init; } = [];
    public IReadOnlyList<LevelGraphRef> Graphs { get; init; } = [];
}

/// <summary>One light entry stored inside a <see cref="LevelPrefab" />, with transforms relative to the prefab pivot.</summary>
public sealed record PrefabLightEntry
{
    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public string LocalId { get; init; } = "";
    public string? ParentLocalId { get; init; }
    public string Name { get; init; } = "Light";
    public LevelLightType Type { get; init; } = LevelLightType.Point;
    public Vector3 Position { get; init; }
    public Vector3 Rotation { get; init; }
    public Vector3 Color { get; init; } = LevelLight.KelvinToLinearRgb(LevelLight.LanternKelvin);
    public float Intensity { get; init; } = LevelLight.DefaultIntensityCandela;
    public float Radius { get; init; } = 16f;
    public float InnerConeDegrees { get; init; } = 22f;
    public float OuterConeDegrees { get; init; } = 38f;
    public bool NightOnly { get; init; }
    public LightTimeCurve? TimeCurve { get; init; }
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;
}

/// <summary>One volume entry stored inside a <see cref="LevelPrefab" />, with transforms relative to the prefab pivot.</summary>
public sealed record PrefabVolumeEntry
{
    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public string LocalId { get; init; } = "";
    public string? ParentLocalId { get; init; }
    public string Name { get; init; } = "Volume";
    public LevelVolumeKind Kind { get; init; } = LevelVolumeKind.Trigger;
    public LevelVolumeShape Shape { get; init; } = LevelVolumeShape.Box;
    public Vector3 Position { get; init; }
    public Vector3 Rotation { get; init; }
    public Vector3 Extents { get; init; } = new(4f, 3f, 4f);
    public IReadOnlyList<Vector2> Polygon { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;
}

/// <summary>Per-member override diff stored on a <see cref="LevelPrefabInstance" />.</summary>
public sealed record PrefabMemberOverride
{
    public string? Name { get; init; }
    public string? Mesh { get; init; }
    public Vector3? Position { get; init; }
    public Vector3? Rotation { get; init; }
    public Vector3? Scale { get; init; }
    public string? Layer { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public bool? Static { get; init; }
    public bool? CastShadows { get; init; }
    public ColliderMode? Collider { get; init; }
    public float? ClearVegetationPadding { get; init; }

    // Light overrides
    public LevelLightType? LightType { get; init; }
    public Vector3? Color { get; init; }
    public float? Intensity { get; init; }
    public float? Radius { get; init; }
    public float? InnerConeDegrees { get; init; }
    public float? OuterConeDegrees { get; init; }
    public bool? NightOnly { get; init; }
    public LightTimeCurve? TimeCurve { get; init; }
    public bool? Enabled { get; init; }

    // Volume overrides
    public LevelVolumeKind? VolumeKind { get; init; }
    public LevelVolumeShape? VolumeShape { get; init; }
    public Vector3? Extents { get; init; }

    // Per-key property overrides (merged over prefab defaults) and removed keys.
    public IReadOnlyDictionary<string, JsonElement>? Properties { get; init; }
    public IReadOnlyList<string>? RemovedProperties { get; init; }

    // Per-type component overrides (merged over prefab defaults by Type key) and removed component type IDs.
    public IReadOnlyList<LevelComponentData>? Components { get; init; }
    public IReadOnlyList<string>? RemovedComponents { get; init; }

    /// <summary>All the graphs of the member when they differ from the prefab's.</summary>
    public IReadOnlyList<LevelGraphRef>? Graphs { get; init; }

    public bool IsEmpty =>
        Name is null && Mesh is null && Position is null && Rotation is null && Scale is null
        && Layer is null && Tags is null && Static is null && CastShadows is null && Collider is null && ClearVegetationPadding is null
        && LightType is null && Color is null && Intensity is null && Radius is null
        && InnerConeDegrees is null && OuterConeDegrees is null && NightOnly is null && TimeCurve is null && Enabled is null
        && VolumeKind is null && VolumeShape is null && Extents is null
        && (Properties is null || Properties.Count == 0)
        && (RemovedProperties is null || RemovedProperties.Count == 0)
        && (Components is null || Components.Count == 0)
        && (RemovedComponents is null || RemovedComponents.Count == 0)
        && Graphs is null;
}

/// <summary>A placed prefab instance tracked in <see cref="Level.PrefabInstances" />.</summary>
public sealed record LevelPrefabInstance
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string PrefabPath { get; init; } = "";
    public string Name { get; init; } = "Prefab";
    public Vector3 Position { get; init; }
    public Vector3 Rotation { get; init; }
    public Vector3 Scale { get; init; } = Vector3.One;

    /// <summary>The spline this instance was scattered along and follows, or null for one placed on its own.</summary>
    public SplinePropLink? SplineLink { get; init; }

    public Dictionary<string, PrefabMemberOverride> Overrides { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Result of instantiating a <see cref="LevelPrefab" /> into concrete level entities.</summary>
public sealed record PrefabInstantiation(
    LevelPrefabInstance Instance,
    List<LevelObject> Objects,
    List<LevelLight> Lights,
    List<LevelVolume> Volumes,
    List<VegetationExclusion> Exclusions);

/// <summary>
///     Reusable group of objects, lights, volumes, and vegetation exclusions saved as <c>Prefabs/*.snx.prefab</c>.
///     Instances keep per-member override diffs so edits to the prefab propagate to all non-overridden fields.
/// </summary>
public sealed class LevelPrefab
{
    public const string PrefabsDirName = "Prefabs";
    public const string FileExtension = ".snx.prefab";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Name { get; set; } = "Prefab";
    public List<PrefabObjectEntry> Objects { get; } = [];
    public List<PrefabLightEntry> Lights { get; } = [];
    public List<PrefabVolumeEntry> Volumes { get; } = [];
    public List<VegetationExclusion> Exclusions { get; } = [];

    /// <summary>
    ///     Creates a prefab from selected entities, converting transforms into local coordinates around
    ///     <paramref name="pivot" />, turned and scaled by <paramref name="rotation" /> and <paramref name="scale" />. The
    ///     pivot is by default the object the others are under, so placing the prefab puts that object at the cursor, or
    ///     the centroid when there's no such object.
    /// </summary>
    public static (LevelPrefab Prefab, Vector3 Pivot) CreateFromSelection(
        string name,
        IReadOnlyList<LevelObject> objects,
        IReadOnlyList<LevelLight> lights,
        IReadOnlyList<LevelVolume> volumes,
        IReadOnlyList<VegetationExclusion>? exclusions = null,
        Vector3? pivot = null,
        Vector3 rotation = default,
        Vector3? scale = null)
    {
        var rootScale = scale ?? Vector3.One;
        var prefab = new LevelPrefab { Name = string.IsNullOrWhiteSpace(name) ? "Prefab" : name.Trim() };
        var memberIds = MemberIds(objects, o => o.PrefabMemberId, "obj");
        var lightIds = MemberIds(lights, l => l.PrefabMemberId, "light");
        var volumeIds = MemberIds(volumes, v => v.PrefabMemberId, "vol");
        var objIds = new Dictionary<Guid, string>();
        for (var i = 0; i < objects.Count; i++)
            objIds[objects[i].Id] = memberIds[i];
        var origin = pivot ?? DefaultPivot(objects, lights, volumes, objIds);

        for (var i = 0; i < objects.Count; i++)
        {
            var o = objects[i];
            DecomposeLocalTransform(origin, rotation, rootScale, o.Position, o.Rotation, o.Scale,
                out var localPos, out var localRot, out var localScale);
            prefab.Objects.Add(new PrefabObjectEntry
            {
                LocalId = objIds[o.Id],
                ParentLocalId = o.ParentId is { } pid && objIds.TryGetValue(pid, out var localParent) ? localParent : null,
                Name = o.Name,
                Mesh = o.Mesh,
                Position = localPos,
                Rotation = localRot,
                Scale = localScale,
                Layer = o.Layer,
                Tags = [.. o.Tags],
                Static = o.Static,
                CastShadows = o.CastShadows,
                Collider = o.Collider,
                ClearVegetationPadding = o.ClearVegetationPadding,
                Properties = new Dictionary<string, JsonElement>(o.Properties),
                Components = CloneComponents(o.Components),
                Graphs = LevelGraphRef.Copy(o.Graphs)
            });
        }

        for (var i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            DecomposeLocalTransform(origin, rotation, rootScale, l.Position, l.Rotation, Vector3.One,
                out var localPos, out var localRot, out _);
            prefab.Lights.Add(new PrefabLightEntry
            {
                LocalId = lightIds[i],
                ParentLocalId = l.ParentId is { } pid && objIds.TryGetValue(pid, out var localParent) ? localParent : null,
                Name = l.Name,
                Type = l.Type,
                Position = localPos,
                Rotation = localRot,
                Color = l.Color,
                Intensity = l.Intensity,
                Radius = l.Radius,
                InnerConeDegrees = l.InnerConeDegrees,
                OuterConeDegrees = l.OuterConeDegrees,
                NightOnly = l.NightOnly,
                TimeCurve = l.TimeCurve,
                Enabled = l.Enabled,
                Tags = [.. l.Tags],
                Properties = new Dictionary<string, JsonElement>(l.Properties)
            });
        }

        for (var i = 0; i < volumes.Count; i++)
        {
            var v = volumes[i];
            // Extents scale as an object's size does.
            DecomposeLocalTransform(origin, rotation, rootScale, v.Position, v.Rotation, v.Extents,
                out var localPos, out var localRot, out var localExtents);
            prefab.Volumes.Add(new PrefabVolumeEntry
            {
                LocalId = volumeIds[i],
                ParentLocalId = v.ParentId is { } pid && objIds.TryGetValue(pid, out var localParent) ? localParent : null,
                Name = v.Name,
                Kind = v.Kind,
                Shape = v.Shape,
                Position = localPos,
                Rotation = localRot,
                Extents = new Vector3(MathF.Abs(localExtents.X), MathF.Abs(localExtents.Y), MathF.Abs(localExtents.Z)),
                Polygon = [.. v.Polygon],
                Tags = [.. v.Tags],
                Properties = new Dictionary<string, JsonElement>(v.Properties)
            });
        }

        if (exclusions is not null)
        {
            foreach (var ex in exclusions)
                prefab.Exclusions.Add(ex with { CenterX = ex.CenterX - origin.X, CenterZ = ex.CenterZ - origin.Z });
        }

        return (prefab, origin);
    }

    /// <summary>
    ///     Rebuilds this prefab from the members of <paramref name="instance" /> as they are in <paramref name="level" />,
    ///     taking in the objects put under them since. Changes neither. Returns the new prefab, the instance without its
    ///     overrides, and the objects that are members now, linked to it.
    /// </summary>
    public (LevelPrefab Prefab, LevelPrefabInstance Instance, List<LevelObject> Joined) UpdateFromInstance(
        Level level, LevelPrefabInstance instance)
    {
        var members = new HashSet<Guid>();
        foreach (var o in level.Objects)
            if (o.PrefabInstanceId == instance.Id)
                members.Add(o.Id);
        // Parents can come after their children in the list, so repeat until nothing more joins.
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var o in level.Objects)
                if (o.PrefabInstanceId is null && o.ParentId is { } parent && members.Contains(parent) && members.Add(o.Id))
                    grew = true;
        }
        var objects = level.Objects.FindAll(o => members.Contains(o.Id));
        var lights = level.Lights.FindAll(l => l.PrefabInstanceId == instance.Id);
        var volumes = level.Volumes.FindAll(v => v.PrefabInstanceId == instance.Id);

        // A top object keeps its place in the prefab, so the prefab's other instances stay where they are, and so does
        // this one if it was moved as a whole.
        var pivot = instance.Position;
        foreach (var o in objects)
        {
            if (Objects.Find(e => e.LocalId == o.PrefabMemberId) is not { ParentLocalId: null } entry) continue;
            ComposeTransform(Vector3.Zero, instance.Rotation, instance.Scale, entry.Position, Vector3.Zero, Vector3.One,
                out var offset, out _, out _);
            pivot = o.Position - offset;
            break;
        }

        var (prefab, _) = CreateFromSelection(instance.Name, objects, lights, volumes, pivot: pivot,
            rotation: instance.Rotation, scale: instance.Scale);
        prefab.Exclusions.AddRange(Exclusions);

        var joined = new List<LevelObject>();
        for (var i = 0; i < objects.Count; i++)
        {
            var id = prefab.Objects[i].LocalId;
            if (objects[i].PrefabInstanceId != instance.Id || objects[i].PrefabMemberId != id)
                joined.Add(objects[i] with { PrefabInstanceId = instance.Id, PrefabMemberId = id });
        }
        var applied = instance with
        {
            Position = pivot,
            Overrides = new Dictionary<string, PrefabMemberOverride>(StringComparer.Ordinal)
        };
        return (prefab, applied, joined);
    }

    // Members keep the IDs they have, as the overrides of the prefab's other instances refer to them.
    private static string[] MemberIds<T>(IReadOnlyList<T> members, Func<T, string?> current, string prefix)
    {
        var ids = new string?[members.Count];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < ids.Length; i++)
            if (current(members[i]) is { Length: > 0 } id && used.Add(id))
                ids[i] = id;
        var next = 0;
        for (var i = 0; i < ids.Length; i++)
        {
            while (ids[i] is null)
            {
                var id = $"{prefix}_{next++}";
                if (used.Add(id)) ids[i] = id;
            }
        }
        return ids!;
    }

    private static Vector3 DefaultPivot(
        IReadOnlyList<LevelObject> objects,
        IReadOnlyList<LevelLight> lights,
        IReadOnlyList<LevelVolume> volumes,
        Dictionary<Guid, string> objIds)
    {
        LevelObject? top = null;
        var tops = 0;
        foreach (var o in objects)
        {
            if (o.ParentId is { } parent && objIds.ContainsKey(parent)) continue;
            top = o;
            tops++;
        }
        if (tops == 1) return top!.Position;

        var count = objects.Count + lights.Count + volumes.Count;
        var sum = Vector3.Zero;
        foreach (var o in objects) sum += o.Position;
        foreach (var l in lights) sum += l.Position;
        foreach (var v in volumes) sum += v.Position;
        return count > 0 ? sum / count : Vector3.Zero;
    }

    /// <summary>Instantiates this prefab at the given root transform, applying any existing overrides on <paramref name="existingInstance" />.</summary>
    public PrefabInstantiation Instantiate(
        string prefabPath,
        Vector3 position,
        Vector3 rotation = default,
        Vector3? scale = null,
        LevelPrefabInstance? existingInstance = null,
        IReadOnlyDictionary<string, Guid>? preservedObjectIds = null,
        IReadOnlyDictionary<string, Guid>? preservedLightIds = null,
        IReadOnlyDictionary<string, Guid>? preservedVolumeIds = null)
    {
        var rootScale = scale ?? Vector3.One;
        var instance = existingInstance ?? new LevelPrefabInstance
        {
            Id = Guid.NewGuid(),
            PrefabPath = prefabPath.Replace('\\', '/'),
            Name = Name,
            Position = position,
            Rotation = rotation,
            Scale = rootScale
        };

        var objGuids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var entry in Objects)
            objGuids[entry.LocalId] = preservedObjectIds is not null && preservedObjectIds.TryGetValue(entry.LocalId, out var id)
                ? id
                : Guid.NewGuid();

        var objects = new List<LevelObject>(Objects.Count);
        foreach (var entry in Objects)
        {
            instance.Overrides.TryGetValue(entry.LocalId, out var ov);
            var localPos = ov?.Position ?? entry.Position;
            var localRot = ov?.Rotation ?? entry.Rotation;
            var localScale = ov?.Scale ?? entry.Scale;
            ComposeTransform(instance.Position, instance.Rotation, instance.Scale, localPos, localRot, localScale,
                out var worldPos, out var worldRot, out var worldScale);
            objects.Add(new LevelObject
            {
                Id = objGuids[entry.LocalId],
                ParentId = entry.ParentLocalId is { } pl && objGuids.TryGetValue(pl, out var pGuid) ? pGuid : null,
                PrefabInstanceId = instance.Id,
                PrefabMemberId = entry.LocalId,
                Name = ov?.Name ?? entry.Name,
                Mesh = ov?.Mesh ?? entry.Mesh,
                Position = worldPos,
                Rotation = worldRot,
                Scale = worldScale,
                Layer = ov?.Layer ?? entry.Layer,
                Tags = ov?.Tags is { } tags ? [.. tags] : [.. entry.Tags],
                Static = ov?.Static ?? entry.Static,
                CastShadows = ov?.CastShadows ?? entry.CastShadows,
                Collider = ov?.Collider ?? entry.Collider,
                ClearVegetationPadding = ov?.ClearVegetationPadding ?? entry.ClearVegetationPadding,
                Properties = MergeProperties(entry.Properties, ov),
                Components = MergeComponents(entry.Components, ov),
                Graphs = LevelGraphRef.Copy(ov?.Graphs ?? entry.Graphs)
            });
        }

        var lights = new List<LevelLight>(Lights.Count);
        foreach (var entry in Lights)
        {
            instance.Overrides.TryGetValue(entry.LocalId, out var ov);
            var localPos = ov?.Position ?? entry.Position;
            var localRot = ov?.Rotation ?? entry.Rotation;
            ComposeTransform(instance.Position, instance.Rotation, instance.Scale, localPos, localRot, Vector3.One,
                out var worldPos, out var worldRot, out _);
            var id = preservedLightIds is not null && preservedLightIds.TryGetValue(entry.LocalId, out var pid)
                ? pid
                : Guid.NewGuid();
            lights.Add(new LevelLight
            {
                Id = id,
                ParentId = entry.ParentLocalId is { } pl && objGuids.TryGetValue(pl, out var pGuid) ? pGuid : null,
                PrefabInstanceId = instance.Id,
                PrefabMemberId = entry.LocalId,
                Name = ov?.Name ?? entry.Name,
                Type = ov?.LightType ?? entry.Type,
                Position = worldPos,
                Rotation = worldRot,
                Color = ov?.Color ?? entry.Color,
                Intensity = ov?.Intensity ?? entry.Intensity,
                Radius = ov?.Radius ?? entry.Radius,
                InnerConeDegrees = ov?.InnerConeDegrees ?? entry.InnerConeDegrees,
                OuterConeDegrees = ov?.OuterConeDegrees ?? entry.OuterConeDegrees,
                NightOnly = ov?.NightOnly ?? entry.NightOnly,
                TimeCurve = ov?.TimeCurve ?? entry.TimeCurve,
                Enabled = ov?.Enabled ?? entry.Enabled,
                Tags = ov?.Tags is { } tags ? [.. tags] : [.. entry.Tags],
                Properties = MergeProperties(entry.Properties, ov)
            });
        }

        var volumes = new List<LevelVolume>(Volumes.Count);
        foreach (var entry in Volumes)
        {
            instance.Overrides.TryGetValue(entry.LocalId, out var ov);
            var localPos = ov?.Position ?? entry.Position;
            var localRot = ov?.Rotation ?? entry.Rotation;
            var baseExtents = ov?.Extents ?? entry.Extents;
            ComposeTransform(instance.Position, instance.Rotation, instance.Scale, localPos, localRot, Vector3.One,
                out var worldPos, out var worldRot, out _);
            var id = preservedVolumeIds is not null && preservedVolumeIds.TryGetValue(entry.LocalId, out var pid)
                ? pid
                : Guid.NewGuid();
            volumes.Add(new LevelVolume
            {
                Id = id,
                ParentId = entry.ParentLocalId is { } pl && objGuids.TryGetValue(pl, out var pGuid) ? pGuid : null,
                PrefabInstanceId = instance.Id,
                PrefabMemberId = entry.LocalId,
                Name = ov?.Name ?? entry.Name,
                Kind = ov?.VolumeKind ?? entry.Kind,
                Shape = ov?.VolumeShape ?? entry.Shape,
                Position = worldPos,
                Rotation = worldRot,
                Extents = new Vector3(
                    baseExtents.X * MathF.Abs(instance.Scale.X),
                    baseExtents.Y * MathF.Abs(instance.Scale.Y),
                    baseExtents.Z * MathF.Abs(instance.Scale.Z)),
                Polygon = [.. entry.Polygon],
                Tags = ov?.Tags is { } tags ? [.. tags] : [.. entry.Tags],
                Properties = MergeProperties(entry.Properties, ov)
            });
        }

        var exclusions = new List<VegetationExclusion>(Exclusions.Count);
        var rootYaw = MathHelper.DegreesToRadians(instance.Rotation.Y);
        var (rySin, ryCos) = MathF.SinCos(rootYaw);
        foreach (var ex in Exclusions)
        {
            var lx = ex.CenterX * instance.Scale.X;
            var lz = ex.CenterZ * instance.Scale.Z;
            var wx = instance.Position.X + lx * ryCos - lz * rySin;
            var wz = instance.Position.Z + lx * rySin + lz * ryCos;
            var exYaw = MathF.Atan2(ex.SinYaw, ex.CosYaw) + rootYaw;
            exclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(
                new Vector2(wx, wz),
                new Vector2(ex.HalfExtentX * MathF.Abs(instance.Scale.X), ex.HalfExtentZ * MathF.Abs(instance.Scale.Z)),
                exYaw));
        }

        return new PrefabInstantiation(instance, objects, lights, volumes, exclusions);
    }

    /// <summary>Computes and records the per-member override diff for an edited <see cref="LevelObject" />.</summary>
    public void RecordObjectOverride(LevelPrefabInstance instance, LevelObject current)
    {
        if (current.PrefabMemberId is not { } memberId) return;
        var entry = Objects.Find(e => e.LocalId == memberId);
        if (entry is null) return;

        DecomposeLocalTransform(instance.Position, instance.Rotation, instance.Scale,
            current.Position, current.Rotation, current.Scale,
            out var localPos, out var localRot, out var localScale);
        DiffProperties(entry.Properties, current.Properties, out var addedOrChanged, out var removed);
        DiffComponents(entry.Components, current.Components, out var addedOrChangedComponents, out var removedComponents);

        var ov = new PrefabMemberOverride
        {
            Name = current.Name != entry.Name ? current.Name : null,
            Mesh = current.Mesh != entry.Mesh ? current.Mesh : null,
            Position = !ApproxEqual(localPos, entry.Position) ? localPos : null,
            Rotation = !ApproxEqual(localRot, entry.Rotation) ? localRot : null,
            Scale = !ApproxEqual(localScale, entry.Scale) ? localScale : null,
            Layer = current.Layer != entry.Layer ? current.Layer : null,
            Tags = !current.Tags.SequenceEqual(entry.Tags) ? [.. current.Tags] : null,
            Static = current.Static != entry.Static ? current.Static : null,
            CastShadows = current.CastShadows != entry.CastShadows ? current.CastShadows : null,
            Collider = current.Collider != entry.Collider ? current.Collider : null,
            ClearVegetationPadding = MathF.Abs(current.ClearVegetationPadding - entry.ClearVegetationPadding) > 1e-4f
                ? current.ClearVegetationPadding
                : null,
            Properties = addedOrChanged,
            RemovedProperties = removed,
            Components = addedOrChangedComponents,
            RemovedComponents = removedComponents,
            Graphs = LevelGraphRef.Same(current.Graphs, entry.Graphs) ? null : LevelGraphRef.Copy(current.Graphs)
        };
        if (ov.IsEmpty) instance.Overrides.Remove(memberId);
        else instance.Overrides[memberId] = ov;
    }

    /// <summary>Computes and records the per-member override diff for an edited <see cref="LevelLight" />.</summary>
    public void RecordLightOverride(LevelPrefabInstance instance, LevelLight current)
    {
        if (current.PrefabMemberId is not { } memberId) return;
        var entry = Lights.Find(e => e.LocalId == memberId);
        if (entry is null) return;

        DecomposeLocalTransform(instance.Position, instance.Rotation, instance.Scale,
            current.Position, current.Rotation, Vector3.One,
            out var localPos, out var localRot, out _);
        DiffProperties(entry.Properties, current.Properties, out var addedOrChanged, out var removed);

        var ov = new PrefabMemberOverride
        {
            Name = current.Name != entry.Name ? current.Name : null,
            LightType = current.Type != entry.Type ? current.Type : null,
            Position = !ApproxEqual(localPos, entry.Position) ? localPos : null,
            Rotation = !ApproxEqual(localRot, entry.Rotation) ? localRot : null,
            Color = !ApproxEqual(current.Color, entry.Color) ? current.Color : null,
            Intensity = MathF.Abs(current.Intensity - entry.Intensity) > 1e-4f ? current.Intensity : null,
            Radius = MathF.Abs(current.Radius - entry.Radius) > 1e-4f ? current.Radius : null,
            InnerConeDegrees = MathF.Abs(current.InnerConeDegrees - entry.InnerConeDegrees) > 1e-3f ? current.InnerConeDegrees : null,
            OuterConeDegrees = MathF.Abs(current.OuterConeDegrees - entry.OuterConeDegrees) > 1e-3f ? current.OuterConeDegrees : null,
            NightOnly = current.NightOnly != entry.NightOnly ? current.NightOnly : null,
            TimeCurve = current.TimeCurve != entry.TimeCurve ? current.TimeCurve : null,
            Enabled = current.Enabled != entry.Enabled ? current.Enabled : null,
            Tags = !current.Tags.SequenceEqual(entry.Tags) ? [.. current.Tags] : null,
            Properties = addedOrChanged,
            RemovedProperties = removed
        };
        if (ov.IsEmpty) instance.Overrides.Remove(memberId);
        else instance.Overrides[memberId] = ov;
    }

    /// <summary>Computes and records the per-member override diff for an edited <see cref="LevelVolume" />.</summary>
    public void RecordVolumeOverride(LevelPrefabInstance instance, LevelVolume current)
    {
        if (current.PrefabMemberId is not { } memberId) return;
        var entry = Volumes.Find(e => e.LocalId == memberId);
        if (entry is null) return;

        DecomposeLocalTransform(instance.Position, instance.Rotation, instance.Scale,
            current.Position, current.Rotation, Vector3.One,
            out var localPos, out var localRot, out _);
        var unscaledExtents = new Vector3(
            current.Extents.X / MathF.Max(1e-5f, MathF.Abs(instance.Scale.X)),
            current.Extents.Y / MathF.Max(1e-5f, MathF.Abs(instance.Scale.Y)),
            current.Extents.Z / MathF.Max(1e-5f, MathF.Abs(instance.Scale.Z)));
        DiffProperties(entry.Properties, current.Properties, out var addedOrChanged, out var removed);

        var ov = new PrefabMemberOverride
        {
            Name = current.Name != entry.Name ? current.Name : null,
            VolumeKind = current.Kind != entry.Kind ? current.Kind : null,
            VolumeShape = current.Shape != entry.Shape ? current.Shape : null,
            Position = !ApproxEqual(localPos, entry.Position) ? localPos : null,
            Rotation = !ApproxEqual(localRot, entry.Rotation) ? localRot : null,
            Extents = !ApproxEqual(unscaledExtents, entry.Extents) ? unscaledExtents : null,
            Tags = !current.Tags.SequenceEqual(entry.Tags) ? [.. current.Tags] : null,
            Properties = addedOrChanged,
            RemovedProperties = removed
        };
        if (ov.IsEmpty) instance.Overrides.Remove(memberId);
        else instance.Overrides[memberId] = ov;
    }

    /// <summary>
    ///     Propagates changes in <paramref name="updatedPrefab" /> to every linked instance of <paramref name="prefabPath" />
    ///     in <paramref name="level" /> (and live in <paramref name="runtime" /> if supplied), preserving all per-instance overrides.
    /// </summary>
    public static int PropagateToLevel(Level level, string prefabPath, LevelPrefab updatedPrefab, LevelRuntime? runtime = null)
    {
        var normalized = prefabPath.Replace('\\', '/');
        var updatedInstances = 0;

        foreach (var inst in level.PrefabInstances)
        {
            if (!string.Equals(inst.PrefabPath.Replace('\\', '/'), normalized, StringComparison.Ordinal))
                continue;

            var existingObjects = new Dictionary<string, LevelObject>(StringComparer.Ordinal);
            var existingObjIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var o in level.Objects)
            {
                if (o.PrefabInstanceId == inst.Id && o.PrefabMemberId is { } mid)
                {
                    existingObjects[mid] = o;
                    existingObjIds[mid] = o.Id;
                }
            }

            var existingLights = new Dictionary<string, LevelLight>(StringComparer.Ordinal);
            var existingLightIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var l in level.Lights)
            {
                if (l.PrefabInstanceId == inst.Id && l.PrefabMemberId is { } mid)
                {
                    existingLights[mid] = l;
                    existingLightIds[mid] = l.Id;
                }
            }

            var existingVolumes = new Dictionary<string, LevelVolume>(StringComparer.Ordinal);
            var existingVolIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var v in level.Volumes)
            {
                if (v.PrefabInstanceId == inst.Id && v.PrefabMemberId is { } mid)
                {
                    existingVolumes[mid] = v;
                    existingVolIds[mid] = v.Id;
                }
            }

            var rebuilt = updatedPrefab.Instantiate(normalized, inst.Position, inst.Rotation, inst.Scale, inst,
                existingObjIds, existingLightIds, existingVolIds);

            // Sync objects
            var keepObjIds = new HashSet<Guid>();
            foreach (var obj in rebuilt.Objects)
            {
                keepObjIds.Add(obj.Id);
                if (runtime is not null)
                {
                    if (runtime.FindObject(obj.Id) is not null) runtime.UpdateObject(obj);
                    else runtime.AddObject(obj);
                }
                else
                {
                    var idx = level.Objects.FindIndex(x => x.Id == obj.Id);
                    if (idx >= 0) level.Objects[idx] = obj;
                    else level.Objects.Add(obj);
                }
            }
            foreach (var old in existingObjects.Values)
            {
                if (keepObjIds.Contains(old.Id)) continue;
                if (runtime is not null) runtime.RemoveObject(old.Id, out _);
                else level.Objects.RemoveAll(x => x.Id == old.Id);
            }

            // Sync lights
            var keepLightIds = new HashSet<Guid>();
            foreach (var light in rebuilt.Lights)
            {
                keepLightIds.Add(light.Id);
                if (runtime is not null)
                {
                    if (level.FindLight(light.Id) is not null) runtime.UpdateLight(light);
                    else runtime.AddLight(light);
                }
                else
                {
                    var idx = level.Lights.FindIndex(x => x.Id == light.Id);
                    if (idx >= 0) level.Lights[idx] = light;
                    else level.Lights.Add(light);
                }
            }
            foreach (var old in existingLights.Values)
            {
                if (keepLightIds.Contains(old.Id)) continue;
                if (runtime is not null) runtime.RemoveLight(old.Id, out _);
                else level.Lights.RemoveAll(x => x.Id == old.Id);
            }

            // Sync volumes
            var keepVolIds = new HashSet<Guid>();
            foreach (var vol in rebuilt.Volumes)
            {
                keepVolIds.Add(vol.Id);
                if (runtime is not null)
                {
                    if (level.FindVolume(vol.Id) is not null) runtime.UpdateVolume(vol);
                    else runtime.AddVolume(vol);
                }
                else
                {
                    var idx = level.Volumes.FindIndex(x => x.Id == vol.Id);
                    if (idx >= 0) level.Volumes[idx] = vol;
                    else level.Volumes.Add(vol);
                }
            }
            foreach (var old in existingVolumes.Values)
            {
                if (keepVolIds.Contains(old.Id)) continue;
                if (runtime is not null) runtime.RemoveVolume(old.Id, out _);
                else level.Volumes.RemoveAll(x => x.Id == old.Id);
            }

            // Sync prefab vegetation exclusions without duplicating existing entries.
            if (rebuilt.Exclusions.Count > 0)
            {
                var addedExcl = false;
                foreach (var ex in rebuilt.Exclusions)
                {
                    if (!level.VegetationExclusions.Contains(ex))
                    {
                        level.VegetationExclusions.Add(ex);
                        addedExcl = true;
                    }
                }
                if (addedExcl) level.NotifyExclusionsChanged();
            }

            updatedInstances++;
        }

        return updatedInstances;
    }

    public static void Save(LevelPrefab prefab, string filePath)
    {
        ArgumentNullException.ThrowIfNull(prefab);
        var fullPath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var dto = ToDto(prefab);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
        var tmp = fullPath + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static LevelPrefab Load(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Read(fs, filePath);
    }

    public static LevelPrefab Read(Stream stream, string sourceName = "prefab")
    {
        PrefabDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<PrefabDto>(stream, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid prefab '{sourceName}': {ex.Message}", ex);
        }
        if (dto is null) throw new InvalidDataException($"Prefab '{sourceName}' deserialized to null.");
        return FromDto(dto);
    }

    /// <summary>
    ///     Where something at <paramref name="position" />, belonging to an instance placed as <paramref name="from" />,
    ///     goes when the instance is placed as <paramref name="to" /> instead.
    /// </summary>
    public static (Vector3 Position, Vector3 Rotation) Carry(
        LevelPrefabInstance from, LevelPrefabInstance to, Vector3 position, Vector3 rotation)
    {
        DecomposeLocalTransform(from.Position, from.Rotation, from.Scale, position, rotation, Vector3.One,
            out var localPos, out var localRot, out _);
        ComposeTransform(to.Position, to.Rotation, to.Scale, localPos, localRot, Vector3.One,
            out var worldPos, out var worldRot, out _);
        return (worldPos, worldRot);
    }

    // A turn about Y only adds to a rotation without one about Z, which comes after Y. Adding keeps the angles exact.
    private static bool Adds(Vector3 rotation, Vector3 turn) =>
        turn == Vector3.Zero || turn is { X: 0f, Z: 0f } && rotation.Z == 0f;

    private static void ComposeTransform(
        Vector3 rootPos, Vector3 rootRot, Vector3 rootScale,
        Vector3 localPos, Vector3 localRot, Vector3 localScale,
        out Vector3 worldPos, out Vector3 worldRot, out Vector3 worldScale)
    {
        var rotMat = Matrix4.CreateRotationX(MathHelper.DegreesToRadians(rootRot.X))
                     * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(rootRot.Y))
                     * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(rootRot.Z));
        var scaledLocal = new Vector3(localPos.X * rootScale.X, localPos.Y * rootScale.Y, localPos.Z * rootScale.Z);
        worldPos = rootPos + Vector3.TransformPosition(scaledLocal, rotMat);
        worldRot = Adds(localRot, rootRot)
            ? rootRot + localRot
            : EulerAngles.FromMatrix(EulerAngles.ToMatrix(localRot) * EulerAngles.ToMatrix(rootRot), rootRot + localRot);
        worldScale = new Vector3(localScale.X * rootScale.X, localScale.Y * rootScale.Y, localScale.Z * rootScale.Z);
    }

    private static void DecomposeLocalTransform(
        Vector3 rootPos, Vector3 rootRot, Vector3 rootScale,
        Vector3 worldPos, Vector3 worldRot, Vector3 worldScale,
        out Vector3 localPos, out Vector3 localRot, out Vector3 localScale)
    {
        var rotMat = Matrix4.CreateRotationX(MathHelper.DegreesToRadians(rootRot.X))
                     * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(rootRot.Y))
                     * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(rootRot.Z));
        var invRot = Matrix4.Transpose(rotMat);
        var unrotated = Vector3.TransformPosition(worldPos - rootPos, invRot);
        localPos = new Vector3(
            unrotated.X / (MathF.Abs(rootScale.X) > 1e-6f ? rootScale.X : 1f),
            unrotated.Y / (MathF.Abs(rootScale.Y) > 1e-6f ? rootScale.Y : 1f),
            unrotated.Z / (MathF.Abs(rootScale.Z) > 1e-6f ? rootScale.Z : 1f));
        localRot = Adds(worldRot, rootRot)
            ? worldRot - rootRot
            : EulerAngles.FromMatrix(EulerAngles.ToMatrix(worldRot) * Matrix3.Transpose(EulerAngles.ToMatrix(rootRot)), worldRot - rootRot);
        localScale = new Vector3(
            worldScale.X / (MathF.Abs(rootScale.X) > 1e-6f ? rootScale.X : 1f),
            worldScale.Y / (MathF.Abs(rootScale.Y) > 1e-6f ? rootScale.Y : 1f),
            worldScale.Z / (MathF.Abs(rootScale.Z) > 1e-6f ? rootScale.Z : 1f));
    }

    private static Dictionary<string, JsonElement> MergeProperties(
        IReadOnlyDictionary<string, JsonElement> defaults,
        PrefabMemberOverride? ov)
    {
        var result = new Dictionary<string, JsonElement>(defaults, StringComparer.Ordinal);
        if (ov?.RemovedProperties is { } removed)
            foreach (var key in removed)
                result.Remove(key);
        if (ov?.Properties is { } overrides)
            foreach (var (k, v) in overrides)
                result[k] = v.Clone();
        return result;
    }

    private static void DiffProperties(
        IReadOnlyDictionary<string, JsonElement> defaults,
        IReadOnlyDictionary<string, JsonElement> current,
        out Dictionary<string, JsonElement>? addedOrChanged,
        out List<string>? removed)
    {
        addedOrChanged = null;
        removed = null;
        foreach (var (k, v) in current)
        {
            if (!defaults.TryGetValue(k, out var def) || !string.Equals(def.GetRawText(), v.GetRawText(), StringComparison.Ordinal))
            {
                addedOrChanged ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                addedOrChanged[k] = v.Clone();
            }
        }
        foreach (var k in defaults.Keys)
        {
            if (!current.ContainsKey(k))
            {
                removed ??= [];
                removed.Add(k);
            }
        }
    }

    private static LevelComponentData[] CloneComponents(IReadOnlyList<LevelComponentData> source)
    {
        if (source.Count == 0) return [];
        var copy = new LevelComponentData[source.Count];
        for (var i = 0; i < source.Count; i++)
            copy[i] = new LevelComponentData(source[i].Type, source[i].Data.Clone());
        return copy;
    }

    private static LevelComponentData[] MergeComponents(
        IReadOnlyList<LevelComponentData> defaults,
        PrefabMemberOverride? ov)
    {
        var result = new List<LevelComponentData>(defaults.Count + (ov?.Components?.Count ?? 0));
        var removedSet = ov?.RemovedComponents is { Count: > 0 } rem
            ? new HashSet<string>(rem, StringComparer.Ordinal)
            : null;
        foreach (var comp in defaults)
        {
            if (removedSet is not null && removedSet.Contains(comp.Type)) continue;
            result.Add(new LevelComponentData(comp.Type, comp.Data.Clone()));
        }
        if (ov?.Components is { Count: > 0 } overrides)
        {
            foreach (var comp in overrides)
            {
                var cloned = new LevelComponentData(comp.Type, comp.Data.Clone());
                var idx = result.FindIndex(c => string.Equals(c.Type, comp.Type, StringComparison.Ordinal));
                if (idx >= 0) result[idx] = cloned;
                else result.Add(cloned);
            }
        }
        return [.. result];
    }

    private static void DiffComponents(
        IReadOnlyList<LevelComponentData> defaults,
        IReadOnlyList<LevelComponentData> current,
        out List<LevelComponentData>? addedOrChanged,
        out List<string>? removed)
    {
        addedOrChanged = null;
        removed = null;
        var defaultByType = new Dictionary<string, LevelComponentData>(defaults.Count, StringComparer.Ordinal);
        foreach (var d in defaults) defaultByType[d.Type] = d;

        var currentTypes = new HashSet<string>(current.Count, StringComparer.Ordinal);
        foreach (var c in current)
        {
            currentTypes.Add(c.Type);
            if (!defaultByType.TryGetValue(c.Type, out var def) || !def.Equals(c))
            {
                addedOrChanged ??= [];
                addedOrChanged.Add(new LevelComponentData(c.Type, c.Data.Clone()));
            }
        }

        foreach (var d in defaults)
        {
            if (!currentTypes.Contains(d.Type))
            {
                removed ??= [];
                removed.Add(d.Type);
            }
        }
    }

    private static bool ApproxEqual(Vector3 a, Vector3 b) => (a - b).LengthSquared < 1e-6f;

    private static PrefabDto ToDto(LevelPrefab prefab)
    {
        var dto = new PrefabDto { Version = 1, Name = prefab.Name };
        if (prefab.Objects.Count > 0)
        {
            dto.Objects = [];
            foreach (var o in prefab.Objects)
                dto.Objects.Add(new PrefabObjectDto
                {
                    LocalId = o.LocalId,
                    ParentLocalId = o.ParentLocalId,
                    Name = o.Name,
                    Mesh = o.Mesh,
                    Position = [o.Position.X, o.Position.Y, o.Position.Z],
                    Rotation = [o.Rotation.X, o.Rotation.Y, o.Rotation.Z],
                    Scale = [o.Scale.X, o.Scale.Y, o.Scale.Z],
                    Layer = o.Layer.Length > 0 ? o.Layer : null,
                    Tags = o.Tags.Count > 0 ? [.. o.Tags] : null,
                    Static = o.Static ? null : false,
                    CastShadows = o.CastShadows,
                    Collider = LevelFile.ColliderToJson(o.Collider),
                    ClearVegetationPadding = o.ClearVegetationPadding > 0f ? o.ClearVegetationPadding : null,
                    Properties = o.Properties.Count > 0 ? new Dictionary<string, JsonElement>(o.Properties) : null,
                    Components = o.Components.Count > 0 ? LevelFile.ToComponentDtos(o.Components) : null,
                    Graphs = LevelGraphRef.ToDtos(o.Graphs)
                });
        }
        if (prefab.Lights.Count > 0)
        {
            dto.Lights = [];
            foreach (var l in prefab.Lights)
                dto.Lights.Add(new PrefabLightDto
                {
                    LocalId = l.LocalId,
                    ParentLocalId = l.ParentLocalId,
                    Name = l.Name,
                    Type = l.Type == LevelLightType.Spot ? "spot" : "point",
                    Position = [l.Position.X, l.Position.Y, l.Position.Z],
                    Rotation = l.Rotation != Vector3.Zero ? [l.Rotation.X, l.Rotation.Y, l.Rotation.Z] : null,
                    Color = [l.Color.X, l.Color.Y, l.Color.Z],
                    Intensity = l.Intensity,
                    Radius = l.Radius,
                    InnerConeDegrees = l.Type == LevelLightType.Spot ? l.InnerConeDegrees : null,
                    OuterConeDegrees = l.Type == LevelLightType.Spot ? l.OuterConeDegrees : null,
                    NightOnly = l.NightOnly ? true : null,
                    TimeCurve = l.TimeCurve is { } tc ? new LevelFile.LightTimeCurveDto { StartHour = tc.StartHour, EndHour = tc.EndHour, FadeHours = tc.FadeHours } : null,
                    Enabled = l.Enabled ? null : false,
                    Tags = l.Tags.Count > 0 ? [.. l.Tags] : null,
                    Properties = l.Properties.Count > 0 ? new Dictionary<string, JsonElement>(l.Properties) : null
                });
        }
        if (prefab.Volumes.Count > 0)
        {
            dto.Volumes = [];
            foreach (var v in prefab.Volumes)
                dto.Volumes.Add(new PrefabVolumeDto
                {
                    LocalId = v.LocalId,
                    ParentLocalId = v.ParentLocalId,
                    Name = v.Name,
                    Kind = LevelFile.VolumeKindToJson(v.Kind),
                    Shape = LevelFile.VolumeShapeToJson(v.Shape),
                    Position = [v.Position.X, v.Position.Y, v.Position.Z],
                    Rotation = v.Rotation != Vector3.Zero ? [v.Rotation.X, v.Rotation.Y, v.Rotation.Z] : null,
                    Extents = [v.Extents.X, v.Extents.Y, v.Extents.Z],
                    Polygon = v.Polygon.Count > 0 ? v.Polygon.Select(p => new[] { p.X, p.Y }).ToList() : null,
                    Tags = v.Tags.Count > 0 ? [.. v.Tags] : null,
                    Properties = v.Properties.Count > 0 ? new Dictionary<string, JsonElement>(v.Properties) : null
                });
        }
        if (prefab.Exclusions.Count > 0)
        {
            dto.Exclusions = [];
            foreach (var ex in prefab.Exclusions)
                dto.Exclusions.Add(new LevelFile.ExclusionDto
                {
                    Center = [ex.CenterX, ex.CenterZ],
                    HalfExtents = [ex.HalfExtentX, ex.HalfExtentZ],
                    YawDeg = MathHelper.RadiansToDegrees(MathF.Atan2(ex.SinYaw, ex.CosYaw))
                });
        }
        return dto;
    }

    private static LevelPrefab FromDto(PrefabDto dto)
    {
        var prefab = new LevelPrefab { Name = string.IsNullOrWhiteSpace(dto.Name) ? "Prefab" : dto.Name };
        if (dto.Objects is not null)
        {
            for (var i = 0; i < dto.Objects.Count; i++)
            {
                var o = dto.Objects[i];
                prefab.Objects.Add(new PrefabObjectEntry
                {
                    LocalId = string.IsNullOrWhiteSpace(o.LocalId) ? $"obj_{i}" : o.LocalId,
                    ParentLocalId = o.ParentLocalId,
                    Name = string.IsNullOrWhiteSpace(o.Name) ? "Object" : o.Name,
                    Mesh = (o.Mesh ?? "").Replace('\\', '/'),
                    Position = ReadVec3(o.Position, Vector3.Zero),
                    Rotation = ReadVec3(o.Rotation, Vector3.Zero),
                    Scale = ReadVec3(o.Scale, Vector3.One),
                    Layer = o.Layer ?? "",
                    Tags = o.Tags is null ? [] : o.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToArray(),
                    Static = o.Static ?? true,
                    CastShadows = o.CastShadows ?? true,
                    Collider = LevelFile.ParseCollider(o.Collider),
                    ClearVegetationPadding = o.ClearVegetationPadding ?? 0f,
                    Properties = o.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(o.Properties),
                    Components = LevelFile.ReadComponents(o.Components, $"prefab object '{o.Name}'"),
                    Graphs = LevelGraphRef.FromDtos(o.Graphs)
                });
            }
        }
        if (dto.Lights is not null)
        {
            for (var i = 0; i < dto.Lights.Count; i++)
            {
                var l = dto.Lights[i];
                prefab.Lights.Add(new PrefabLightEntry
                {
                    LocalId = string.IsNullOrWhiteSpace(l.LocalId) ? $"light_{i}" : l.LocalId,
                    ParentLocalId = l.ParentLocalId,
                    Name = string.IsNullOrWhiteSpace(l.Name) ? "Light" : l.Name,
                    Type = LevelFile.ParseLightType(l.Type),
                    Position = ReadVec3(l.Position, Vector3.Zero),
                    Rotation = ReadVec3(l.Rotation, Vector3.Zero),
                    Color = ReadVec3(l.Color, LevelLight.KelvinToLinearRgb(LevelLight.LanternKelvin)),
                    Intensity = l.Intensity ?? LevelLight.DefaultIntensityCandela,
                    Radius = l.Radius ?? 16f,
                    InnerConeDegrees = l.InnerConeDegrees ?? 22f,
                    OuterConeDegrees = l.OuterConeDegrees ?? 38f,
                    NightOnly = l.NightOnly ?? false,
                    TimeCurve = l.TimeCurve is { } tc ? new LightTimeCurve(tc.StartHour, tc.EndHour, tc.FadeHours) : null,
                    Enabled = l.Enabled ?? true,
                    Tags = l.Tags is null ? [] : l.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToArray(),
                    Properties = l.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(l.Properties)
                });
            }
        }
        if (dto.Volumes is not null)
        {
            for (var i = 0; i < dto.Volumes.Count; i++)
            {
                var v = dto.Volumes[i];
                var poly = new List<Vector2>();
                if (v.Polygon is not null)
                    foreach (var p in v.Polygon)
                        if (p is { Length: 2 }) poly.Add(new Vector2(p[0], p[1]));
                prefab.Volumes.Add(new PrefabVolumeEntry
                {
                    LocalId = string.IsNullOrWhiteSpace(v.LocalId) ? $"vol_{i}" : v.LocalId,
                    ParentLocalId = v.ParentLocalId,
                    Name = string.IsNullOrWhiteSpace(v.Name) ? "Volume" : v.Name,
                    Kind = LevelFile.ParseVolumeKind(v.Kind),
                    Shape = LevelFile.ParseVolumeShape(v.Shape),
                    Position = ReadVec3(v.Position, Vector3.Zero),
                    Rotation = ReadVec3(v.Rotation, Vector3.Zero),
                    Extents = ReadVec3(v.Extents, new Vector3(4f, 3f, 4f)),
                    Polygon = poly,
                    Tags = v.Tags is null ? [] : v.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToArray(),
                    Properties = v.Properties is null ? new Dictionary<string, JsonElement>() : new Dictionary<string, JsonElement>(v.Properties)
                });
            }
        }
        if (dto.Exclusions is not null)
        {
            foreach (var ex in dto.Exclusions)
            {
                if (ex.Center is { Length: 2 } && ex.HalfExtents is { Length: 2 })
                    prefab.Exclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(
                        new Vector2(ex.Center[0], ex.Center[1]),
                        new Vector2(ex.HalfExtents[0], ex.HalfExtents[1]),
                        MathHelper.DegreesToRadians(ex.YawDeg)));
            }
        }
        return prefab;
    }

    private static Vector3 ReadVec3(float[]? arr, Vector3 fallback) =>
        arr is { Length: 3 } && float.IsFinite(arr[0]) && float.IsFinite(arr[1]) && float.IsFinite(arr[2])
            ? new Vector3(arr[0], arr[1], arr[2])
            : fallback;

    private sealed class PrefabDto
    {
        public int Version { get; set; } = 1;
        public string? Name { get; set; }
        public List<PrefabObjectDto>? Objects { get; set; }
        public List<PrefabLightDto>? Lights { get; set; }
        public List<PrefabVolumeDto>? Volumes { get; set; }
        public List<LevelFile.ExclusionDto>? Exclusions { get; set; }
    }

    private sealed class PrefabObjectDto
    {
        public string? LocalId { get; set; }
        public string? ParentLocalId { get; set; }
        public string? Name { get; set; }
        public string? Mesh { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public string? Layer { get; set; }
        public string?[]? Tags { get; set; }
        public bool? Static { get; set; }
        public bool? CastShadows { get; set; }
        public string? Collider { get; set; }
        public float? ClearVegetationPadding { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
        public List<LevelFile.ComponentDataDto>? Components { get; set; }
        public List<LevelGraphRef.Dto>? Graphs { get; set; }
    }

    private sealed class PrefabLightDto
    {
        public string? LocalId { get; set; }
        public string? ParentLocalId { get; set; }
        public string? Name { get; set; }
        public string? Type { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Color { get; set; }
        public float? Intensity { get; set; }
        public float? Radius { get; set; }
        public float? InnerConeDegrees { get; set; }
        public float? OuterConeDegrees { get; set; }
        public bool? NightOnly { get; set; }
        public LevelFile.LightTimeCurveDto? TimeCurve { get; set; }
        public bool? Enabled { get; set; }
        public string?[]? Tags { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
    }

    private sealed class PrefabVolumeDto
    {
        public string? LocalId { get; set; }
        public string? ParentLocalId { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public string? Shape { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Extents { get; set; }
        public List<float[]>? Polygon { get; set; }
        public string?[]? Tags { get; set; }
        public Dictionary<string, JsonElement>? Properties { get; set; }
    }
}
