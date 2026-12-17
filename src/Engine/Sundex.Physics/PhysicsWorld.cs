using OpenTK.Mathematics;

namespace Sundex.Physics;

/// <summary>
///     A Box3D world: bodies, the shapes on them, and the queries that see them. Positions are doubles so worlds far
///     from the origin keep their precision. Use a world from one thread at a time; with more than one worker, Box3D
///     steps it on its own threads.
/// </summary>
public sealed unsafe class PhysicsWorld : IDisposable
{
    // Box3D keeps its worlds in one global table that creating and destroying a world search without a lock.
    private static readonly Lock WorldTable = new();

    private uint _id;

    /// <param name="gravity">Metres per second squared; Box3D has no up direction of its own.</param>
    /// <param name="workerCount">Threads a step runs on. One steps on the calling thread.</param>
    public PhysicsWorld(Vector3 gravity, int workerCount = 1)
    {
        lock (WorldTable) _id = Native.WorldCreate(gravity, workerCount);
        if (_id == 0) throw new InvalidOperationException("Box3D has no room for another world.");
        Gravity = gravity;
    }

    public Vector3 Gravity { get; }

    /// <summary>A world with Earth's gravity along -Y.</summary>
    public PhysicsWorld() : this(new Vector3(0f, -9.81f, 0f))
    {
    }

    internal uint Id => _id != 0 ? _id : throw new ObjectDisposedException(nameof(PhysicsWorld));

    public int AwakeBodyCount => Native.WorldAwakeBodyCount(Id);

    /// <summary>Bytes Box3D has allocated, across all worlds.</summary>
    public static long NativeByteCount => Native.ByteCount();

    /// <summary>Advances the world by <paramref name="dt" /> seconds. Box3D is tuned for a fixed 1/60 s step.</summary>
    public void Step(float dt, int subSteps = 4) => Native.WorldStep(Id, dt, subSteps);

    public BodyId CreateBody(BodyType type, Vector3d position, Quaternion rotation, ulong userData = 0) =>
        new(Native.BodyCreate(Id, (int)type, position, rotation, userData));

    public BodyId CreateBody(BodyType type, Vector3d position, ulong userData = 0) =>
        CreateBody(type, position, Quaternion.Identity, userData);

    /// <summary>Destroys the body and every shape on it.</summary>
    public void DestroyBody(BodyId body) => Native.BodyDestroy(body.Value);

    public void GetTransform(BodyId body, out Vector3d position, out Quaternion rotation)
    {
        Vector3d p;
        Quaternion q;
        Native.BodyGetTransform(body.Value, &p, &q);
        position = p;
        rotation = q;
    }

    public Vector3d GetPosition(BodyId body)
    {
        GetTransform(body, out var position, out _);
        return position;
    }

    public void SetTransform(BodyId body, Vector3d position, Quaternion rotation) =>
        Native.BodySetTransform(body.Value, position, rotation);

    public Vector3 GetLinearVelocity(BodyId body)
    {
        Vector3 v;
        Native.BodyGetVelocity(body.Value, &v);
        return v;
    }

    public void SetLinearVelocity(BodyId body, Vector3 velocity) => Native.BodySetVelocity(body.Value, velocity);

    public bool IsAwake(BodyId body) => Native.BodyIsAwake(body.Value) != 0;

    /// <summary>Applies a world-space force (Newtons) at world-space <paramref name="worldPoint" />.</summary>
    public void ApplyForce(BodyId body, Vector3 force, Vector3d worldPoint, bool wake = true) =>
        Native.BodyApplyForce(body.Value, force, worldPoint, wake ? 1 : 0);

    /// <summary>Applies a world-space linear impulse (N·s) at world-space <paramref name="worldPoint" />.</summary>
    public void ApplyImpulse(BodyId body, Vector3 impulse, Vector3d worldPoint, bool wake = true) =>
        Native.BodyApplyImpulse(body.Value, impulse, worldPoint, wake ? 1 : 0);

    public Vector3 GetAngularVelocity(BodyId body)
    {
        Vector3 v;
        Native.BodyGetAngularVelocity(body.Value, &v);
        return v;
    }

    public void SetAngularVelocity(BodyId body, Vector3 velocity) =>
        Native.BodySetAngularVelocity(body.Value, velocity);

    /// <summary>Returns the body's mass in kilograms (0 for static/kinematic bodies).</summary>
    public float GetMass(BodyId body) => Native.BodyGetMass(body.Value);

    /// <summary>
    ///     Scales the body's mass and inertia down to <paramref name="kilograms" /> when its shapes weigh more, until its
    ///     shapes next change. Returns its mass.
    /// </summary>
    public float LimitMass(BodyId body, float kilograms) => Native.BodyLimitMass(body.Value, kilograms);

    /// <summary>The velocity of the body's point now at <paramref name="worldPoint" />, spin included.</summary>
    public Vector3 GetVelocityAt(BodyId body, Vector3d worldPoint)
    {
        Vector3 v;
        Native.BodyPointVelocity(body.Value, worldPoint, &v);
        return v;
    }

    /// <summary>
    ///     Wakes the bodies touching <paramref name="body" />. Moving a body out from under a sleeping one with
    ///     <see cref="SetTransform" /> leaves that one asleep in the air.
    /// </summary>
    public void WakeTouching(BodyId body) => Native.BodyWakeTouching(body.Value);

    /// <summary>Sets linear and angular velocity damping (1/s) on <paramref name="body" />.</summary>
    public void SetDamping(BodyId body, float linearDamping, float angularDamping) =>
        Native.BodySetDamping(body.Value, linearDamping, angularDamping);

    public ShapeId AddSphere(BodyId body, Vector3 center, float radius, in ShapeOptions options)
    {
        var desc = options.ToNative();
        return Checked(Native.ShapeSphere(body.Value, &desc, center, radius));
    }

    /// <summary>A capsule around the segment from <paramref name="center1" /> to <paramref name="center2" />, in body space.</summary>
    public ShapeId AddCapsule(BodyId body, Vector3 center1, Vector3 center2, float radius, in ShapeOptions options)
    {
        var desc = options.ToNative();
        return Checked(Native.ShapeCapsule(body.Value, &desc, center1, center2, radius));
    }

    public ShapeId AddBox(BodyId body, Vector3 halfExtents, Vector3 center, in ShapeOptions options) =>
        AddBox(body, halfExtents, center, Quaternion.Identity, options);

    /// <summary>A box turned by <paramref name="rotation" /> about its centre, in body space.</summary>
    public ShapeId AddBox(BodyId body, Vector3 halfExtents, Vector3 center, Quaternion rotation, in ShapeOptions options)
    {
        var desc = options.ToNative();
        return Checked(Native.ShapeBox(body.Value, &desc, halfExtents, center, rotation));
    }

    /// <summary>The hull scaled by <paramref name="scale" />, which may differ per axis.</summary>
    public ShapeId AddHull(BodyId body, PhysicsHull hull, Vector3 scale, in ShapeOptions options) =>
        AddHull(body, hull, scale, Vector3.Zero, Quaternion.Identity, options);

    /// <summary>The hull scaled, then turned by <paramref name="rotation" />, then moved to <paramref name="position" /> in body space.</summary>
    public ShapeId AddHull(BodyId body, PhysicsHull hull, Vector3 scale, Vector3 position, Quaternion rotation,
        in ShapeOptions options)
    {
        var desc = options.ToNative();
        return Checked(Native.ShapeHull(body.Value, &desc, Live(hull.Handle), scale, position, rotation));
    }

    /// <summary>The mesh scaled by <paramref name="scale" />. It collides only on a static body.</summary>
    public ShapeId AddMesh(BodyId body, PhysicsMesh mesh, Vector3 scale, in ShapeOptions options)
    {
        var desc = options.ToNative();
        return Checked(Native.ShapeMesh(body.Value, &desc, Live(mesh.Handle), scale));
    }

    /// <summary>The height field, on a static body.</summary>
    public ShapeId AddHeightField(BodyId body, PhysicsHeightField field, in ShapeOptions options)
    {
        var desc = options.ToNative();
        return Checked(Native.ShapeHeightField(body.Value, &desc, Live(field.Handle)));
    }

    public void DestroyShape(ShapeId shape) => Native.ShapeDestroy(shape.Value);

    public bool IsValid(ShapeId shape) => Native.ShapeIsValid(shape.Value) != 0;

    public BodyId GetBody(ShapeId shape) => new(Native.ShapeBody(shape.Value));

    public ulong GetUserData(ShapeId shape) => Native.ShapeUserData(shape.Value);

    /// <summary>
    ///     The closest shape the ray from <paramref name="origin" /> along <paramref name="translation" /> hits, among those
    ///     whose category is in <paramref name="mask" />. Rays start outside shapes and pass through back faces of meshes
    ///     and height fields.
    /// </summary>
    public bool CastRay(Vector3d origin, Vector3 translation, out RayHit hit, ulong mask = CollisionLayers.Solid,
        ulong category = CollisionLayers.All)
    {
        RayHit h;
        var found = Native.CastRay(Id, origin, translation, category, mask, &h) != 0;
        hit = found ? h : default;
        return found;
    }

    /// <summary>
    ///     Copies the last step's sensor events into <paramref name="events" />, those that began first. Returns how many
    ///     there are in all, which may be more than fit.
    /// </summary>
    public int GetSensorEvents(Span<SensorEvent> events)
    {
        fixed (SensorEvent* e = events)
            return Native.WorldSensorEvents(Id, e, events.Length);
    }

    public void Dispose()
    {
        if (_id == 0) return;
        lock (WorldTable) Native.WorldDestroy(_id);
        _id = 0;
    }

    private static ShapeId Checked(ulong shape) =>
        shape != 0 ? new ShapeId(shape) : throw new InvalidOperationException("Box3D rejected the shape.");

    private static nint Live(nint handle) =>
        handle != 0 ? handle : throw new ObjectDisposedException("The geometry was disposed.");
}
