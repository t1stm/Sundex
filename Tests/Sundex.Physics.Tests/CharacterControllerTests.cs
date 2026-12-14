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
