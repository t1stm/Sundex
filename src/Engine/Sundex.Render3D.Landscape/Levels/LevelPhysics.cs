using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Buildings;
using Sundex.Render3D.Landscape.Roads;
using Sundex.Render3D.Landscape.Water;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>A shape entering or leaving a <see cref="LevelVolumeKind.Trigger" /> sensor during a physics step.</summary>
public readonly record struct VolumeTriggerEvent(Guid VolumeId, ShapeId Visitor, ulong VisitorUserData, bool Entered);

/// <summary>
///     A level's collision: a <see cref="PhysicsWorld" /> holding its ground and trees near the points
///     <see cref="Update" /> is given, and a static collider for every placed object whose
///     <see cref="LevelObject.Collider" /> isn't <see cref="ColliderMode.None" />. <see cref="LevelRuntime" /> keeps
///     the objects in step with the level; a game without one calls <see cref="AddObject" /> and its siblings itself.
///     Call it from one thread.
/// </summary>
public sealed partial class LevelPhysics : IDisposable
{
    /// <summary>The fixed step <see cref="Update" /> advances the world by.</summary>
    public const float TimeStep = 1f / 60f;

    private const int MaxStepsPerUpdate = 4;

    // Objects have no mass setting, so a moving one weighs what a crate its size does, up to what a person can shove.
    private const float MovingDensity = 200f;
    private const float MaxMovingMass = 200f;

    // How far under the lowest ground a moving object falls before it's dropped, as past the edge of a fixed-size level.
    private const float FallLimit = 100f;

    private readonly record struct ObjectEntry(BodyId Body, ColliderMode Mode, string Mesh, Vector3 Scale, bool Moves, bool Driven = false);

    /// <summary>An object physics moves: where its body was before the last step and where it is after it.</summary>
    internal sealed class MovingObject(Guid id, BodyId body)
    {
        public readonly Guid Id = id;
        public readonly BodyId Body = body;
        public Vector3d From, To;
        public Quaternion FromRotation, ToRotation;

        // The box around its own shape, then around the objects attached to it too, from the body's origin.
        public Vector3 OwnMin, OwnMax, Min, Max;

        /// <summary>Where it was drawn last, without its scale.</summary>
        public Matrix4 Pose;
    }

    private readonly record struct RoadBody(BodyId Body, List<PhysicsMesh> Meshes);

    private readonly record struct VolumeEntry(BodyId Body, LevelVolumeKind Kind, LevelVolumeShape Shape, Vector3 Extents, int PolygonCount, PhysicsHull? Hull);

    private readonly Func<string, Stream> _openAsset;
    private readonly Func<string, string> _assetCacheKey;
    private readonly Dictionary<Guid, ObjectEntry> _bodies = [];
    private readonly Dictionary<BodyId, Guid> _objects = [];
    private readonly Dictionary<Guid, VolumeEntry> _volumeBodies = [];
    private readonly Dictionary<BodyId, Guid> _volumes = [];
    private readonly Dictionary<string, CollisionAsset> _assets = new(StringComparer.Ordinal);
    private readonly SensorEvent[] _sensorScratch = new SensorEvent[64];
    private readonly List<VolumeTriggerEvent> _triggerEvents = [];
    private readonly List<MovingObject> _moving = [];
    // Objects that are part of a moving one's body, and their shapes on it.
    private readonly Dictionary<Guid, ShapeId> _attached = [];
    private readonly Dictionary<Road, RoadBody> _roads = [];
    private readonly HashSet<Road> _nearRoads = [];
    private readonly Dictionary<Vector2i, RoadBody> _buildings = [];
    private readonly HashSet<Vector2i> _nearBuildings = [];
    private LevelPlots? _plots;
    private Vector3[] _points = [];
    private float _accumulator;

    /// <param name="world">The world whose ground and trees collide.</param>
    /// <param name="resolveAsset">Turns a level object's mesh path into the full path of its cooked mesh.</param>
    /// <param name="workerCount">Threads a physics step runs on.</param>
    public LevelPhysics(World world, Func<string, string> resolveAsset, int workerCount = 1)
        : this(world, path => File.OpenRead(resolveAsset(path)), resolveAsset, workerCount)
    {
    }

    /// <summary>Creates a physics world that reads cooked meshes from streams (supporting folders, <c>.snx.lib</c> and <c>.snx.lvl</c>).</summary>
    public LevelPhysics(World world, Func<string, Stream> openAsset, Func<string, string> assetCacheKey, int workerCount = 1)
    {
        _openAsset = openAsset;
        _assetCacheKey = assetCacheKey;
        Physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerCount);
        Landscape = new LandscapeColliders(Physics, world);
        Buoyancy = new BuoyancySystem(Physics, world);
    }

    public PhysicsWorld Physics { get; }
    public LandscapeColliders Landscape { get; }
    public BuoyancySystem Buoyancy { get; }

    /// <summary>Objects with a collider now.</summary>
    public int ObjectCount => _bodies.Count;

    /// <summary>
    ///     Whether objects that aren't <see cref="LevelObject.Static" /> get a body that falls and can be pushed, instead
    ///     of one that stays put. It applies to colliders made from then on; <see cref="LevelRuntime.MoveObjects" /> also
    ///     changes the ones a level already has.
    /// </summary>
    public bool MoveObjects { get; set; }

    internal IReadOnlyList<MovingObject> Moving => _moving;

    /// <summary>Trigger volume enter/exit events collected during the most recent <see cref="Update" /> call.</summary>
    public IReadOnlyList<VolumeTriggerEvent> TriggerEvents => _triggerEvents;

    /// <summary>
    ///     Streams the ground and trees around <paramref name="points" /> (the player, and anything else that moves) and
    ///     around the objects that move, then
    ///     steps the world in fixed <see cref="TimeStep" />s for <paramref name="dt" /> seconds and records trigger events.
    /// </summary>
    public void Update(float dt, ReadOnlySpan<Vector3> points)
    {
        _triggerEvents.Clear();
        points = WithMovingObjects(points);
        SyncRoads(points);
        SyncBuildings(points);
        Landscape.Update(points);
        _accumulator = MathF.Min(_accumulator + dt, TimeStep * MaxStepsPerUpdate);
        for (var steps = (int)(_accumulator / TimeStep); steps > 0; steps--)
        {
            AimDriven(steps);
            Buoyancy.Step(TimeStep);
            Physics.Step(TimeStep);
            CollectVolumeTriggerEvents(_triggerEvents);
            _accumulator -= TimeStep;
            foreach (var moving in _moving)
            {
                (moving.From, moving.FromRotation) = (moving.To, moving.ToRotation);
                Physics.GetTransform(moving.Body, out moving.To, out moving.ToRotation);
            }
        }

        SettleDriven();
        var lowest = Landscape.World.TerrainHeightRange.Min - FallLimit;
        for (var i = _moving.Count - 1; i >= 0; i--)
            if (_moving[i].To.Y < lowest)
                RemoveObject(_moving[i].Id);
    }

    private const float RoadRange = 128f;

    // The world's roads collide as they're drawn, potholes and curbs included, near what can touch them.
    private void SyncRoads(ReadOnlySpan<Vector3> points)
    {
        if (_roads.Count == 0 && Landscape.World.Roads.Roads.Count == 0) return;
        _nearRoads.Clear();
        foreach (var point in points) Landscape.World.Roads.Near(point.Xz, RoadRange * 1.5f, _nearRoads);
        foreach (var (road, body) in _roads)
            if (!_nearRoads.Contains(road))
            {
                _roads.Remove(road);
                DestroyRoad(body);
            }

        _nearRoads.Clear();
        foreach (var point in points) Landscape.World.Roads.Near(point.Xz, RoadRange, _nearRoads);
        foreach (var road in _nearRoads)
        {
            if (_roads.ContainsKey(road)) continue;
            var userData = LandscapeColliders.UserData(ColliderKind.Terrain);
            var body = Physics.CreateBody(BodyType.Static, Vector3d.Zero, Quaternion.Identity, userData);
            var options = new ShapeOptions { Category = CollisionLayers.Terrain, UserData = userData };
            var meshes = new List<PhysicsMesh>(road.Mesh.Chunks.Count);
            foreach (var chunk in road.Mesh.Chunks)
            {
                var vertices = new Vector3[chunk.VertexCount];
                for (var v = 0; v < vertices.Length; v++) vertices[v] = road.Mesh.Vertices[chunk.FirstVertex + v].Position;
                var indices = new int[chunk.IndexCount];
                for (var n = 0; n < indices.Length; n++) indices[n] = road.Mesh.Indices[chunk.FirstIndex + n] - chunk.FirstVertex;
                if (PhysicsMesh.Create(vertices, indices) is not { } mesh) continue;
                meshes.Add(mesh);
                Physics.AddMesh(body, mesh, Vector3.One, options);
            }
            _roads[road] = new RoadBody(body, meshes);
        }
    }

    private const float BuildingRange = 64f;

    // The blocks on the level's plots, a square of them at a time.
    private void SyncBuildings(ReadOnlySpan<Vector3> points)
    {
        var plots = Landscape.World.Level?.Plots;
        if (!ReferenceEquals(plots, _plots)) ClearBuildings();
        _plots = plots;
        if (plots is not { HasBuildings: true }) return;
        Find(plots, points, BuildingRange * 2f);
        foreach (var (at, body) in _buildings)
            if (!_nearBuildings.Contains(at))
            {
                _buildings.Remove(at);
                DestroyRoad(body);
            }

        Find(plots, points, BuildingRange);
        foreach (var at in _nearBuildings)
        {
            if (_buildings.ContainsKey(at) || !plots.TryGetCell(at, out var cell)) continue;
            var vertices = new List<RtVertex>();
            var indices = new List<uint>();
            foreach (var i in cell.Buildings) BuildingMesh.Add(Landscape.World, plots.All[i], vertices, indices);
            var userData = LandscapeColliders.UserData(ColliderKind.Terrain);
            var body = Physics.CreateBody(BodyType.Static, Vector3d.Zero, Quaternion.Identity, userData);
            var meshes = new List<PhysicsMesh>(1);
            if (PhysicsMesh.Create([.. vertices.ConvertAll(v => v.Position)], [.. indices.ConvertAll(i => (int)i)]) is { } mesh)
            {
                meshes.Add(mesh);
                Physics.AddMesh(body, mesh, Vector3.One, new ShapeOptions { Category = CollisionLayers.Terrain, UserData = userData });
            }
            _buildings[at] = new RoadBody(body, meshes);
        }

        void Find(LevelPlots within, ReadOnlySpan<Vector3> around, float range)
        {
            _nearBuildings.Clear();
            foreach (var point in around) within.FindCells(point.Xz - new Vector2(range), point.Xz + new Vector2(range), _nearBuildings);
        }
    }

    private void ClearBuildings()
    {
        foreach (var body in _buildings.Values) DestroyRoad(body);
        _buildings.Clear();
    }

    private void DestroyRoad(in RoadBody road)
    {
        Physics.DestroyBody(road.Body);
        foreach (var mesh in road.Meshes) mesh.Dispose();
    }

    // Every moving object keeps the ground under it, resting ones too, or it would fall through.
    private ReadOnlySpan<Vector3> WithMovingObjects(ReadOnlySpan<Vector3> points)
    {
        if (_moving.Count == 0) return points;
        var count = points.Length + _moving.Count;
        if (_points.Length < count) _points = new Vector3[count * 2];
        points.CopyTo(_points);
        for (var i = 0; i < _moving.Count; i++) _points[points.Length + i] = (Vector3)_moving[i].To;
        return _points.AsSpan(0, count);
    }

    /// <summary>Where <paramref name="moving" /> is now: between the last two steps, by the time since the last one.</summary>
    internal (Vector3 Position, Quaternion Rotation) PoseOf(MovingObject moving)
    {
        if (moving.From == moving.To && moving.FromRotation == moving.ToRotation)
            return ((Vector3)moving.To, moving.ToRotation);
        var t = _accumulator / TimeStep;
        return ((Vector3)Vector3d.Lerp(moving.From, moving.To, t),
            Quaternion.Slerp(moving.FromRotation, moving.ToRotation, t));
    }

    /// <summary>Appends trigger-volume enter/exit events from the last <see cref="PhysicsWorld.Step" /> into <paramref name="destination" />.</summary>
    public int CollectVolumeTriggerEvents(List<VolumeTriggerEvent> destination)
    {
        var count = Physics.GetSensorEvents(_sensorScratch);
        var added = 0;
        for (var i = 0; i < count; i++)
        {
            var ev = _sensorScratch[i];
            if (FindVolume(ev.Sensor) is not { } volId) continue;
            destination.Add(new VolumeTriggerEvent(volId, ev.Visitor, Physics.GetUserData(ev.Visitor), ev.Began));
            added++;
        }
        return added;
    }

    /// <summary>Returns the physics body currently assigned to level object <paramref name="id" />, or default if none.</summary>
    public BodyId GetObjectBody(Guid id) => _bodies.TryGetValue(id, out var entry) ? entry.Body : default;

    /// <summary>The level object a shape belongs to, or null for the ground, a tree, or something the app made.</summary>
    public Guid? FindObject(ShapeId shape)
    {
        if (LandscapeColliders.KindOf(Physics.GetUserData(shape)) != ColliderKind.LevelObject) return null;
        return _objects.TryGetValue(Physics.GetBody(shape), out var id) ? id : null;
    }

    /// <summary>The level volume a shape belongs to, or null when it is not a volume collider/sensor.</summary>
    public Guid? FindVolume(ShapeId shape)
    {
        if (LandscapeColliders.KindOf(Physics.GetUserData(shape)) != ColliderKind.LevelVolume) return null;
        return _volumes.TryGetValue(Physics.GetBody(shape), out var id) ? id : null;
    }

    /// <summary>Adds a static collider (<see cref="LevelVolumeKind.Blocker" />) or sensor (<see cref="LevelVolumeKind.Trigger" />) for <paramref name="volume" />.</summary>
    public void AddVolume(LevelVolume volume)
    {
        if (volume.Kind is not (LevelVolumeKind.Blocker or LevelVolumeKind.Trigger)) return;
        RemoveVolume(volume.Id);

        var rotation = RotationOf(volume.Rotation);
        var userData = LandscapeColliders.UserData(ColliderKind.LevelVolume);
        var body = Physics.CreateBody(BodyType.Static, (Vector3d)volume.Position, rotation, userData);
        var isTrigger = volume.Kind == LevelVolumeKind.Trigger;
        var options = new ShapeOptions
        {
            Category = isTrigger ? CollisionLayers.Sensor : CollisionLayers.Default,
            UserData = userData,
            IsSensor = isTrigger,
            SensorEvents = isTrigger
        };
        PhysicsHull? hull = null;
        try
        {
            if (volume.Shape == LevelVolumeShape.Sphere)
            {
                Physics.AddSphere(body, Vector3.Zero, MathF.Max(0.05f, volume.Extents.X), options);
            }
            else if (volume.Shape == LevelVolumeShape.Polygon && volume.Polygon.Count >= 3)
            {
                var halfY = MathF.Max(0.05f, MathF.Abs(volume.Extents.Y));
                var pts = new Vector3[volume.Polygon.Count * 2];
                for (var i = 0; i < volume.Polygon.Count; i++)
                {
                    var p = volume.Polygon[i];
                    pts[i * 2] = new Vector3(p.X, -halfY, p.Y);
                    pts[i * 2 + 1] = new Vector3(p.X, halfY, p.Y);
                }
                hull = PhysicsHull.Create(pts);
                if (hull is not null)
                    Physics.AddHull(body, hull, Vector3.One, options);
                else
                    Physics.AddBox(body, Abs(volume.Extents), Vector3.Zero, options);
            }
            else
            {
                Physics.AddBox(body, Abs(volume.Extents), Vector3.Zero, options);
            }
        }
        catch
        {
            hull?.Dispose();
            Physics.DestroyBody(body);
            throw;
        }

        _volumeBodies[volume.Id] = new VolumeEntry(body, volume.Kind, volume.Shape, volume.Extents, volume.Polygon.Count, hull);
        _volumes[body] = volume.Id;
    }

    public void UpdateVolume(LevelVolume volume)
    {
        if (_volumeBodies.TryGetValue(volume.Id, out var existing)
            && existing.Kind == volume.Kind
            && existing.Shape == volume.Shape
            && existing.Extents == volume.Extents
            && existing.Shape != LevelVolumeShape.Polygon)
        {
            Physics.SetTransform(existing.Body, (Vector3d)volume.Position, RotationOf(volume.Rotation));
            return;
        }
        RemoveVolume(volume.Id);
        AddVolume(volume);
    }

    public void RemoveVolume(Guid id)
    {
        if (!_volumeBodies.Remove(id, out var entry)) return;
        _volumes.Remove(entry.Body);
        Physics.DestroyBody(entry.Body);
        entry.Hull?.Dispose();
    }

    /// <summary>
    ///     Gives <paramref name="obj" /> its collider. Throws when its mesh can't be read; the object then has none.
    /// </summary>
    public void AddObject(LevelObject obj)
    {
        if (_bodies.ContainsKey(obj.Id))
            throw new InvalidOperationException($"Object {obj.Id} already has a collider.");
        if (obj.Collider == ColliderMode.None) return;

        var asset = LoadAsset(obj.Mesh);
        var rotation = RotationOf(obj.Rotation);
        var userData = LandscapeColliders.UserData(ColliderKind.LevelObject);
        var moves = MoveObjects && !obj.Static;
        var body = Physics.CreateBody(moves ? BodyType.Dynamic : BodyType.Static, (Vector3d)obj.Position, rotation, userData);
        var options = new ShapeOptions { UserData = userData };
        try
        {
            var size = Abs((asset.BoundsMax - asset.BoundsMin) * 0.5f * obj.Scale);
            var center = (asset.BoundsMax + asset.BoundsMin) * 0.5f * obj.Scale;
            if (moves) AddMovingShape(body, obj, asset, Vector3.Zero, Quaternion.Identity, options);
            else switch (obj.Collider)
            {
                case ColliderMode.Box:
                    Physics.AddBox(body, size, center, options);
                    break;
                case ColliderMode.Convex:
                    Physics.AddHull(body, asset.Hull ?? throw new InvalidDataException($"{obj.Mesh} has no convex hull."),
                        obj.Scale, options);
                    break;
                case ColliderMode.TriMesh:
                    Physics.AddMesh(body, asset.Mesh ?? throw new InvalidDataException($"{obj.Mesh} has no triangles."),
                        obj.Scale, options);
                    break;
            }
        }
        catch
        {
            Physics.DestroyBody(body);
            throw;
        }

        _bodies[obj.Id] = new ObjectEntry(body, obj.Collider, obj.Mesh, obj.Scale, moves);
        _objects[body] = obj.Id;
        if (!moves) return;
        var at = (Vector3d)obj.Position;
        var (min, max) = (Vector3.ComponentMin(asset.BoundsMin * obj.Scale, asset.BoundsMax * obj.Scale),
            Vector3.ComponentMax(asset.BoundsMin * obj.Scale, asset.BoundsMax * obj.Scale));
        var moving = new MovingObject(obj.Id, body)
        {
            From = at, To = at, FromRotation = rotation, ToRotation = rotation,
            OwnMin = min, OwnMax = max, Min = min, Max = max
        };
        _moving.Add(moving);
        Weigh(moving);
    }

    /// <summary>The object <paramref name="id" /> when physics moves it by itself, else null.</summary>
    internal MovingObject? FindMoving(Guid id)
    {
        if (!_bodies.TryGetValue(id, out var entry) || !entry.Moves) return null;
        foreach (var moving in _moving)
            if (moving.Id == id)
                return moving;
        return null;
    }

    /// <summary>
    ///     Makes <paramref name="child" />'s collider part of <paramref name="moving" />'s body, placed as it is against
    ///     <paramref name="owner" />, the moving object. Call <see cref="WeighMovingObjects" /> after the last one.
    /// </summary>
    internal void Attach(MovingObject moving, LevelObject owner, LevelObject child)
    {
        RemoveObject(child.Id);
        if (child.Collider == ColliderMode.None) return;
        var asset = LoadAsset(child.Mesh);
        var (position, rotation) = AttachShape(moving.Body, owner, child, CollisionLayers.Default);
        for (var corner = 0; corner < 8; corner++)
        {
            var local = new Vector3(
                (corner & 1) == 0 ? asset.BoundsMin.X : asset.BoundsMax.X,
                (corner & 2) == 0 ? asset.BoundsMin.Y : asset.BoundsMax.Y,
                (corner & 4) == 0 ? asset.BoundsMin.Z : asset.BoundsMax.Z) * child.Scale;
            var at = position + Vector3.Transform(local, rotation);
            moving.Min = Vector3.ComponentMin(moving.Min, at);
            moving.Max = Vector3.ComponentMax(moving.Max, at);
        }
    }

    private (Vector3 Position, Quaternion Rotation) AttachShape(BodyId body, LevelObject owner, LevelObject child, ulong category)
    {
        var inverse = Quaternion.Invert(RotationOf(owner.Rotation));
        var rotation = inverse * RotationOf(child.Rotation);
        var position = Vector3.Transform(child.Position - owner.Position, inverse);
        var options = new ShapeOptions { UserData = LandscapeColliders.UserData(ColliderKind.LevelObject), Category = category };
        _attached[child.Id] = AddMovingShape(body, child, LoadAsset(child.Mesh), position, rotation, options);
        return (position, rotation);
    }

    /// <summary>Takes every attached object off the body it's on. They have no collider until they get one again.</summary>
    internal void DetachAll()
    {
        foreach (var (id, shape) in _attached)
        {
            if (Physics.IsValid(shape))
            {
                if (_objects.TryGetValue(Physics.GetBody(shape), out var owner) && _bodies[owner].Driven) continue;
                Physics.DestroyShape(shape);
            }
            _attached.Remove(id);
        }
        foreach (var moving in _moving) (moving.Min, moving.Max) = (moving.OwnMin, moving.OwnMax);
    }

    /// <summary>Gives the moving objects the weight and buoyancy of the shapes they have now.</summary>
    internal void WeighMovingObjects()
    {
        foreach (var moving in _moving) Weigh(moving);
    }

    private void Weigh(MovingObject moving)
    {
        var mass = Physics.LimitMass(moving.Body, MaxMovingMass);
        Buoyancy.Register(moving.Body, new BuoyancyBodyConfig((moving.Max - moving.Min) * 0.5f,
            VolumeOverride: mass / MovingDensity, Center: (moving.Max + moving.Min) * 0.5f));
    }

    // Triangle meshes only collide on static bodies, so a moving one uses its convex hull, or its box when it has none.
    private ShapeId AddMovingShape(BodyId body, LevelObject obj, CollisionAsset asset, Vector3 position, Quaternion rotation,
        ShapeOptions options)
    {
        options = options with { Density = MovingDensity };
        if (obj.Collider != ColliderMode.Box && asset.Hull is { } hull)
            return Physics.AddHull(body, hull, obj.Scale, position, rotation, options);
        var size = Abs((asset.BoundsMax - asset.BoundsMin) * 0.5f * obj.Scale);
        var center = (asset.BoundsMax + asset.BoundsMin) * 0.5f * obj.Scale;
        return Physics.AddBox(body, Vector3.ComponentMax(size, new Vector3(0.01f)),
            position + Vector3.Transform(center, rotation), rotation, options);
    }

    /// <summary>
    ///     Updates the collider of <paramref name="obj" />, moving it in-place with <see cref="PhysicsWorld.SetTransform" />
    ///     when only position or rotation changed and rebuilding only when collider mode, mesh or scale changed.
    /// </summary>
    public void UpdateObject(LevelObject obj)
    {
        if (_bodies.TryGetValue(obj.Id, out var existing)
            && existing.Mode == obj.Collider
            && string.Equals(existing.Mesh, obj.Mesh, StringComparison.Ordinal)
            && existing.Scale == obj.Scale
            && !existing.Moves && !existing.Driven && (obj.Static || !MoveObjects))
        {
            Physics.SetTransform(existing.Body, (Vector3d)obj.Position, RotationOf(obj.Rotation));
            return;
        }
        RemoveObject(obj.Id);
        AddObject(obj);
    }

    public void RemoveObject(Guid id)
    {
        if (_attached.Remove(id, out var shape) && Physics.IsValid(shape)) Physics.DestroyShape(shape);
        if (!_bodies.Remove(id, out var entry)) return;
        _objects.Remove(entry.Body);
        if (entry.Driven) _driven.RemoveAll(driven => driven.Id == id);
        if (entry.Moves)
        {
            Buoyancy.Unregister(entry.Body);
            for (var i = _moving.Count - 1; i >= 0; i--)
                if (_moving[i].Id == id)
                    _moving.RemoveAt(i);
        }
        Physics.DestroyBody(entry.Body);
    }

    /// <summary>Removes every object's collider and frees their meshes, and drops the ground and trees.</summary>
    public void Clear()
    {
        foreach (var entry in _bodies.Values)
        {
            if (entry.Moves) Buoyancy.Unregister(entry.Body);
            Physics.DestroyBody(entry.Body);
        }
        _bodies.Clear();
        _moving.Clear();
        _driven.Clear();
        _attached.Clear();
        _objects.Clear();
        foreach (var entry in _volumeBodies.Values)
        {
            Physics.DestroyBody(entry.Body);
            entry.Hull?.Dispose();
        }
        _volumeBodies.Clear();
        _volumes.Clear();
        foreach (var road in _roads.Values) DestroyRoad(road);
        _roads.Clear();
        ClearBuildings();
        _triggerEvents.Clear();
        foreach (var asset in _assets.Values) asset.Dispose();
        _assets.Clear();
        Landscape.Clear();
    }

    private static Quaternion RotationOf(Vector3 eulerDegrees) => Pose.RotationOf(eulerDegrees);

    public void Dispose()
    {
        Clear();
        Physics.Dispose();
    }

    private CollisionAsset LoadAsset(string meshPath)
    {
        var key = _assetCacheKey(meshPath);
        if (_assets.TryGetValue(key, out var cached)) return cached;
        var asset = new CollisionAsset(() =>
        {
            using var stream = _openAsset(meshPath);
            return CookedMesh.Read(stream);
        });
        _assets[key] = asset;
        return asset;
    }

    private static Vector3 Abs(Vector3 v) => new(MathF.Abs(v.X), MathF.Abs(v.Y), MathF.Abs(v.Z));

    /// <summary>A cooked mesh's collision shapes, before an object's scale. The hull and mesh are made on first use.</summary>
    internal sealed class CollisionAsset : IDisposable
    {
        private readonly Func<CookedMesh> _read;

        // Most objects need one shape right after this is made, or none, so the mesh may go and be read again.
        private readonly WeakReference<CookedMesh> _source;
        private PhysicsHull? _hull;
        private PhysicsMesh? _mesh;
        private bool _hullBuilt, _meshBuilt;

        public CollisionAsset(Func<CookedMesh> read)
        {
            _read = read;
            var mesh = read();
            _source = new WeakReference<CookedMesh>(mesh);
            (BoundsMin, BoundsMax) = (mesh.BoundsMin, mesh.BoundsMax);
        }

        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }

        private CookedMesh Source()
        {
            if (_source.TryGetTarget(out var mesh)) return mesh;
            _source.SetTarget(mesh = _read());
            return mesh;
        }

        public PhysicsHull? Hull
        {
            get
            {
                if (_hullBuilt) return _hull;
                _hullBuilt = true;
                return _hull = HullOf(Source());
            }
        }

        public PhysicsMesh? Mesh
        {
            get
            {
                if (_meshBuilt) return _mesh;
                _meshBuilt = true;
                return _mesh = MeshOf(Source());
            }
        }

        public static PhysicsHull? HullOf(CookedMesh source) =>
            PhysicsHull.Create(source.ColliderHullVertices.Length > 0 ? source.ColliderHullVertices : Vertices(source));

        public static PhysicsMesh? MeshOf(CookedMesh source)
        {
            if (source.ColliderVertices.Length == 0 || source.ColliderIndices.Length < 3)
                return PhysicsMesh.Create(Vertices(source), Triangles(source));
            var idx = new int[source.ColliderIndices.Length];
            for (var i = 0; i < idx.Length; i++) idx[i] = (int)source.ColliderIndices[i];
            return PhysicsMesh.Create(source.ColliderVertices, idx);
        }

        public void Dispose()
        {
            _hull?.Dispose();
            _mesh?.Dispose();
        }

        internal static Vector3[] Vertices(CookedMesh source)
        {
            var vertices = new Vector3[source.VertexCount];
            for (var i = 0; i < vertices.Length; i++) vertices[i] = source.DequantizePosition(i);
            return vertices;
        }

        // The finest level of detail's triangles, every submesh's.
        internal static int[] Triangles(CookedMesh source)
        {
            var (first, count) = source.Lods.Length > 0
                ? ((int)source.Lods[0].SubmeshOffset, (int)source.Lods[0].SubmeshCount)
                : (0, source.Submeshes.Length);
            var indices = new List<int>();
            for (var s = first; s < first + count; s++)
            {
                var submesh = source.Submeshes[s];
                for (var i = 0; i < submesh.IndexCount; i++) indices.Add((int)source.Indices[submesh.IndexOffset + i]);
            }
            return indices.ToArray();
        }
    }
}
