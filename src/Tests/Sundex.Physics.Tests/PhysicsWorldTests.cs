using OpenTK.Mathematics;

namespace Sundex.Physics.Tests;

public sealed class PhysicsWorldTests
{
    private static readonly ShapeOptions Solid = new();

    [Fact]
    public void Step_SameSceneTwice_EndsBitForBitEqual()
    {
        var a = SimulatePile(workers: 1);
        var b = SimulatePile(workers: 1);
        var threaded = SimulatePile(workers: 4);
        Assert.Equal(a, b);
        Assert.Equal(a, threaded);
    }

    [Fact]
    public void Sphere_DroppedOnHeightField_RestsOnItsSurface()
    {
        using var world = new PhysicsWorld();
        // A 9×9 field rising 0.25 m per metre along x: height = 0.25 * x.
        var heights = new float[81];
        for (var z = 0; z < 9; z++)
        for (var x = 0; x < 9; x++)
            heights[z * 9 + x] = 0.25f * x;
        using var field = PhysicsHeightField.Create(heights, 9, 9, Vector3.One, -10f, 10f);
        var ground = world.CreateBody(BodyType.Static, Vector3d.Zero);
        world.AddHeightField(ground, field, Solid);

        Assert.True(world.CastRay(new Vector3d(4.5, 10, 3.25), new Vector3(0, -20, 0), out var hit));
        Assert.Equal(0.25 * 4.5, hit.Point.Y, 0.01);
        Assert.Equal(new Vector3(-0.25f, 1f, 0f).Normalized().X, hit.Normal.X, 0.001f);

        // Friction holds a box on the 14° slope, its centre half its height from the slope along the normal.
        var crate = world.CreateBody(BodyType.Dynamic, new Vector3d(4, 3, 4),
            Quaternion.FromAxisAngle(Vector3.UnitZ, MathF.Atan(0.25f)));
        world.AddBox(crate, new Vector3(0.5f), Vector3.Zero, Solid with { Friction = 1f });
        for (var i = 0; i < 180; i++) world.Step(1f / 60f);
        var p = world.GetPosition(crate);
        Assert.Equal(0.25 * p.X + 0.5 / Math.Cos(Math.Atan(0.25)), p.Y, 0.02);
        Assert.InRange(p.X, 3.5, 4.5);
    }

    [Fact]
    public void Sensor_ReportsShapeEnteringThenLeaving()
    {
        using var world = new PhysicsWorld();
        var gate = world.CreateBody(BodyType.Static, new Vector3d(0, 5, 0));
        var sensor = world.AddBox(gate, new Vector3(2, 0.5f, 2), Vector3.Zero,
            new ShapeOptions { IsSensor = true, Category = CollisionLayers.Sensor });
        var ball = world.CreateBody(BodyType.Dynamic, new Vector3d(0, 8, 0));
        var visitor = world.AddSphere(ball, Vector3.Zero, 0.25f, Solid with { SensorEvents = true });

        var events = new SensorEvent[8];
        int began = -1, ended = -1;
        for (var step = 0; step < 120 && ended < 0; step++)
        {
            world.Step(1f / 60f);
            var count = world.GetSensorEvents(events);
            for (var i = 0; i < count; i++)
            {
                Assert.Equal(sensor, events[i].Sensor);
                Assert.Equal(visitor, events[i].Visitor);
                if (events[i].Began) began = step;
                else ended = step;
            }
        }

        Assert.True(began >= 0, "The ball never entered the sensor.");
        Assert.True(ended > began, "The ball never left the sensor.");
    }

    [Fact]
    public void CharacterSensorVisitor_EmitsEnterAndExit_WithoutBlockingCharacter()
    {
        using var world = new PhysicsWorld();
        var ground = world.CreateBody(BodyType.Static, Vector3d.Zero);
        world.AddBox(ground, new Vector3(40, 0.5f, 40), new Vector3(0, -0.5f, 0), Solid);

        var gate = world.CreateBody(BodyType.Static, new Vector3d(4, 1, 0));
        var sensor = world.AddBox(gate, new Vector3(1, 2, 2), Vector3.Zero,
            new ShapeOptions { IsSensor = true, SensorEvents = true, Category = CollisionLayers.Sensor });

        using var character = new KinematicCharacterController(world, new Vector3d(0, 0, 0));
        character.EnableSensorVisitor(userData: 42UL);

        var events = new SensorEvent[8];
        int began = -1, ended = -1;
        for (var step = 0; step < 180; step++)
        {
            character.Move(new Vector3(4f, 0f, 0f), 1f / 60f);
            world.Step(1f / 60f);
            var count = world.GetSensorEvents(events);
            for (var i = 0; i < count; i++)
            {
                if (events[i].Sensor != sensor || events[i].Visitor != character.SensorShape) continue;
                if (events[i].Began) began = step;
                else ended = step;
            }
        }

        Assert.True(began >= 0, "Character sensor visitor never entered the trigger sensor.");
        Assert.True(ended > began, "Character sensor visitor never exited the trigger sensor.");
        Assert.True(character.Position.X > 8.0, $"Character should walk freely past trigger sensor (X={character.Position.X}).");
    }

    [Fact]
    public void SteadyState_StepRayAndCharacter_AllocateNothing()
    {
        using var world = new PhysicsWorld();
        var ground = world.CreateBody(BodyType.Static, Vector3d.Zero);
        world.AddBox(ground, new Vector3(50, 0.5f, 50), new Vector3(0, -0.5f, 0), Solid);
        var crate = world.CreateBody(BodyType.Dynamic, new Vector3d(3, 2, 0));
        world.AddBox(crate, new Vector3(0.5f), Vector3.Zero, Solid);
        var character = new KinematicCharacterController(world, new Vector3d(0, 0, 0));
        var events = new SensorEvent[4];

        void Frame(int i)
        {
            world.Step(1f / 60f);
            world.GetSensorEvents(events);
            world.CastRay(new Vector3d(0, 5, 0), new Vector3(0, -10, 0), out _);
            character.Move(new Vector3(MathF.Sin(i * 0.05f), 0, MathF.Cos(i * 0.05f)) * 3f, 1f / 60f);
            world.GetTransform(crate, out _, out _);
        }

        for (var i = 0; i < 120; i++) Frame(i);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 120; i < 720; i++) Frame(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(character.Grounded);
    }

    [Fact]
    public void Mesh_And_Hull_BlockRays()
    {
        using var world = new PhysicsWorld();
        // A unit cube as 12 counter-clockwise triangles.
        Vector3[] v =
        [
            new(-1, -1, -1), new(1, -1, -1), new(1, 1, -1), new(-1, 1, -1),
            new(-1, -1, 1), new(1, -1, 1), new(1, 1, 1), new(-1, 1, 1)
        ];
        int[] i =
        [
            0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4,
            3, 7, 6, 3, 6, 2, 0, 4, 7, 0, 7, 3, 1, 2, 6, 1, 6, 5
        ];
        using var mesh = PhysicsMesh.Create(v, i)!;
        using var hull = PhysicsHull.Create(v)!;
        var a = world.CreateBody(BodyType.Static, new Vector3d(0, 0, 0));
        world.AddMesh(a, mesh, new Vector3(2, 1, 1), Solid with { UserData = 7 });
        var b = world.CreateBody(BodyType.Static, new Vector3d(0, 0, 10));
        world.AddHull(b, hull, new Vector3(1, 3, 1), Solid with { UserData = 9 });

        Assert.True(world.CastRay(new Vector3d(-5, 0, 0), new Vector3(10, 0, 0), out var meshHit));
        Assert.Equal(-2.0, meshHit.Point.X, 0.01);
        Assert.Equal(7ul, meshHit.UserData);
        Assert.True(world.CastRay(new Vector3d(0, 10, 10), new Vector3(0, -20, 0), out var hullHit));
        Assert.Equal(3.0, hullHit.Point.Y, 0.01);
        Assert.Equal(9ul, world.GetUserData(hullHit.Shape));
        Assert.Equal(b, world.GetBody(hullHit.Shape));
    }

    [Fact]
    public void FarFromOrigin_SimulatesLikeAtTheOrigin()
    {
        var far = new Vector3d(250_000.0, 0.0, -250_000.0);
        var near = DropCrate(Vector3d.Zero);
        var away = DropCrate(far) - far;
        Assert.True((near - away).Length < 0.0005, $"At the origin {near}, 250 km away {away}.");
        Assert.Equal(0.25, near.Y, 0.01);
    }

    private static Vector3d DropCrate(Vector3d origin)
    {
        using var world = new PhysicsWorld();
        var ground = world.CreateBody(BodyType.Static, origin);
        world.AddBox(ground, new Vector3(5, 0.5f, 5), new Vector3(0, -0.5f, 0), Solid);
        var crate = world.CreateBody(BodyType.Dynamic, origin + new Vector3d(0.0001, 1, 0),
            Quaternion.FromAxisAngle(Vector3.UnitY, 0.3f));
        world.AddBox(crate, new Vector3(0.25f), Vector3.Zero, Solid);
        for (var i = 0; i < 120; i++) world.Step(1f / 60f);
        return world.GetPosition(crate);
    }

    private static List<Vector3d> SimulatePile(int workers)
    {
        using var world = new PhysicsWorld(new Vector3(0, -9.81f, 0), workers);
        var ground = world.CreateBody(BodyType.Static, Vector3d.Zero);
        world.AddBox(ground, new Vector3(20, 0.5f, 20), new Vector3(0, -0.5f, 0), Solid);
        var bodies = new List<BodyId>();
        for (var i = 0; i < 40; i++)
        {
            var body = world.CreateBody(BodyType.Dynamic,
                new Vector3d(i % 4 * 0.6 - 0.9, 0.6 + i / 4 * 0.75, i % 3 * 0.3), Quaternion.FromAxisAngle(Vector3.UnitY, i));
            if (i % 2 == 0) world.AddBox(body, new Vector3(0.25f), Vector3.Zero, Solid);
            else world.AddSphere(body, Vector3.Zero, 0.3f, Solid);
            bodies.Add(body);
        }

        for (var step = 0; step < 300; step++) world.Step(1f / 60f);
        return bodies.ConvertAll(world.GetPosition);
    }

    // Box3D takes 256 half edges, and a round hull of 64 corners has 372.
    [Fact]
    public void A_hull_with_too_many_edges_gets_a_simpler_one()
    {
        var points = new Vector3[64];
        for (var i = 0; i < points.Length; i++)
        {
            var y = 1f - (2f * i + 1f) / points.Length;
            var (sin, cos) = MathF.SinCos(2.3999632f * i);
            points[i] = new Vector3(cos * MathF.Sqrt(1f - y * y), y, sin * MathF.Sqrt(1f - y * y));
        }
        using var hull = PhysicsHull.Create(points);
        Assert.NotNull(hull);
        using var world = new PhysicsWorld();
        world.AddHull(world.CreateBody(BodyType.Static, Vector3d.Zero), hull, Vector3.One, new ShapeOptions());
        foreach (var point in points)
        {
            Assert.True(world.CastRay((Vector3d)point * 3.0, point * -3f, out var hit));
            Assert.InRange(hit.Point.Length, 0.8, 1.001);
        }
        Assert.Null(PhysicsHull.Create([.. points.Select(p => new Vector3(p.X, 0f, p.Z))]));
    }
}
