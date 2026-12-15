using Arch.Core;
using OpenTK.Mathematics;
using Sundex.Audio;
using Sundex.ECS.Components;
using Sundex.Engine.Renderer.Scene;
using Sundex.Physics;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using World = Arch.Core.World;

namespace Sundex.ECS;

/// <summary>Execution phase within <see cref="SystemScheduler" />.</summary>
public enum EcsPhase
{
    FixedUpdate = 0,
    Update = 1,
    LateUpdate = 2,
    SyncToRender = 3
}

/// <summary>One ordered ECS system executed by <see cref="SystemScheduler" />.</summary>
public interface IEcsSystem
{
    EcsPhase Phase { get; }
    void Execute(World world, float dt);
}

/// <summary>
///     Reads transforms from awake dynamic Box3D bodies into <see cref="LocalTransform" /> and tags entities with
///     <see cref="TransformDirty" />. Zero managed allocations in steady state.
/// </summary>
public sealed class PhysicsToEcsSystem(PhysicsWorld physics) : IEcsSystem
{
    private static readonly QueryDescription QueryDesc = new QueryDescription()
        .WithAll<PhysicsBody, LocalTransform>();

    private readonly List<Entity> _newlyDirty = new(256);

    public EcsPhase Phase => EcsPhase.FixedUpdate;

    public void Execute(World world, float dt)
    {
        _newlyDirty.Clear();

        var query = world.Query(in QueryDesc);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var bodies = chunk.GetUsedSpan<PhysicsBody>();
            var locals = chunk.GetUsedSpan<LocalTransform>();
            var hasDirty = chunk.Has<TransformDirty>();

            for (var i = 0; i < count; i++)
            {
                ref readonly var pb = ref bodies[i];
                if (!pb.SyncFromPhysics || pb.Body.IsNull || !physics.IsAwake(pb.Body))
                    continue;

                physics.GetTransform(pb.Body, out var pos, out var rot);
                ref var local = ref locals[i];
                local.Position = (Vector3)pos;
                local.Rotation = rot;

                if (!hasDirty)
                    _newlyDirty.Add(chunk.Entity(i));
            }
        }

        for (var i = 0; i < _newlyDirty.Count; i++)
        {
            var entity = _newlyDirty[i];
            if (world.IsAlive(entity) && !world.Has<TransformDirty>(entity))
                world.Add<TransformDirty>(entity);
        }
    }
}

/// <summary>
///     Computes <see cref="WorldTransform" /> for dirty root entities and propagates hierarchical transforms down
///     <see cref="ParentEntity" /> chains. Zero managed allocations in steady state.
/// </summary>
public sealed class HierarchyTransformSystem : IEcsSystem
{
    private static readonly QueryDescription DirtyRootsQuery = new QueryDescription()
        .WithAll<LocalTransform, WorldTransform, TransformDirty>()
        .WithNone<ParentEntity>();

    private static readonly QueryDescription AllChildrenQuery = new QueryDescription()
        .WithAll<LocalTransform, WorldTransform, ParentEntity>();

    private int[] _dirtyStamp = new int[1024];
    private int[] _resolvedStamp = new int[1024];
    private int _stamp;
    private readonly List<Entity> _markDirty = new(256);
    private readonly List<Entity> _chain = new(16);

    public EcsPhase Phase => EcsPhase.LateUpdate;

    public void Execute(World world, float dt)
    {
        if (++_stamp == int.MaxValue)
        {
            Array.Clear(_dirtyStamp);
            Array.Clear(_resolvedStamp);
            _stamp = 1;
        }
        var stamp = _stamp;
        _markDirty.Clear();

        // Pass 1: Update all dirty root entities directly in contiguous chunk spans.
        var rootQuery = world.Query(in DirtyRootsQuery);
        foreach (ref var chunk in rootQuery.GetChunkIterator())
        {
            var count = chunk.Count;
            var locals = chunk.GetUsedSpan<LocalTransform>();
            var worlds = chunk.GetUsedSpan<WorldTransform>();

            for (var i = 0; i < count; i++)
            {
                worlds[i].Value = locals[i].BuildMatrix();
                var id = chunk.Entity(i).Id;
                EnsureStampCapacity(id);
                _dirtyStamp[id] = stamp;
                _resolvedStamp[id] = stamp;
            }
        }

        // Pass 2: Propagate to child entities whenever either the child or any ancestor is dirty.
        var childQuery = world.Query(in AllChildrenQuery);
        foreach (ref var chunk in childQuery.GetChunkIterator())
        {
            var count = chunk.Count;
            var hasDirty = chunk.Has<TransformDirty>();

            for (var i = 0; i < count; i++)
            {
                var entity = chunk.Entity(i);
                EnsureStampCapacity(entity.Id);
                if (_resolvedStamp[entity.Id] == stamp) continue;

                // Walk upward to see if this entity or any ancestor is dirty this frame.
                _chain.Clear();
                var cur = entity;
                var anyDirty = hasDirty;
                var guard = 0;

                while (guard++ < 64)
                {
                    EnsureStampCapacity(cur.Id);
                    if (_resolvedStamp[cur.Id] == stamp)
                    {
                        if (_dirtyStamp[cur.Id] == stamp) anyDirty = true;
                        break;
                    }

                    if (!anyDirty && world.Has<TransformDirty>(cur))
                        anyDirty = true;

                    _chain.Add(cur);
                    if (!world.Has<ParentEntity>(cur))
                        break;

                    var parent = world.Get<ParentEntity>(cur).Parent;
                    if (parent == Entity.Null || !world.IsAlive(parent) || parent == cur)
                        break;
                    cur = parent;
                }

                if (!anyDirty)
                {
                    for (var c = 0; c < _chain.Count; c++)
                        _resolvedStamp[_chain[c].Id] = stamp;
                    continue;
                }

                // Resolve top-down from highest unresolved ancestor to leaf child.
                for (var c = _chain.Count - 1; c >= 0; c--)
                {
                    var node = _chain[c];
                    EnsureStampCapacity(node.Id);
                    var localMat = world.Has<LocalTransform>(node)
                        ? world.Get<LocalTransform>(node).BuildMatrix()
                        : Matrix4.Identity;

                    Matrix4 worldMat;
                    if (world.Has<ParentEntity>(node))
                    {
                        var parent = world.Get<ParentEntity>(node).Parent;
                        worldMat = parent != Entity.Null && world.IsAlive(parent) && world.Has<WorldTransform>(parent)
                            ? localMat * world.Get<WorldTransform>(parent).Value
                            : localMat;
                    }
                    else
                    {
                        worldMat = localMat;
                    }

                    if (world.Has<WorldTransform>(node))
                        world.Get<WorldTransform>(node).Value = worldMat;

                    _dirtyStamp[node.Id] = stamp;
                    _resolvedStamp[node.Id] = stamp;

                    if (!world.Has<TransformDirty>(node))
                        _markDirty.Add(node);
                }
            }
        }

        for (var i = 0; i < _markDirty.Count; i++)
        {
            var entity = _markDirty[i];
            if (world.IsAlive(entity) && !world.Has<TransformDirty>(entity))
                world.Add<TransformDirty>(entity);
        }
    }

    private void EnsureStampCapacity(int entityId)
    {
        if ((uint)entityId < (uint)_dirtyStamp.Length) return;
        var next = Math.Max(_dirtyStamp.Length * 2, entityId + 256);
        Array.Resize(ref _dirtyStamp, next);
        Array.Resize(ref _resolvedStamp, next);
    }
}

/// <summary>
///     Pushes dirty kinematic <see cref="PhysicsBody" /> transforms into <see cref="PhysicsWorld" />.
///     Runs in <see cref="EcsPhase.SyncToRender" /> before <see cref="EcsToRenderSystem" /> clears <see cref="TransformDirty" />.
/// </summary>
public sealed class EcsToPhysicsSystem(PhysicsWorld physics) : IEcsSystem
{
    private static readonly QueryDescription QueryDesc = new QueryDescription()
        .WithAll<PhysicsBody, WorldTransform, TransformDirty>();

    public EcsPhase Phase => EcsPhase.SyncToRender;

    public void Execute(World world, float dt)
    {
        var query = world.Query(in QueryDesc);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var bodies = chunk.GetUsedSpan<PhysicsBody>();
            var worlds = chunk.GetUsedSpan<WorldTransform>();

            for (var i = 0; i < count; i++)
            {
                ref readonly var pb = ref bodies[i];
                if (pb.SyncFromPhysics || pb.Body.IsNull) continue;

                ref readonly var m = ref worlds[i].Value;
                var pos = new Vector3d(m.M41, m.M42, m.M43);
                var rot = m.ExtractRotation();
                physics.SetTransform(pb.Body, pos, rot);
            }
        }
    }
}

/// <summary>
///     Sweeps dirty <see cref="RenderMesh" /> entities in contiguous Arch chunks and updates their
///     <see cref="GpuScene" /> instance transforms, then clears <see cref="TransformDirty" />.
///     Zero managed allocations in steady state.
/// </summary>
public sealed class EcsToRenderSystem(
    GpuScene opaqueScene,
    GpuScene? transparentScene = null,
    RenderMeshHandleTable? handleTable = null,
    bool clearTransformDirty = true) : IEcsSystem
{
    private static readonly QueryDescription DirtyRenderQuery = new QueryDescription()
        .WithAll<RenderMesh, WorldTransform, TransformDirty>();

    private static readonly QueryDescription AllDirtyQuery = new QueryDescription()
        .WithAll<TransformDirty>();

    public EcsPhase Phase => EcsPhase.SyncToRender;

    /// <summary>Number of GPU instance transforms updated during the most recent <see cref="Execute" /> call.</summary>
    public int LastUpdatedInstances { get; private set; }

    public void Execute(World world, float dt)
    {
        var updated = 0;
        var query = world.Query(in DirtyRenderQuery);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var meshes = chunk.GetUsedSpan<RenderMesh>();
            var worlds = chunk.GetUsedSpan<WorldTransform>();

            for (var i = 0; i < count; i++)
            {
                ref readonly var mesh = ref meshes[i];
                if (!mesh.Visible || mesh.HandleCount <= 0 || mesh.HandleOffset < 0)
                    continue;

                ref readonly var mat = ref worlds[i].Value;

                if (handleTable is not null)
                {
                    var slots = handleTable.GetSlice(mesh.HandleOffset, mesh.HandleCount);
                    for (var s = 0; s < slots.Length; s++)
                    {
                        ref readonly var slot = ref slots[s];
                        if (!slot.Active || slot.InstanceIndex < 0) continue;
                        var target = slot.Transparent ? transparentScene : opaqueScene;
                        if (target is null || (uint)slot.InstanceIndex >= (uint)target.InstanceCount) continue;
                        target.UpdateTransform(slot.InstanceIndex, in mat);
                        target.UpdateCastShadows(slot.InstanceIndex, mesh.CastShadows);
                        updated++;
                    }
                }
                else
                {
                    var target = mesh.Transparent ? transparentScene : opaqueScene;
                    if (target is null) continue;
                    var end = mesh.HandleOffset + mesh.HandleCount;
                    for (var idx = mesh.HandleOffset; idx < end; idx++)
                    {
                        if ((uint)idx >= (uint)target.InstanceCount) break;
                        target.UpdateTransform(idx, in mat);
                        target.UpdateCastShadows(idx, mesh.CastShadows);
                        updated++;
                    }
                }
            }
        }

        LastUpdatedInstances = updated;

        if (clearTransformDirty)
            world.Remove<TransformDirty>(in AllDirtyQuery);
    }
}

/// <summary>Appends entity-attached <see cref="LightEmitter" /> components into <see cref="Scene3DData.Lights" />.</summary>
public sealed class EcsToLightSystem(Scene3DData scene, DayNight? dayNight = null) : IEcsSystem
{
    private static readonly QueryDescription QueryDesc = new QueryDescription()
        .WithAll<LightEmitter, WorldTransform>();

    public EcsPhase Phase => EcsPhase.SyncToRender;

    public void Execute(World world, float dt)
    {
        var sunAlt = dayNight is not null ? Ephemeris.Altitude(dayNight.Sky.TowardSun) : -1f;
        var query = world.Query(in QueryDesc);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var lights = chunk.GetUsedSpan<LightEmitter>();
            var worlds = chunk.GetUsedSpan<WorldTransform>();

            for (var i = 0; i < count; i++)
            {
                ref readonly var l = ref lights[i];
                if (l.Intensity <= 1e-4f || l.Radius <= 1e-4f) continue;
                if (l.NightOnly && sunAlt > 0.08f) continue;

                ref readonly var mat = ref worlds[i].Value;
                var pos = new Vector3(mat.M41, mat.M42, mat.M43);
                if (l.Type == LevelLightType.Spot)
                {
                    var dir = Vector3.Normalize(new Vector3(-mat.M31, -mat.M32, -mat.M33));
                    scene.Lights.AddSpotLight(pos, dir, l.Radius, l.Color, l.Intensity, l.InnerCone, l.OuterCone);
                }
                else
                {
                    scene.Lights.AddPointLight(pos, l.Radius, l.Color, l.Intensity);
                }
            }
        }
    }
}

/// <summary>Dispatches <see cref="LevelPhysics.TriggerEvents" /> to subscribers matched with <see cref="VolumeTrigger" /> entities.</summary>
public sealed class VolumeTriggerDispatchSystem(LevelPhysics levelPhysics) : IEcsSystem
{
    private static readonly QueryDescription QueryDesc = new QueryDescription()
        .WithAll<VolumeTrigger>();

    public EcsPhase Phase => EcsPhase.FixedUpdate;

    public event Action<Entity, VolumeTrigger, VolumeTriggerEvent>? OnVolumeTrigger;

    public void Execute(World world, float dt)
    {
        var events = levelPhysics.TriggerEvents;
        if (events.Count == 0 || OnVolumeTrigger is null) return;

        var query = world.Query(in QueryDesc);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var triggers = chunk.GetUsedSpan<VolumeTrigger>();
            for (var i = 0; i < count; i++)
            {
                ref readonly var trig = ref triggers[i];
                for (var e = 0; e < events.Count; e++)
                {
                    if (events[e].VolumeId == trig.VolumeId)
                        OnVolumeTrigger.Invoke(chunk.Entity(i), trig, events[e]);
                }
            }
        }
    }
}

/// <summary>
///     Syncs 3D positions, velocities, volume, and attenuation ranges for ECS entities carrying
///     <see cref="AudioSource" /> + <see cref="WorldTransform" /> into <see cref="AudioDevice" /> spatial voices.
/// </summary>
public sealed class EcsToAudioSystem : IEcsSystem, IDisposable
{
    private static readonly QueryDescription QueryDesc = new QueryDescription()
        .WithAll<AudioSource, WorldTransform>();

    private readonly Func<string, AudioBuffer?> _resolveBuffer;
    private readonly Dictionary<string, AudioBuffer?> _buffers = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ActiveVoice> _voices = [];
    private readonly HashSet<int> _seenIds = [];
    private readonly List<int> _staleIds = [];

    private sealed class ActiveVoice(string clip, AudioVoice voice, System.Numerics.Vector3 lastPos)
    {
        public string Clip { get; } = clip;
        public AudioVoice Voice { get; } = voice;
        public System.Numerics.Vector3 LastPosition { get; set; } = lastPos;
    }

    public EcsToAudioSystem(Func<string, AudioBuffer?> resolveBuffer)
    {
        _resolveBuffer = resolveBuffer ?? throw new ArgumentNullException(nameof(resolveBuffer));
    }

    public EcsPhase Phase => EcsPhase.SyncToRender;

    public void Execute(World world, float dt)
    {
        _seenIds.Clear();
        var invDt = dt > 1e-5f ? 1f / dt : 0f;

        var query = world.Query(in QueryDesc);
        foreach (ref var chunk in query.GetChunkIterator())
        {
            var count = chunk.Count;
            var sources = chunk.GetUsedSpan<AudioSource>();
            var worlds = chunk.GetUsedSpan<WorldTransform>();

            for (var i = 0; i < count; i++)
            {
                ref readonly var src = ref sources[i];
                if (string.IsNullOrWhiteSpace(src.Clip)) continue;

                var entityId = chunk.Entity(i).Id;
                _seenIds.Add(entityId);

                ref readonly var mat = ref worlds[i].Value;
                var pos = new System.Numerics.Vector3(mat.M41, mat.M42, mat.M43);

                if (_voices.TryGetValue(entityId, out var existing) && !string.Equals(existing.Clip, src.Clip, StringComparison.Ordinal))
                {
                    existing.Voice.Dispose();
                    _voices.Remove(entityId);
                    existing = null;
                }

                if (existing is null)
                {
                    var buffer = GetOrLoadBuffer(src.Clip);
                    if (buffer is null) continue;
                    var voice = buffer.CreateVoice(spatial: true);
                    voice.WorldPosition = pos;
                    voice.Volume = MathF.Max(0f, src.Volume);
                    voice.MinDistance = MathF.Max(0.05f, src.MinDist);
                    voice.MaxDistance = MathF.Max(voice.MinDistance, src.MaxDist);
                    voice.Looping = src.Looping;
                    voice.Paused = false;
                    _voices[entityId] = new ActiveVoice(src.Clip, voice, pos);
                }
                else
                {
                    var vel = invDt > 0f ? (pos - existing.LastPosition) * invDt : System.Numerics.Vector3.Zero;
                    existing.LastPosition = pos;
                    existing.Voice.WorldPosition = pos;
                    existing.Voice.Velocity = vel;
                    existing.Voice.Volume = MathF.Max(0f, src.Volume);
                    existing.Voice.MinDistance = MathF.Max(0.05f, src.MinDist);
                    existing.Voice.MaxDistance = MathF.Max(existing.Voice.MinDistance, src.MaxDist);
                    existing.Voice.Looping = src.Looping;
                }
            }
        }

        _staleIds.Clear();
        foreach (var id in _voices.Keys)
            if (!_seenIds.Contains(id))
                _staleIds.Add(id);

        for (var i = 0; i < _staleIds.Count; i++)
        {
            if (_voices.Remove(_staleIds[i], out var v))
                v.Voice.Dispose();
        }
    }

    private AudioBuffer? GetOrLoadBuffer(string clip)
    {
        if (_buffers.TryGetValue(clip, out var cached)) return cached;
        AudioBuffer? loaded = null;
        try
        {
            loaded = _resolveBuffer(clip);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            loaded = null;
        }
        _buffers[clip] = loaded;
        return loaded;
    }

    public void Dispose()
    {
        foreach (var v in _voices.Values) v.Voice.Dispose();
        _voices.Clear();
        _buffers.Clear();
    }
}
