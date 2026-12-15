using OpenTK.Mathematics;

namespace Sundex.Physics.Tests;

public sealed class CharacterControllerTests
{
    private const float Dt = 1f / 60f;
    private static readonly ShapeOptions Solid = new();

    [Fact]
    public void Walk_OnFlatGround_StaysGroundedAtFloorHeight()
    {
        using var world = FlatWorld();
        var c = new KinematicCharacterController(world, new Vector3d(0, 0.5, 0));
        Run(c, Vector3.Zero, 30);
        Assert.True(c.Grounded);
        Assert.True(c.LandingSpeed == 0f);
        Run(c, new Vector3(4, 0, 0), 60);
        Assert.True(c.Grounded);
        Assert.Equal(0.0, c.Position.Y, 0.005);
        Assert.Equal(4.0, c.Position.X, 0.2);
    }

    [Fact]
    public void Walk_IntoWall_StopsAtTheWall()
    {
        using var world = FlatWorld();
        var wall = world.CreateBody(BodyType.Static, new Vector3d(3, 0, 0));
        world.AddBox(wall, new Vector3(0.5f, 2, 5), new Vector3(0, 2, 0), Solid);
        var c = new KinematicCharacterController(world, Vector3d.Zero);
        Run(c, new Vector3(6, 0, 0), 120);
        Assert.InRange(c.Position.X, 2.5 - c.Radius - 0.05, 2.5 - c.Radius + 0.01);
        Assert.Equal(0f, c.Velocity.X, 0.01f);
    }

    [Fact]
    public void Walk_IntoCrate_PushesItNoFasterThanTheWalk_AndOnlyWithPushForce()
    {
        (double X, float Speed) Push(float force, float density)
        {
            using var world = FlatWorld();
            var crate = world.CreateBody(BodyType.Dynamic, new Vector3d(2, 0.5, 0));
            world.AddBox(crate, new Vector3(0.5f), Vector3.Zero, Solid with { Density = density });
            var c = new KinematicCharacterController(world, Vector3d.Zero) { PushForce = force };
            var fastest = 0f;
            for (var i = 0; i < 180; i++)
            {
                c.Move(new Vector3(3, 0, 0), Dt);
                world.Step(Dt);
                fastest = MathF.Max(fastest, world.GetLinearVelocity(crate).X);
            }
            Assert.True(c.Position.X < world.GetPosition(crate).X - 0.5, "Walked into the crate.");
            return (world.GetPosition(crate).X, fastest);
        }

        var (pushed, speed) = Push(2500f, 200f);
        Assert.True(pushed > 5.0, $"The crate only got to {pushed}.");
        Assert.InRange(speed, 2f, 3.1f);
        Assert.Equal(2.0, Push(0f, 200f).X, 0.01);
        Assert.Equal(2.0, Push(2500f, 2000f).X, 0.01); // Its friction is stronger than the push.
    }

    [Fact]
    public void FallingCrate_LandsOnTheCharacter_AndFallsOnceItWalksAway()
    {
        using var world = FlatWorld();
        using var c = new KinematicCharacterController(world, Vector3d.Zero);
        c.EnableBody();
        var crate = world.CreateBody(BodyType.Dynamic, new Vector3d(0, 4, 0));
        world.AddBox(crate, new Vector3(1f, 0.25f, 1f), Vector3.Zero, Solid with { Density = 50f });
        void Step(Vector3 walk, int frames)
        {
            for (var i = 0; i < frames; i++)
            {
                world.Step(Dt);
                c.Move(walk, Dt);
            }
        }

        Step(Vector3.Zero, 400);
        Assert.Equal(c.StandingHeight + 0.25, world.GetPosition(crate).Y, 0.05);
        Assert.False(world.IsAwake(crate), "The crate should be at rest, so that walking away has to wake it.");
        Assert.True(c.Grounded);
        Assert.Equal(0.0, c.Position.Y, 0.01);

        Step(new Vector3(3, 0, 0), 180);
        Assert.Equal(0.25, world.GetPosition(crate).Y, 0.05);
        Assert.True(c.Position.X > 5.0, $"Stuck at {c.Position}.");
    }

    [Fact]
    public void StandingOnAMovingBody_CarriesTheCharacter_AlsoThroughAJump()
    {
        using var world = FlatWorld();
        var cart = world.CreateBody(BodyType.Kinematic, new Vector3d(0, 0.5, 0));
        world.AddBox(cart, new Vector3(3f, 0.5f, 3f), Vector3.Zero, Solid);
        world.SetLinearVelocity(cart, new Vector3(4f, 0f, 0f));
        var c = new KinematicCharacterController(world, new Vector3d(0, 1, 0));
        void Ride(Vector3 walk, int frames)
        {
            for (var i = 0; i < frames; i++)
            {
                world.Step(Dt);
                c.Move(walk, Dt);
            }
        }

        Ride(Vector3.Zero, 120);
        Assert.True(c.Grounded);
        var offset = c.Position.X - world.GetPosition(cart).X;
        Assert.Equal(0.0, offset, 0.2);
        Assert.True(c.Jump());
        Ride(Vector3.Zero, 20);
        Assert.False(c.Grounded);
        Ride(Vector3.Zero, 60);
        Assert.True(c.Grounded);
        Assert.Equal(offset, c.Position.X - world.GetPosition(cart).X, 0.1);

        // Walking adds to the ride, and the ground stops it.
        Ride(new Vector3(0, 0, 3), 30);
        Assert.Equal(1.5, c.Position.Z, 0.15);
        Assert.Equal(offset, c.Position.X - world.GetPosition(cart).X, 0.1);
        Ride(new Vector3(0, 0, 3), 90);
        Assert.Equal(0.0, c.Position.Y, 0.01);
        Assert.Equal(Vector3.Zero, c.GroundVelocity);
    }

    [Fact]
    public void PushingTheBodyItStandsOn_DoesNotDriveIt()
    {
        using var world = FlatWorld();
        var cart = world.CreateBody(BodyType.Dynamic, new Vector3d(0, 0.25, 0));
        world.AddBox(cart, new Vector3(2f, 0.2f, 2f), Vector3.Zero, Solid with { Density = 50f, Friction = 0.05f });
        world.AddBox(cart, new Vector3(0.1f, 1f, 2f), new Vector3(1.8f, 1.2f, 0f), Solid with { Density = 50f, Friction = 0.05f });
        var c = new KinematicCharacterController(world, new Vector3d(0, 0.45, 0)) { PushForce = 2500f };
        for (var i = 0; i < 240; i++)
        {
            world.Step(Dt);
            c.Move(new Vector3(3, 0, 0), Dt);
        }
        Assert.True(c.Grounded);
        Assert.Equal(0.0, world.GetPosition(cart).X, 0.05);
    }

    /// <summary>A crate slides into a character standing still, from 3 m away.</summary>
    private static (double Moved, float Fastest, float CrateSlowest, double Gap) Slide(float mass, float speed, double wallAt = 1000.0)
    {
        using var world = FlatWorld();
        var wall = world.CreateBody(BodyType.Static, new Vector3d(wallAt + 0.5, 2, 0));
        world.AddBox(wall, new Vector3(0.5f, 2f, 5f), Vector3.Zero, Solid);
        var crate = world.CreateBody(BodyType.Dynamic, new Vector3d(-4, 1, 0));
        world.AddBox(crate, new Vector3(1f), Vector3.Zero, Solid with { Density = mass / 8f, Friction = 0.001f });
        world.SetLinearVelocity(crate, new Vector3(speed, 0f, 0f));
        using var c = new KinematicCharacterController(world, Vector3d.Zero) { PushForce = 2500f };
        c.EnableBody();
        var (fastest, slowest) = (0f, speed);
        for (var i = 0; i < 120; i++)
        {
            world.Step(Dt);
            c.Move(Vector3.Zero, Dt);
            fastest = MathF.Max(fastest, c.Velocity.X);
            slowest = MathF.Min(slowest, world.GetLinearVelocity(crate).X);
        }
        Assert.Equal(0.0, c.Position.Y, 0.01);
        Assert.Equal(0.0, c.Position.Z, 0.1);
        return (c.Position.X, fastest, slowest, c.Position.X - world.GetPosition(crate).X - 1.0 - c.Radius);
    }

    [Fact]
    public void RunIntoByACrate_IsShovedAsMuchAsTheCrateWeighs()
    {
        // Half a tonne carries the character along, and pays for it with some of its speed.
        var heavy = Slide(500f, 4f);
        Assert.InRange(heavy.Fastest, 3f, 4f);
        Assert.True(heavy.Moved > 1.5, $"Only shoved {heavy.Moved} m.");
        Assert.InRange(heavy.CrateSlowest, 0.5f, 3.6f);
        Assert.True(heavy.Gap > -0.03, $"The crate is {-heavy.Gap} m inside the character.");

        // Five kilograms stop at its feet.
        var light = Slide(5f, 4f);
        Assert.True(light.Moved < 0.05, $"A light crate shoved it {light.Moved} m.");
        Assert.InRange(light.CrateSlowest, -0.1f, 0.3f);
        Assert.True(light.Gap > -0.03, $"The crate is {-light.Gap} m inside the character.");

        // A fast one doesn't stop dead against it, or get inside.
        var fast = Slide(500f, 13f);
        Assert.True(fast.CrateSlowest > 6f, $"The fast crate slowed down to {fast.CrateSlowest} m/s.");
        Assert.True(fast.Gap > -0.03, $"The fast crate is {-fast.Gap} m inside the character.");
    }

    [Fact]
    public void ShovedAgainstAWall_StopsTheCrate_AndStaysOutOfTheWall()
    {
        var squeezed = Slide(500f, 4f, 1.0);
        Assert.InRange(squeezed.Moved, 0.5, 0.71);
        Assert.InRange(squeezed.CrateSlowest, -0.1f, 0.1f);
        Assert.True(squeezed.Gap > -0.05, $"The crate is {-squeezed.Gap} m inside the character.");
    }

    [Fact]
    public void Weight_TipsAPlank_OnlyWithABody()
    {
        double Tip(bool body)
        {
            using var world = FlatWorld();
            var trestle = world.CreateBody(BodyType.Static, new Vector3d(0, 0.5, 0));
            world.AddBox(trestle, new Vector3(0.6f, 0.5f, 1f), Vector3.Zero, Solid);
            var plank = world.CreateBody(BodyType.Dynamic, new Vector3d(0, 1.05, 0));
            world.AddBox(plank, new Vector3(2f, 0.05f, 1f), Vector3.Zero, Solid with { Density = 100f }); // 80 kg
            using var c = new KinematicCharacterController(world, new Vector3d(1.5, 1.1, 0));
            if (body) c.EnableBody();
            for (var i = 0; i < 60; i++)
            {
                world.Step(Dt);
                c.Move(Vector3.Zero, Dt);
            }
            world.GetTransform(plank, out var at, out var turn);
            return at.Y + Vector3.Transform(new Vector3(2f, 0f, 0f), turn).Y;
        }

        Assert.Equal(1.05, Tip(false), 0.02);
        Assert.True(Tip(true) < 0.5, "The plank didn't tip under the character.");
    }

    [Fact]
    public void Walk_UpLowStep_ButNotUpHighOne()
    {
        using var world = FlatWorld();
        var low = world.CreateBody(BodyType.Static, new Vector3d(3, 0, 0));
        world.AddBox(low, new Vector3(1, 0.15f, 2), new Vector3(0, 0.15f, 0), Solid);
        var high = world.CreateBody(BodyType.Static, new Vector3d(3, 0, 10));
        world.AddBox(high, new Vector3(1, 0.3f, 2), new Vector3(0, 0.3f, 0), Solid);

        var climber = new KinematicCharacterController(world, Vector3d.Zero);
        Run(climber, new Vector3(3, 0, 0), 60);
        Assert.True(climber.Grounded);
        Assert.Equal(0.3, climber.Position.Y, 0.01);

        var blocked = new KinematicCharacterController(world, new Vector3d(0, 0, 10));
        Run(blocked, new Vector3(3, 0, 0), 60);
        Assert.Equal(0.0, blocked.Position.Y, 0.01);
        Assert.True(blocked.Position.X < 2.0 - blocked.Radius + 0.01);
    }

    [Fact]
    public void Walk_UpGentleRamp_ButNotUpSteepOne()
    {
        using var world = FlatWorld();
        Ramp(world, new Vector3d(4, 0, 0), 25f);
        Ramp(world, new Vector3d(4, 0, 10), 65f);

        var gentle = new KinematicCharacterController(world, Vector3d.Zero);
        Run(gentle, new Vector3(4, 0, 0), 120);
        Assert.True(gentle.Grounded);
        Assert.True(gentle.Position.Y > 1.0, $"Stopped at {gentle.Position} on a 25° ramp.");

        var steep = new KinematicCharacterController(world, new Vector3d(0, 0, 10));
        Run(steep, new Vector3(4, 0, 0), 180);
        Assert.True(steep.Position.Y < 0.6, $"Climbed to {steep.Position} on a 65° ramp.");
    }

    [Fact]
    public void Walk_OffLedge_FallsAndLands()
    {
        using var world = FlatWorld();
        var ledge = world.CreateBody(BodyType.Static, new Vector3d(0, 0, 0));
        world.AddBox(ledge, new Vector3(1, 1, 1), new Vector3(0, 1, 0), Solid);
        var c = new KinematicCharacterController(world, new Vector3d(0, 2, 0));
        Run(c, Vector3.Zero, 10);
        Assert.True(c.Grounded);

        var landed = 0f;
        for (var i = 0; i < 120; i++)
        {
            c.Move(new Vector3(3, 0, 0), Dt);
            landed = MathF.Max(landed, c.LandingSpeed);
        }
        Assert.True(c.Grounded);
        Assert.Equal(0.0, c.Position.Y, 0.01);
        Assert.True(landed > 3f, $"Landed at {landed} m/s after a 2 m drop.");
    }

    [Fact]
    public void Jump_LeavesTheGroundAndComesBack()
    {
        using var world = FlatWorld();
        var c = new KinematicCharacterController(world, Vector3d.Zero);
        Run(c, Vector3.Zero, 5);
        Assert.True(c.Jump());
        Assert.False(c.Jump());
        var peak = 0.0;
        for (var i = 0; i < 90; i++)
        {
            c.Move(Vector3.Zero, Dt);
            peak = Math.Max(peak, c.Position.Y);
        }
        // v² / 2g = 6.5² / 40
        Assert.Equal(6.5 * 6.5 / 40, peak, 0.1);
        Assert.True(c.Grounded);
    }

    [Fact]
    public void Crouch_UnderLowCeiling_StaysCrouchedUntilThereIsRoom()
    {
        using var world = FlatWorld();
        var roof = world.CreateBody(BodyType.Static, new Vector3d(3, 0, 0));
        world.AddBox(roof, new Vector3(1, 0.25f, 2), new Vector3(0, 1.55f, 0), Solid);
        var c = new KinematicCharacterController(world, Vector3d.Zero);
        Run(c, Vector3.Zero, 5);

        // Standing, the roof (bottom at 1.3 m) stops the character.
        Run(c, new Vector3(3, 0, 0), 60);
        Assert.True(c.Position.X < 2.0 - c.Radius + 0.01);

        c.SetCrouch(true);
        Run(c, new Vector3(3, 0, 0), 20);
        Assert.True(c.Crouching);
        Assert.InRange(c.Position.X, 2.2, 3.5);

        c.SetCrouch(false);
        Run(c, Vector3.Zero, 5);
        Assert.True(c.Crouching, "Stood up under the roof.");
        Run(c, new Vector3(3, 0, 0), 60);
        Assert.False(c.Crouching, "Never stood up after leaving the roof.");
    }

    [Fact]
    public void Walk_IntoSensor_IsNotBlocked()
    {
        using var world = FlatWorld();
        var zone = world.CreateBody(BodyType.Static, new Vector3d(3, 0, 0));
        world.AddBox(zone, new Vector3(1, 2, 2), new Vector3(0, 2, 0),
            new ShapeOptions { IsSensor = true, Category = CollisionLayers.Sensor });
        var c = new KinematicCharacterController(world, Vector3d.Zero);
        Run(c, new Vector3(6, 0, 0), 60);
        Assert.True(c.Position.X > 5.0);
    }

    private static PhysicsWorld FlatWorld()
    {
        var world = new PhysicsWorld();
        var ground = world.CreateBody(BodyType.Static, Vector3d.Zero);
        world.AddBox(ground, new Vector3(50, 0.5f, 50), new Vector3(0, -0.5f, 0), Solid);
        return world;
    }

    // A wide slab tilted up along +X by degrees, starting at its foot.
    private static void Ramp(PhysicsWorld world, Vector3d foot, float degrees)
    {
        var angle = MathHelper.DegreesToRadians(degrees);
        const float length = 8f;
        var center = foot + new Vector3d(MathF.Cos(angle) * length / 2, MathF.Sin(angle) * length / 2, 0);
        // Sink the slab's top face so it starts at the foot.
        var normal = new Vector3(-MathF.Sin(angle), MathF.Cos(angle), 0);
        var body = world.CreateBody(BodyType.Static, center - (Vector3d)(normal * 0.25f),
            Quaternion.FromAxisAngle(Vector3.UnitZ, angle));
        world.AddBox(body, new Vector3(length / 2, 0.25f, 2), Vector3.Zero, Solid);
    }

    private static void Run(KinematicCharacterController c, Vector3 walk, int frames)
    {
        for (var i = 0; i < frames; i++) c.Move(walk, Dt);
    }
}
