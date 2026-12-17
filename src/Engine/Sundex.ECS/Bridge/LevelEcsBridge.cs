using System.Text.Json;
using Arch.Core;
using OpenTK.Mathematics;
using Sundex.ECS.Components;
using Sundex.Engine.Renderer.Scene;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS;

/// <summary>
///     Connects an Arch <see cref="World" /> to a live <see cref="LevelRuntime" /> (or a standalone <see cref="Level" />
///     plus <see cref="GpuScene" />), hydrating entities, attaching generated game components from JSON, synchronizing
///     transforms/physics/render handles with swap-remove safety, and preserving runtime-only components across hot-reload.
/// </summary>
public sealed class LevelEcsBridge : IDisposable
{
    private static readonly QueryDescription ChildrenQuery = new QueryDescription()
        .WithAll<LocalTransform, WorldTransform, ParentEntity>();

    private readonly World _world;
    private readonly bool _ownsWorld;
    private readonly LevelRuntime? _runtime;
    private readonly ComponentRegistry _registry;
    private readonly Dictionary<Guid, Entity> _entitiesById = [];
    private readonly Dictionary<Guid, HashSet<string>> _authoredComponentTypes = [];
    private readonly Dictionary<Guid, List<LevelComponentData>> _unknownComponents = [];
    private bool _disposed;

    /// <summary>Creates a bridge bound to a live <see cref="LevelRuntime" /> and subscribes to <see cref="LevelRuntime.OnHotReloaded" />.</summary>
    public LevelEcsBridge(
        World world,
        LevelRuntime runtime,
        ComponentRegistry registry,
        bool ownsWorld = false)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _ownsWorld = ownsWorld;

        HandleTable = new RenderMeshHandleTable();
        Scheduler = new SystemScheduler();
        if (runtime.Physics is { } levelPhys)
        {
            Scheduler.Add(new PhysicsToEcsSystem(levelPhys.Physics));
            Scheduler.Add(new VolumeTriggerDispatchSystem(levelPhys));
        }
        Scheduler.Add(new HierarchyTransformSystem());
        if (runtime.Physics is { } phys)
            Scheduler.Add(new EcsToPhysicsSystem(phys.Physics));
        RenderSystem = new EcsToRenderSystem(runtime.Scene.OpaqueScene, runtime.Scene.TransparentScene, HandleTable);
        Scheduler.Add(RenderSystem);

        _runtime.OnHotReloaded += HandleHotReload;
    }

    /// <summary>
    ///     Creates a lightweight headless bridge bound directly to a <see cref="GpuScene" /> without requiring a Vulkan
    ///     <see cref="LevelRuntime" /> (useful for dedicated servers, simulation workers, and unit tests).
    /// </summary>
    public LevelEcsBridge(
        World world,
        ComponentRegistry registry,
        GpuScene opaqueScene,
        GpuScene? transparentScene = null,
        LevelPhysics? physics = null,
        bool ownsWorld = false)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _ownsWorld = ownsWorld;

        HandleTable = new RenderMeshHandleTable();
        Scheduler = new SystemScheduler();
        if (physics is not null)
        {
            Scheduler.Add(new PhysicsToEcsSystem(physics.Physics));
            Scheduler.Add(new VolumeTriggerDispatchSystem(physics));
        }
        Scheduler.Add(new HierarchyTransformSystem());
        if (physics is not null)
            Scheduler.Add(new EcsToPhysicsSystem(physics.Physics));
        RenderSystem = new EcsToRenderSystem(opaqueScene, transparentScene, HandleTable);
        Scheduler.Add(RenderSystem);
    }

    public World World => _world;
    public ComponentRegistry Registry => _registry;
    public RenderMeshHandleTable HandleTable { get; }
    public SystemScheduler Scheduler { get; }
    public EcsToRenderSystem RenderSystem { get; }
    public int EntityCount => _entitiesById.Count;

    /// <summary>Looks up the Arch entity linked to <paramref name="levelEntityId" />.</summary>
    public bool TryGetEntity(Guid levelEntityId, out Entity entity) =>
        _entitiesById.TryGetValue(levelEntityId, out entity);

    /// <summary>Returns any unknown (unregistered) components preserved verbatim for <paramref name="levelEntityId" />.</summary>
    public IReadOnlyList<LevelComponentData> GetPreservedUnknownComponents(Guid levelEntityId) =>
        _unknownComponents.TryGetValue(levelEntityId, out var list) ? list : [];

    /// <summary>Hydrates the Arch world from all objects currently loaded in the bound <see cref="LevelRuntime" />.</summary>
    public void PopulateFromLevel()
    {
        if (_runtime is null)
            throw new InvalidOperationException("PopulateFromLevel() requires a LevelRuntime-backed bridge; call SyncFromLevel(level) for headless bridges.");

        ClearEntities();
        HandleTable.Clear();

        foreach (var live in _runtime.Objects)
            CreateEntityForRuntimeObject(live);

        LinkParents(_runtime.Level.Objects);
    }

    /// <summary>
    ///     Diffs the ECS world against <paramref name="level" /> by <see cref="LevelEntityId" />: spawns added objects,
    ///     destroys removed objects, and updates transforms/authored components in-place while preserving any runtime-only
    ///     ECS components attached to existing entities.
    /// </summary>
    public void SyncFromLevel(Level level)
    {
        ArgumentNullException.ThrowIfNull(level);
        var presentIds = new HashSet<Guid>(level.Objects.Count);

        foreach (var obj in level.Objects)
            presentIds.Add(obj.Id);

        // 1. Destroy entities whose LevelObjects were removed.
        List<Guid>? toRemove = null;
        foreach (var id in _entitiesById.Keys)
        {
            if (!presentIds.Contains(id))
            {
                toRemove ??= [];
                toRemove.Add(id);
            }
        }
        if (toRemove is not null)
        {
            foreach (var id in toRemove)
                DestroyEntityById(id);
        }

        // 2. Spawn new objects or update existing ones in-place (preserving unrelated runtime components!).
        foreach (var obj in level.Objects)
        {
            if (_entitiesById.TryGetValue(obj.Id, out var existing) && _world.IsAlive(existing))
                UpdateEntityFromObject(existing, obj);
            else
                CreateEntityForDataObject(obj);
        }

        // 3. Re-sync ParentEntity links.
        LinkParents(level.Objects);

        // 4. Refresh GPU handle slices if backed by a live LevelRuntime (swap-remove safe).
        if (_runtime is not null)
            RefreshAllRuntimeHandles();
    }

    /// <summary>
    ///     Spawns a new <see cref="LevelObject" /> through <see cref="LevelRuntime.AddObject" /> and creates its linked
    ///     ECS entity, keeping GPU handles swap-remove safe.
    /// </summary>
    public Entity SpawnObject(LevelObject obj)
    {
        if (_runtime is null)
            throw new InvalidOperationException("SpawnObject requires a LevelRuntime-backed bridge.");
        var live = _runtime.AddObject(obj);
        var entity = CreateEntityForRuntimeObject(live);
        if (obj.ParentId is { } pid && _runtime.FindObject(pid) is { } parent)
        {
            LinkParent(entity, obj, parent.Data);
            MarkTransformDirty(entity);
        }
        return entity;
    }

    /// <summary>
    ///     Destroys the ECS entity and removes its object through <see cref="LevelRuntime.RemoveObject" />, refreshing
    ///     handle slots so no <see cref="RenderMesh" /> references go stale after <see cref="GpuScene" /> swap-remove.
    /// </summary>
    public bool DestroyObject(Guid levelObjectId)
    {
        if (_runtime is null)
            return DestroyEntityById(levelObjectId);

        var existed = DestroyEntityById(levelObjectId);
        _runtime.RemoveObject(levelObjectId, out _);
        RefreshAllRuntimeHandles();
        return existed;
    }

    /// <summary>Marks <paramref name="entity" /> as having a modified <see cref="LocalTransform" />.</summary>
    public void MarkTransformDirty(Entity entity)
    {
        if (_world.IsAlive(entity) && !_world.Has<TransformDirty>(entity))
            _world.Add<TransformDirty>(entity);
    }

    /// <summary>Runs one frame of all scheduled systems.</summary>
    public void Update(float dt) => Scheduler.Step(_world, dt);

    /// <summary>
    ///     Serializes all registered components currently attached to <paramref name="entity" /> back into
    ///     <see cref="LevelComponentData" /> entries, preserving any unknown components originally loaded on it.
    /// </summary>
    public LevelComponentData[] ExportComponents(Entity entity)
    {
        if (!_world.IsAlive(entity)) return [];
        var result = new List<LevelComponentData>();
        var emittedTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reg in _registry.Registrations)
        {
            var json = reg.SerializeFromEntity(_world, entity);
            if (json is { } el)
            {
                result.Add(new LevelComponentData(reg.Schema.TypeId, el));
                emittedTypes.Add(reg.Schema.TypeId);
            }
        }

        if (_world.Has<LevelEntityId>(entity))
        {
            var id = _world.Get<LevelEntityId>(entity).Id;
            if (_unknownComponents.TryGetValue(id, out var preserved))
            {
                foreach (var comp in preserved)
                {
                    if (emittedTypes.Add(comp.Type))
                        result.Add(new LevelComponentData(comp.Type, comp.Data.Clone()));
                }
            }
        }

        return [.. result];
    }

    private void HandleHotReload()
    {
        if (_disposed || _runtime is null) return;
        SyncFromLevel(_runtime.Level);
    }

    private Entity CreateEntityForRuntimeObject(LevelObjectRuntime live)
    {
        var obj = live.Data;
        var entity = _world.Create(
            new LevelEntityId(obj.Id),
            LocalTransform.FromLevelObject(obj),
            new WorldTransform(live.WorldMatrix),
            new EntityMeta(obj.Name, obj.Layer, [.. obj.Tags], obj.Properties));

        var mesh = HandleTable.Register(entity, live.InstanceHandles, obj.CastShadows, !live.Hidden);
        _world.Add(entity, in mesh);

        if (_runtime?.Physics is { } phys)
        {
            var body = phys.GetObjectBody(obj.Id);
            if (!body.IsNull)
            {
                var pb = new PhysicsBody(body, obj.Collider, syncFromPhysics: !obj.Static);
                _world.Add(entity, in pb);
            }
        }

        _entitiesById[obj.Id] = entity;
        SyncAuthoredComponents(entity, obj.Id, obj.Components);
        return entity;
    }

    private Entity CreateEntityForDataObject(LevelObject obj)
    {
        var entity = _world.Create(
            new LevelEntityId(obj.Id),
            LocalTransform.FromLevelObject(obj),
            new WorldTransform(obj.BuildWorldMatrix()),
            new EntityMeta(obj.Name, obj.Layer, [.. obj.Tags], obj.Properties),
            new TransformDirty());

        _entitiesById[obj.Id] = entity;
        SyncAuthoredComponents(entity, obj.Id, obj.Components);
        return entity;
    }

    private void UpdateEntityFromObject(Entity entity, LevelObject obj)
    {
        var local = LocalTransform.FromLevelObject(obj);
        if (_world.Has<LocalTransform>(entity)) _world.Set(entity, in local);
        else _world.Add(entity, in local);

        var meta = new EntityMeta(obj.Name, obj.Layer, [.. obj.Tags], obj.Properties);
        if (_world.Has<EntityMeta>(entity)) _world.Set(entity, in meta);
        else _world.Add(entity, in meta);

        if (!_world.Has<TransformDirty>(entity))
            _world.Add<TransformDirty>(entity);

        if (_runtime?.Physics is { } phys)
        {
            var body = phys.GetObjectBody(obj.Id);
            if (!body.IsNull)
            {
                var pb = new PhysicsBody(body, obj.Collider, syncFromPhysics: !obj.Static);
                if (_world.Has<PhysicsBody>(entity)) _world.Set(entity, in pb);
                else _world.Add(entity, in pb);
            }
            else if (_world.Has<PhysicsBody>(entity))
            {
                _world.Remove<PhysicsBody>(entity);
            }
        }

        SyncAuthoredComponents(entity, obj.Id, obj.Components);
    }

    private void SyncAuthoredComponents(Entity entity, Guid objId, IReadOnlyList<LevelComponentData> components)
    {
        if (!_authoredComponentTypes.TryGetValue(objId, out var prevAuthored))
        {
            prevAuthored = new HashSet<string>(StringComparer.Ordinal);
            _authoredComponentTypes[objId] = prevAuthored;
        }

        var nextAuthored = new HashSet<string>(StringComparer.Ordinal);
        List<LevelComponentData>? unknowns = null;

        foreach (var comp in components)
        {
            if (_registry.AttachFromJson(_world, entity, comp.Type, comp.Data))
            {
                nextAuthored.Add(comp.Type);
            }
            else
            {
                unknowns ??= [];
                unknowns.Add(new LevelComponentData(comp.Type, comp.Data.Clone()));
            }
        }

        // Remove components that were previously authored in level JSON but removed on hot-reload,
        // without touching any runtime-only components that were never in prevAuthored!
        foreach (var oldType in prevAuthored)
        {
            if (!nextAuthored.Contains(oldType))
                _registry.RemoveFromEntity(_world, entity, oldType);
        }

        _authoredComponentTypes[objId] = nextAuthored;
        if (unknowns is not null) _unknownComponents[objId] = unknowns;
        else _unknownComponents.Remove(objId);
    }

    private void LinkParents(IReadOnlyList<LevelObject> objects)
    {
        var byId = new Dictionary<Guid, LevelObject>(objects.Count);
        foreach (var obj in objects) byId[obj.Id] = obj;

        foreach (var obj in objects)
        {
            if (_entitiesById.TryGetValue(obj.Id, out var entity) && _world.IsAlive(entity))
                LinkParent(entity, obj, obj.ParentId is { } parentId ? byId.GetValueOrDefault(parentId) : null);
        }
    }

    // Level objects keep world transforms whatever their parent, so a child's becomes relative to where its parent was
    // placed. The entity must still have the transform of obj.
    private void LinkParent(Entity entity, LevelObject obj, LevelObject? parent)
    {
        // Physics gives a body it moves a world pose, and LevelRuntime doesn't move such an object with its parent either.
        var movesByItself = !obj.Static && _runtime?.Physics is { MoveObjects: true } && _world.Has<PhysicsBody>(entity);

        if (parent is not null && !movesByItself
            && _entitiesById.TryGetValue(parent.Id, out var parentEntity) && _world.IsAlive(parentEntity))
        {
            var local = LocalTransform.FromMatrix(obj.BuildWorldMatrix() * parent.BuildWorldMatrix().Inverted());
            _world.Set(entity, in local);
            var pe = new ParentEntity(parentEntity);
            if (_world.Has<ParentEntity>(entity)) _world.Set(entity, in pe);
            else _world.Add(entity, in pe);
        }
        else if (_world.Has<ParentEntity>(entity))
        {
            _world.Remove<ParentEntity>(entity);
        }
    }

    // Leaves the children of an entity that's about to go where they are. Without their parent, their local transforms
    // would put them near the origin.
    private void DetachChildren(Entity parent)
    {
        List<Entity>? children = null;
        var query = _world.Query(in ChildrenQuery);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var links = chunk.GetUsedSpan<ParentEntity>();
            for (var i = 0; i < count; i++)
            {
                if (links[i].Parent != parent) continue;
                children ??= [];
                children.Add(chunk.Entity(i));
            }
        }
        if (children is null) return;

        foreach (var child in children)
        {
            var local = LocalTransform.FromMatrix(_world.Get<WorldTransform>(child).Value);
            _world.Set(child, in local);
            _world.Remove<ParentEntity>(child);
        }
    }

    private void RefreshAllRuntimeHandles()
    {
        if (_runtime is null) return;
        HandleTable.Clear();
        foreach (var live in _runtime.Objects)
        {
            if (!_entitiesById.TryGetValue(live.Id, out var entity) || !_world.IsAlive(entity))
                continue;
            var mesh = HandleTable.Register(entity, live.InstanceHandles, live.Data.CastShadows, !live.Hidden);
            if (_world.Has<RenderMesh>(entity)) _world.Set(entity, in mesh);
            else _world.Add(entity, in mesh);
        }
    }

    private bool DestroyEntityById(Guid id)
    {
        _authoredComponentTypes.Remove(id);
        _unknownComponents.Remove(id);
        if (!_entitiesById.Remove(id, out var entity))
            return false;
        if (_world.IsAlive(entity))
        {
            DetachChildren(entity);
            _world.Destroy(entity);
        }
        return true;
    }

    private void ClearEntities()
    {
        foreach (var entity in _entitiesById.Values)
        {
            if (_world.IsAlive(entity))
                _world.Destroy(entity);
        }
        _entitiesById.Clear();
        _authoredComponentTypes.Clear();
        _unknownComponents.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_runtime is not null)
            _runtime.OnHotReloaded -= HandleHotReload;
        ClearEntities();
        if (_ownsWorld)
            World.Destroy(_world);
    }
}
