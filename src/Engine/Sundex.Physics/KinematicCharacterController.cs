using OpenTK.Mathematics;

namespace Sundex.Physics;

/// <summary>
///     A walking capsule for a player or NPC: it slides along walls, climbs steps up to <see cref="StepHeight" />,
///     follows the ground down slopes, slides off ground steeper than <see cref="SlopeLimit" />, jumps and crouches.
///     By default it moves by queries alone so it has no body; call <see cref="EnableSensorVisitor" /> to attach a
///     kinematic sensor-only capsule so trigger volumes emit enter/exit events as the character walks through them, and
///     <see cref="EnableBody" /> to give it weight and let dynamic bodies land on it and shove it.
///     <see cref="Position" /> is where its feet are. Y is up.
/// </summary>
public sealed unsafe class KinematicCharacterController(PhysicsWorld world, Vector3d position) : IDisposable
{
    // How far below the feet a falling character may be from the ground and still land on it.
    private const float LandTolerance = 0.02f;

    // The head stands this much taller than the capsule that moves, so what rests on it stays clear of that one, and
    // it's this much thinner, so what comes from the side shoves the capsule before it's stopped by the head.
    private const float HeadClearance = 0.02f;
    private const float HeadWidth = 0.6f;

    // How fast, in m/s², the ground and the water stop a shoved character.
    private const float ShoveGroundDrag = 8f;
    private const float ShoveWaterDrag = 4f;

    // Bodies move in steps this long, however often the character does.
    private const float PhysicsStep = 1f / 60f;

    private bool _wantsCrouch;
    private Vector3 _steepNormal;
    private bool _onSteep;
    private BodyId _sensorBody;
    private ShapeId _sensorShape;
    private BodyId _solidBody;
    private ShapeId _solidShape;
    private float _solidHeight;
    private Vector3d _solidPosition;
    private ulong _solidUserData;
    private float _mass;

    public PhysicsWorld World { get; } = world;

    /// <summary>Where the feet are.</summary>
    public Vector3d Position { get; private set; } = position;

    /// <summary>Metres per second, after the last <see cref="Move" />.</summary>
    public Vector3 Velocity { get; private set; }

    /// <summary>
    ///     The level part of <see cref="Velocity" /> that comes from the moving body the character stands on. It keeps it
    ///     after jumping off, until it lands.
    /// </summary>
    public Vector3 GroundVelocity { get; private set; }

    /// <summary>The part of <see cref="Velocity" /> that bodies running into the character gave it. It fades on the ground.</summary>
    public Vector3 ShoveVelocity { get; private set; }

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

    /// <summary>
    ///     How hard, in newtons, the character pushes dynamic bodies it walks into. It never pushes them faster than it
    ///     walks, a body whose friction is stronger stays put, and the one it stands on gets no push. 0 pushes nothing.
    /// </summary>
    public float PushForce { get; set; }

    /// <summary>Categories the character runs into.</summary>
    public ulong Mask { get; set; } = CollisionLayers.Solid;

    public bool Grounded { get; private set; }
    public bool Crouching { get; private set; }

    /// <summary>
    ///     Optional hydrology lookup returning whether world (x, z) is inside a water body, its surface Y, and XZ flow
    ///     velocity (m/s). Enables smooth wading slowdown, fall-damage suppression, and buoyant 3D swimming.
    /// </summary>
    public Func<double, double, (bool InWater, float SurfaceY, Vector2 Flow)>? WaterQuery { get; set; }

    /// <summary>Minimum water depth (metres) above feet before wading slows walk speed and suppresses fall damage.</summary>
    public float WadeDepthMin { get; set; } = 0.1f;

    /// <summary>Water depth (metres) above feet at which the character transitions from wading to buoyant 3D swimming.</summary>
    public float SwimDepthThreshold { get; set; } = 1.1f;

    /// <summary>Horizontal speed multiplier while swimming.</summary>
    public float SwimSpeedMultiplier { get; set; } = 0.65f;

    /// <summary>Vertical ascend/dive speed (m/s) while swimming.</summary>
    public float SwimVerticalSpeed { get; set; } = 3.2f;

    /// <summary>Fraction of river/water current velocity carried onto a swimming character.</summary>
    public float WaterCurrentFactor { get; set; } = 0.85f;

    /// <summary>True when the character is standing/walking in shallow water (<see cref="WadeDepthMin" /> .. <see cref="SwimDepthThreshold" />).</summary>
    public bool IsWading { get; private set; }

    /// <summary>True when the character is submerged deep enough (<see cref="SwimDepthThreshold" />) to swim.</summary>
    public bool IsSwimming { get; private set; }

    /// <summary>Water surface height minus feet Y when in water, else 0.</summary>
    public float WaterDepth { get; private set; }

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

    /// <summary>
    ///     Gives the character a body of <paramref name="mass" /> kilograms. Dynamic bodies land on its head and shove it
    ///     when they run into it, and it weighs on the one it stands on. Characters don't collide with each other's.
    /// </summary>
    public void EnableBody(float mass = 80f, ulong userData = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mass);
        DisableBody();
        _mass = mass;
        _solidUserData = userData;
        _solidPosition = Position;
        _solidBody = World.CreateBody(BodyType.Kinematic, Position, Quaternion.Identity, userData);
        ShapeBody();
    }

    /// <summary>Destroys the body <see cref="EnableBody" /> created, if any.</summary>
    public void DisableBody()
    {
        if (_solidBody.IsNull) return;
        World.WakeTouching(_solidBody);
        World.DestroyBody(_solidBody);
        _solidBody = default;
        _solidShape = default;
        _mass = 0f;
        ShoveVelocity = Vector3.Zero;
    }

    public void Dispose()
    {
        DisableSensorVisitor();
        DisableBody();
    }

    /// <summary>Starts a jump when standing on the ground (or bobbing near the water surface). Returns whether it did.</summary>
    public bool Jump()
    {
        if (!Grounded && !IsSwimming) return false;
        Velocity = Velocity with { Y = IsSwimming ? JumpSpeed * 0.72f : JumpSpeed };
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
        GroundVelocity = Vector3.Zero;
        ShoveVelocity = Vector3.Zero;
        Grounded = false;
        IsWading = false;
        IsSwimming = false;
        WaterDepth = 0f;
        _onSteep = false;
        SyncBodies();
    }

    /// <summary>
    ///     Moves the character out of the bodies on <see cref="CollisionLayers.Moving" /> that are in it, sideways and along
    ///     everything else. Returns false and leaves it where it is when there's no room to get out of their way.
    /// </summary>
    public bool StepAside()
    {
        const int attempts = 4;
        const float touching = 0.005f;
        var capsule = MakeCapsule(Height);
        var feet = Position;
        for (var i = 0; i < attempts; i++)
        {
            var clear = feet;
            Slide(&clear, Vector3.Zero, &capsule, CollisionLayers.Moving);
            var way = (Vector3)(clear - feet);
            if (way.LengthSquared < touching * touching)
            {
                if (i == 0) return true;
                Position = feet;
                SyncBodies();
                return true;
            }
            if (MathF.Abs(way.Y) > way.Xz.Length) return false; // It comes from above or below.
            Slide(&feet, way with { Y = 0f }, &capsule, Mask & ~CollisionLayers.Moving);
        }
        return false;
    }

    private void Slide(Vector3d* feet, Vector3 way, Native.Capsule* capsule, ulong mask)
    {
        var velocity = Vector3.Zero;
        Native.MoverMove(World.Id, feet, &velocity, way, capsule, MathF.Cos(MathHelper.DegreesToRadians(SlopeLimit)), 0f, 0,
            CollisionLayers.Character, mask);
    }

    /// <summary>
    ///     Advances the character by <paramref name="dt" /> seconds, walking at <paramref name="walkVelocity" /> (its Y is
    ///     used as vertical swim velocity only while swimming, or pass <paramref name="swimVerticalInput" /> in [-1, 1])
    ///     and falling under <see cref="Gravity" /> when off the ground.
    /// </summary>
    public void Move(Vector3 walkVelocity, float dt) => Move(walkVelocity, dt, 0f);

    /// <summary>
    ///     Advances the character by <paramref name="dt" /> seconds with explicit vertical swim input
    ///     (<c>+1</c> = ascend/tread water, <c>-1</c> = dive).
    /// </summary>
    public void Move(Vector3 walkVelocity, float dt, float swimVerticalInput)
    {
        UpdateCrouch();
        LandingSpeed = 0f;

        var inWater = false;
        var waterSurfaceY = 0f;
        var waterFlow = Vector2.Zero;
        var depth = 0f;
        if (WaterQuery is { } query)
        {
            (inWater, waterSurfaceY, waterFlow) = query(Position.X, Position.Z);
            if (inWater)
                depth = MathF.Max(0f, waterSurfaceY - (float)Position.Y);
        }

        WaterDepth = depth;
        var standingOn = Grounded && World.IsValid(Ground.Shape) ? Ground.Shape : default;
        if (Grounded)
            GroundVelocity = standingOn.IsNull
                ? Vector3.Zero
                : World.GetVelocityAt(World.GetBody(standingOn), Position) with { Y = 0f };
        var capsule = MakeCapsule(Height);
        var minGroundY = MathF.Cos(MathHelper.DegreesToRadians(SlopeLimit));
        if (_mass > 0f) TakeShoves(&capsule, minGroundY, standingOn, dt);

        if (inWater && depth >= SwimDepthThreshold)
        {
            IsSwimming = true;
            IsWading = false;
            Grounded = false;
            GroundVelocity = Vector3.Zero;
            _onSteep = false;

            var horiz = new Vector2(walkVelocity.X, walkVelocity.Z) * SwimSpeedMultiplier + waterFlow * WaterCurrentFactor;
            var vertInput = MathF.Abs(swimVerticalInput) > 1e-3f
                ? Math.Clamp(swimVerticalInput, -1f, 1f) * SwimVerticalSpeed
                : walkVelocity.Y;

            // Gentle natural buoyancy toward treading depth when no explicit ascend/dive input is held.
            var targetFeetY = waterSurfaceY - SwimDepthThreshold;
            float vy;
            if (MathF.Abs(vertInput) > 1e-3f)
            {
                vy = float.Lerp(Velocity.Y, vertInput, Math.Clamp(dt * 8f, 0f, 1f));
            }
            else if (Velocity.Y > 0.5f)
            {
                vy = MathF.Max(0f, Velocity.Y - Gravity * 0.65f * dt);
            }
            else
            {
                var buoyErr = targetFeetY - (float)Position.Y;
                var tread = Math.Clamp(buoyErr * 1.4f, -0.9f, 1.2f);
                vy = float.Lerp(Velocity.Y, tread, Math.Clamp(dt * 5f, 0f, 1f));
            }

            // Don't float straight out of the water surface unless actively jumping upward.
            if (Position.Y + vy * dt > targetFeetY + 0.12f && vy > 0f && Velocity.Y <= SwimVerticalSpeed + 0.25f)
                vy = MathF.Max(0f, (targetFeetY + 0.12f - (float)Position.Y) / MathF.Max(dt, 1e-4f));

            var vSwim = new Vector3(horiz.X, vy, horiz.Y) + ShoveVelocity;
            var pSwim = Position;
            Native.MoverMove(World.Id, &pSwim, &vSwim, vSwim * dt, &capsule, minGroundY, PushForce * dt,
                standingOn.Value, CollisionLayers.Character, Mask);
            Position = pSwim;
            Velocity = vSwim;
            StopShoveAgainstWalls();
            if (WaterQuery is { } qAfter)
            {
                var (stillIn, surfAfter, _) = qAfter(Position.X, Position.Z);
                WaterDepth = stillIn ? MathF.Max(0f, surfAfter - (float)Position.Y) : 0f;
            }
            SyncBodies();
            return;
        }

        IsSwimming = false;
        var wading = inWater && depth > WadeDepthMin;
        IsWading = wading;

        var wadeFrac = wading
            ? Math.Clamp((depth - WadeDepthMin) / MathF.Max(SwimDepthThreshold - WadeDepthMin, 0.1f), 0f, 1f)
            : 0f;
        var speedScale = wading ? float.Lerp(1.0f, 0.55f, wadeFrac) : 1.0f;
        var flowPush = wading ? waterFlow * (0.45f * wadeFrac) : Vector2.Zero;

        var v = new Vector3(
            walkVelocity.X * speedScale + flowPush.X + GroundVelocity.X + ShoveVelocity.X,
            Velocity.Y,
            walkVelocity.Z * speedScale + flowPush.Y + GroundVelocity.Z + ShoveVelocity.Z);
        if (Grounded) v.Y = MathF.Max(v.Y, 0f);
        else v.Y -= Gravity * (wading ? 0.55f : 1.0f) * dt;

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

        var p = Position;
        Native.MoverMove(World.Id, &p, &v, v * dt, &capsule, minGroundY, PushForce * dt, standingOn.Value,
            CollisionLayers.Character, Mask);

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
                    0f, 0, CollisionLayers.Character, Mask);
                if (ground.Normal.Y >= minGroundY)
                {
                    // Wading water cushions landings and suppresses fall damage.
                    if (!wasGrounded && !wading) LandingSpeed = -v.Y;
                    Grounded = true;
                    Ground = ground;
                    if (_mass > 0f) PressDown(p, wasGrounded ? 0f : -v.Y, dt);
                    v.Y = 0f;
                }
                else
                {
                    _onSteep = true;
                    _steepNormal = ground.Normal;
                    GroundVelocity = Vector3.Zero;
                }
            }
        }

        Position = p;
        Velocity = v;
        StopShoveAgainstWalls();
        if (WaterQuery is { } qPost)
        {
            var (postIn, postSurf, _) = qPost(Position.X, Position.Z);
            WaterDepth = postIn ? MathF.Max(0f, postSurf - (float)Position.Y) : 0f;
            IsWading = postIn && WaterDepth > WadeDepthMin && WaterDepth < SwimDepthThreshold;
            IsSwimming = postIn && WaterDepth >= SwimDepthThreshold;
        }
        SyncBodies();
    }

    private void TakeShoves(Native.Capsule* capsule, float minGroundY, ShapeId standingOn, float dt)
    {
        var speed = ShoveVelocity.Length;
        var drag = (Grounded ? ShoveGroundDrag : IsSwimming ? ShoveWaterDrag : 0f) * dt;
        ShoveVelocity = speed > drag ? ShoveVelocity * (1f - drag / speed) : Vector3.Zero;

        // Walking isn't part of it: the legs' strength against a body is PushForce.
        var velocity = GroundVelocity + ShoveVelocity;
        Native.MoverShove(World.Id, Position, &velocity, capsule, minGroundY, _mass, MathF.Max(dt, PhysicsStep),
            standingOn.Value, CollisionLayers.Character, Mask);
        ShoveVelocity = velocity - GroundVelocity;
    }

    // Keeps no more of the shove than the character went along with.
    private void StopShoveAgainstWalls()
    {
        var speed = ShoveVelocity.Length;
        if (speed < 1e-4f) return;
        var direction = ShoveVelocity / speed;
        ShoveVelocity = direction * Math.Clamp(Vector3.Dot(Velocity - GroundVelocity, direction), 0f, speed);
    }

    // The character's weight, and the thump when it lands, on the body under its feet.
    private void PressDown(Vector3d feet, float fallSpeed, float dt)
    {
        var body = World.GetBody(Ground.Shape);
        var mass = World.GetMass(body);
        if (mass <= 0f) return; // It doesn't move.
        var landing = MathF.Max(0f, fallSpeed + World.GetVelocityAt(body, feet).Y) * _mass * mass / (_mass + mass);
        World.ApplyImpulse(body, World.Gravity * (_mass * dt) - new Vector3(0f, landing, 0f), feet);
    }

    private void SyncBodies()
    {
        if (!_sensorBody.IsNull)
            World.SetTransform(_sensorBody, Position, Quaternion.Identity);
        if (_solidBody.IsNull || (_solidPosition == Position && _solidHeight == Height)) return;
        World.WakeTouching(_solidBody);
        World.SetTransform(_solidBody, Position, Quaternion.Identity);
        _solidPosition = Position;
        if (_solidHeight != Height) ShapeBody();
    }

    private void ShapeBody()
    {
        if (!_solidShape.IsNull) World.DestroyShape(_solidShape);
        _solidHeight = Height;
        var radius = Radius * HeadWidth;
        _solidShape = World.AddSphere(_solidBody, new Vector3(0f, Height + HeadClearance - radius, 0f), radius,
            new ShapeOptions
            {
                Category = CollisionLayers.Character,
                Mask = CollisionLayers.Solid & ~CollisionLayers.Character,
                UserData = _solidUserData
            });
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
        if (World.CastRay(centerOrigin, down, out hit, Mask, CollisionLayers.Character))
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
            if (!World.CastRay(origin, down, out var cand, Mask, CollisionLayers.Character)) continue;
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
