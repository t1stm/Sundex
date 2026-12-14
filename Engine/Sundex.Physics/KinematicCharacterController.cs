using OpenTK.Mathematics;

namespace Sundex.Physics;

/// <summary>
///     A walking capsule for a player or NPC: it slides along walls, climbs steps up to <see cref="StepHeight" />,
///     follows the ground down slopes, slides off ground steeper than <see cref="SlopeLimit" />, jumps and crouches.
///     By default it moves by queries alone so it has no body; call <see cref="EnableSensorVisitor" /> to attach a
///     kinematic sensor-only capsule so trigger volumes emit enter/exit events as the character walks through them.
///     <see cref="Position" /> is where its feet are. Y is up.
/// </summary>
public sealed unsafe class KinematicCharacterController(PhysicsWorld world, Vector3d position) : IDisposable
{
    // How far below the feet a falling character may be from the ground and still land on it.
    private const float LandTolerance = 0.02f;

    private bool _wantsCrouch;
    private Vector3 _steepNormal;
    private bool _onSteep;
    private BodyId _sensorBody;
    private ShapeId _sensorShape;

    public PhysicsWorld World { get; } = world;

    /// <summary>Where the feet are.</summary>
    public Vector3d Position { get; private set; } = position;

    /// <summary>Metres per second, after the last <see cref="Move" />.</summary>
    public Vector3 Velocity { get; private set; }

    public float Radius { get; set; } = 0.3f;
    public float StandingHeight { get; set; } = 1.8f;
    public float CrouchingHeight { get; set; } = 1.1f;

    /// <summary>The tallest ledge the character walks up without jumping. The capsule floats this high above its feet.</summary>
    public float StepHeight { get; set; } = 0.35f;

    /// <summary>How far the ground may drop under a walking character before it falls instead of following it.</summary>
    public float StepDown { get; set; } = 0.4f;

    /// <summary>The steepest ground, in degrees, the character stands on.</summary>
    public float SlopeLimit { get; set; } = 50f;

    public float Gravity { get; set; } = 20f;
    public float JumpSpeed { get; set; } = 6.5f;

    /// <summary>Categories the character runs into.</summary>
    public ulong Mask { get; set; } = CollisionLayers.Solid;

    public bool Grounded { get; private set; }
    public bool Crouching { get; private set; }

    /// <summary>The capsule's height now, standing or crouching.</summary>
    public float Height => Crouching ? CrouchingHeight : StandingHeight;

    /// <summary>The ground under the feet after the last <see cref="Move" />, when <see cref="Grounded" />.</summary>
    public RayHit Ground { get; private set; }

    /// <summary>How fast the character was falling when it landed in the last <see cref="Move" />, else 0.</summary>
    public float LandingSpeed { get; private set; }

    /// <summary>The kinematic body used for sensor overlap events when <see cref="EnableSensorVisitor" /> is active.</summary>
    public BodyId SensorBody => _sensorBody;

    /// <summary>The capsule shape on <see cref="SensorBody" /> reported as <see cref="SensorEvent.Visitor" />.</summary>
    public ShapeId SensorShape => _sensorShape;

    /// <summary>
    ///     Creates a kinematic capsule body filtered exclusively to <see cref="CollisionLayers.Sensor" /> so Box3D
    ///     trigger sensors report enter/exit events as this character moves without colliding with solid geometry.
    /// </summary>
    public void EnableSensorVisitor(ulong userData = 0)
    {
        DisableSensorVisitor();
        _sensorBody = World.CreateBody(BodyType.Kinematic, Position, Quaternion.Identity, userData);
        var p1 = new Vector3(0f, Radius, 0f);
        var p2 = new Vector3(0f, MathF.Max(Radius, StandingHeight - Radius), 0f);
        _sensorShape = World.AddCapsule(_sensorBody, p1, p2, Radius, new ShapeOptions
        {
            Category = CollisionLayers.Character,
            Mask = CollisionLayers.Sensor,
            UserData = userData,
            SensorEvents = true
        });
    }

    /// <summary>Destroys the kinematic sensor visitor body created by <see cref="EnableSensorVisitor" />, if any.</summary>
    public void DisableSensorVisitor()
    {
        if (!_sensorBody.IsNull)
        {
            World.DestroyBody(_sensorBody);
            _sensorBody = default;
            _sensorShape = default;
        }
    }

    public void Dispose() => DisableSensorVisitor();

    /// <summary>Starts a jump when standing on the ground. Returns whether it did.</summary>
    public bool Jump()
    {
        if (!Grounded) return false;
        Velocity = Velocity with { Y = JumpSpeed };
        Grounded = false;
        return true;
    }

    /// <summary>Crouches, or stands up again as soon as there's room above.</summary>
    public void SetCrouch(bool crouch) => _wantsCrouch = crouch;

    /// <summary>Puts the feet at <paramref name="position" />, at rest and in the air.</summary>
    public void Teleport(Vector3d position)
    {
        Position = position;
        Velocity = Vector3.Zero;
        Grounded = false;
        _onSteep = false;
        SyncSensorVisitor();
    }

    /// <summary>
    ///     Advances the character by <paramref name="dt" /> seconds, walking at <paramref name="walkVelocity" /> (its Y is
    ///     ignored) and falling under <see cref="Gravity" /> when off the ground.
    /// </summary>
    public void Move(Vector3 walkVelocity, float dt)
    {
        UpdateCrouch();
        LandingSpeed = 0f;

        var v = new Vector3(walkVelocity.X, Velocity.Y, walkVelocity.Z);
        if (Grounded) v.Y = MathF.Max(v.Y, 0f);
        else v.Y -= Gravity * dt;

        if (_onSteep)
        {
            // Steep ground: no walking up into it, and gravity slides the character down along it.
            var away = new Vector3(_steepNormal.X, 0f, _steepNormal.Z);
            if (away.LengthSquared > 1e-8f)
            {
                away.Normalize();
                var into = v.X * away.X + v.Z * away.Z;
                if (into < 0f) v -= into * away;
            }
            var push = Vector3.Dot(v, _steepNormal);
            if (push < 0f) v -= push * _steepNormal;
        }

        var capsule = MakeCapsule(Height);
        var minGroundY = MathF.Cos(MathHelper.DegreesToRadians(SlopeLimit));
        var p = Position;
        Native.MoverMove(World.Id, &p, &v, v * dt, &capsule, minGroundY, CollisionLayers.Character, Mask);

        var wasGrounded = Grounded;
        Grounded = false;
        _onSteep = false;
        if (v.Y <= 0f && Probe(p, out var ground))
        {
            var gap = (float)(p.Y - ground.Point.Y);
            var reach = wasGrounded ? StepDown : LandTolerance;
            if (gap <= reach && gap >= -StepHeight - LandTolerance)
            {
                // Snap the feet onto the ground through the mover, so a low ceiling still stops a step up.
                var snapVelocity = Vector3.Zero;
                Native.MoverMove(World.Id, &p, &snapVelocity, new Vector3(0f, -gap, 0f), &capsule, minGroundY,
                    CollisionLayers.Character, Mask);
                if (ground.Normal.Y >= minGroundY)
                {
                    if (!wasGrounded) LandingSpeed = -v.Y;
                    Grounded = true;
                    Ground = ground;
                    v.Y = 0f;
                }
                else
                {
                    _onSteep = true;
                    _steepNormal = ground.Normal;
                }
            }
        }

        Position = p;
        Velocity = v;
        SyncSensorVisitor();
    }

    private void SyncSensorVisitor()
    {
        if (!_sensorBody.IsNull)
            World.SetTransform(_sensorBody, Position, Quaternion.Identity);
    }

    private void UpdateCrouch()
    {
        if (_wantsCrouch == Crouching) return;
        if (_wantsCrouch)
        {
            Crouching = true;
            return;
        }

        // Stand only when the standing capsule fits.
        var crouched = MakeCapsule(CrouchingHeight);
        var rise = StandingHeight - CrouchingHeight;
        if (Native.MoverCast(World.Id, Position, &crouched, new Vector3(0f, rise, 0f), CollisionLayers.Character, Mask)
            >= 1f)
            Crouching = false;
    }

    // Casts a center ray first for exact ground normal/material; if the center overhangs a ledge, falls back to
    // four perimeter rays inside the capsule footprint so the character stays grounded while supported by an edge.
    private bool Probe(Vector3d feet, out RayHit hit)
    {
        var topY = StepHeight + Radius;
        var length = topY + StepDown;
        var down = new Vector3(0f, -length, 0f);
        var centerOrigin = feet + new Vector3d(0.0, topY, 0.0);
        if (World.CastRay(centerOrigin, down, out hit, Mask))
            return true;

        var minGroundNormalY = MathF.Cos(MathHelper.DegreesToRadians(SlopeLimit));
        var offset = Radius * 0.72;
        ReadOnlySpan<(double X, double Z)> offsets = [(offset, 0.0), (-offset, 0.0), (0.0, offset), (0.0, -offset)];
        var found = false;
        var bestY = double.NegativeInfinity;
        var bestHit = default(RayHit);
        foreach (var (ox, oz) in offsets)
        {
            var origin = feet + new Vector3d(ox, topY, oz);
            if (!World.CastRay(origin, down, out var cand, Mask)) continue;
            if (cand.Normal.Y < minGroundNormalY) continue;
            if (!found || cand.Point.Y > bestY)
            {
                found = true;
                bestY = cand.Point.Y;
                bestHit = cand;
            }
        }
        hit = bestHit;
        return found;
    }

    // The capsule floats StepHeight above the feet, so ledges lower than that pass under it and the probe climbs them.
    private Native.Capsule MakeCapsule(float height)
    {
        var bottom = StepHeight + Radius;
        var top = MathF.Max(bottom, height - Radius);
        return new Native.Capsule(new Vector3(0f, bottom, 0f), new Vector3(0f, top, 0f), Radius);
    }
}
