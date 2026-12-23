using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Editor;
using Sundex.Engine.Input;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Picking;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class EditorViewportTests
{
    [Fact]
    public void Camera_KeysPressedWithCtrl_DoNotFly_UntilReleased()
    {
        var camera = new EditorCamera();
        var start = camera.Position;
        var ctrlS = Held(Keys.LeftControl, Keys.S);
        var sOnly = Held(Keys.S);

        camera.Update(new KeyboardInput(ctrlS, ctrlS), 0.1f);
        Assert.Equal(start, camera.Position);

        // Ctrl let go first: S still belongs to the shortcut.
        camera.Update(new KeyboardInput(sOnly, default), 0.1f);
        Assert.Equal(start, camera.Position);

        // Released and pressed again on its own, S flies.
        camera.Update(new KeyboardInput(default, default), 0.1f);
        camera.Update(new KeyboardInput(sOnly, sOnly), 0.1f);
        Assert.NotEqual(start, camera.Position);

        static KeySet Held(params Keys[] keys)
        {
            var set = new KeySet();
            foreach (var key in keys) set.Add(key);
            return set;
        }
    }

    // Panning and the brushes go by the ground under the pointer, however high the top-down view is.
    [Theory]
    [InlineData(150f)]
    [InlineData(700f)]
    [InlineData(9000f)]
    public void PickRay_FindsTheGround_FromAnyHeight(float above)
    {
        var world = new World(new Level());
        var eye = new Vector3(120f, world.EvalHeight(120f, -80f) + above, -80f);
        var direction = Vector3.Normalize(new Vector3(0.5f, -1f, 0.3f));

        Assert.True(EditorCamera.RayMarchTerrain(world, eye, direction, out var hit));
        Assert.InRange(hit.Y - world.EvalHeight(hit.X, hit.Z), -0.5f, 0.5f);
        Assert.InRange(Vector3.Cross(hit - eye, direction).Length, 0f, 1f);
        Assert.False(EditorCamera.RayMarchTerrain(world, eye, Vector3.UnitY, out _));
    }

    [Fact]
    public void BvhPicking_SeesThroughTheArchwayItsBoundsCover_AndMatchesBruteForce()
    {
        var (vertices, indices) = Arch();
        var bvh = new MeshBvh(vertices, indices);

        // Through the opening: inside the bounds, but no triangle there.
        var through = new Vector3(0f, 1f, 0f);
        Assert.True(MeshBvh.HitsBox(new Vector3(0f, 1f, -5f), Inverse(Vector3.UnitZ), new Vector3(-2f, 0f, -0.5f),
            new Vector3(2f, 3f, 0.5f), 100f));
        Assert.False(bvh.Raycast(through - Vector3.UnitZ * 5f, Vector3.UnitZ, 100f, out _, out _));

        // Into a pillar's front face at z = -0.5, 4.5 m from the ray's start.
        Assert.True(bvh.Raycast(new Vector3(-1.5f, 1f, -5f), Vector3.UnitZ, 100f, out var t, out _));
        Assert.Equal(4.5f, t, 4);
        // Down onto the lintel's top at y = 3.
        Assert.True(bvh.Raycast(new Vector3(0f, 10f, 0f), -Vector3.UnitY, 100f, out t, out _));
        Assert.Equal(7f, t, 4);

        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var origin = new Vector3(Next(-6f, 6f), Next(-2f, 6f), Next(-6f, 6f));
            var direction = Vector3.Normalize(new Vector3(Next(-1f, 1f), Next(-1f, 1f), Next(-1f, 1f)));
            var hit = bvh.Raycast(origin, direction, 100f, out var bvhT, out _);
            var bruteHit = BruteForce(vertices, indices, origin, direction, out var bruteT);
            Assert.Equal(bruteHit, hit);
            if (hit) Assert.Equal(bruteT, bvhT, 4);
        }

        float Next(float min, float max) => min + (float)random.NextDouble() * (max - min);
    }

    [Fact]
    public void EulerAngles_RoundTripThroughTheMatrixLevelObjectsBuild()
    {
        var random = new Random(3);
        for (var i = 0; i < 500; i++)
        {
            var euler = new Vector3(random.Next(-180, 180), random.Next(-89, 89), random.Next(-180, 180));
            if (i == 0) euler = new Vector3(30f, 90f, 0f);
            var obj = new LevelObject { Rotation = euler };
            var rotation = TransformMath.Rotation(euler);
            var world = obj.BuildWorldMatrix();
            AssertClose(new Matrix3(world), rotation);
            AssertClose(TransformMath.Rotation(TransformMath.Euler(rotation)), rotation);
        }

        AssertClose(TransformMath.AxisAngle(Vector3.UnitY, 0.7f), Matrix3.CreateRotationY(0.7f));
        AssertClose(TransformMath.AxisAngle(Vector3.UnitX, -1.2f), Matrix3.CreateRotationX(-1.2f));
        var from = Vector3.Normalize(new Vector3(1f, 2f, 3f));
        var to = Vector3.Normalize(new Vector3(-2f, 0.5f, 1f));
        AssertClose(Vector3.TransformRow(from, TransformMath.Between(from, to)), to);
    }

    [Fact]
    public void GizmoDrags_FollowThePointer_FromAnyCameraAngle()
    {
        var random = new Random(11);
        for (var i = 0; i < 200; i++)
        {
            var origin = new Vector3(random.Next(-50, 50), random.Next(0, 20), random.Next(-50, 50));
            var axes = i % 2 == 0
                ? Matrix3.Identity
                : TransformMath.Rotation(new Vector3(random.Next(-60, 60), random.Next(-180, 180), random.Next(-60, 60)));
            var eye = origin + Vector3.Normalize(new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() + 0.2f,
                (float)random.NextDouble() - 0.5f)) * random.Next(5, 60);
            var view = ViewFrom(eye, origin);
            var gizmo = new TransformGizmo { Origin = origin, Axes = axes };
            var size = gizmo.Size(view);
            var axis = i % 3;
            var direction = gizmo.Axis(axis);

            // Skip axes pointing almost straight at the camera, which no pointer can drag along.
            if (MathF.Abs(Vector3.Dot(direction, view.Front)) > 0.95f) continue;

            // Move: grab the arrow halfway along, drag to a point 2.5 m further along the axis.
            gizmo.Mode = GizmoMode.Translate;
            var grab = origin + direction * size * 0.5f;
            Assert.Equal(GizmoHandle.AxisX + axis, gizmo.HitTest(view, eye, Ray(eye, grab)));
            gizmo.BeginHandle(GizmoHandle.AxisX + axis, view, eye, Ray(eye, grab));
            var moved = gizmo.Drag(eye, Ray(eye, grab + direction * 2.5f));
            AssertClose(moved.Translation, direction * 2.5f, 1e-2f);
            AssertClose(gizmo.Drag(eye, Ray(eye, grab + direction * 2.6f), new GizmoSnap(Move: 0.5f)).Translation, direction * 2.5f, 1e-2f);
            gizmo.End();

            // Plane: drag across the plane square at right angles to the axis.
            var (u, v) = (gizmo.Axis((axis + 1) % 3), gizmo.Axis((axis + 2) % 3));
            if (MathF.Abs(Vector3.Dot(direction, view.Front)) > 0.2f)
            {
                var start = origin + (u + v) * size * 0.3f;
                gizmo.BeginHandle(GizmoHandle.PlaneYZ + axis, view, eye, Ray(eye, start));
                var across = gizmo.Drag(eye, Ray(eye, start + u * 1.5f - v * 0.75f));
                AssertClose(across.Translation, u * 1.5f - v * 0.75f, 2e-2f);
                gizmo.End();
            }

            // Rotate: from one point on the ring to another 40 degrees on.
            gizmo.Mode = GizmoMode.Rotate;
            if (MathF.Abs(Vector3.Dot(direction, view.Front)) > 0.3f)
            {
                var a = origin + u * size;
                var b = origin + Vector3.TransformRow(u, TransformMath.AxisAngle(direction, MathHelper.DegreesToRadians(40f))) * size;
                gizmo.BeginHandle(GizmoHandle.AxisX + axis, view, eye, Ray(eye, a));
                var turned = gizmo.Drag(eye, Ray(eye, b));
                Assert.Equal(40f, turned.AngleDegrees, 1);
                AssertClose(Vector3.TransformRow(u, turned.Rotation), Vector3.Normalize(b - origin), 1e-3f);
                Assert.Equal(45f, gizmo.Drag(eye, Ray(eye, b), new GizmoSnap(AngleDegrees: 15f)).AngleDegrees, 3);
                gizmo.End();
            }

            // Scale: drag the handle to twice its distance from the origin.
            gizmo.Mode = GizmoMode.Scale;
            gizmo.BeginHandle(GizmoHandle.AxisX + axis, view, eye, Ray(eye, origin + direction * size));
            var scaled = gizmo.Drag(eye, Ray(eye, origin + direction * size * 2f));
            Assert.Equal(2f, scaled.Scale[axis], 2);
            Assert.Equal(1f, scaled.Scale[(axis + 1) % 3]);
            gizmo.End();
        }
    }

    [Fact]
    public void MultiSelectTransforms_TurnAndScaleAboutThePivot()
    {
        var objects = new[]
        {
            new LevelObject { Name = "A", Position = new Vector3(2f, 0f, 0f) },
            new LevelObject { Name = "B", Position = new Vector3(-2f, 1f, 0f), Rotation = new Vector3(0f, 30f, 0f) },
            new LevelObject { Name = "C", Position = new Vector3(0f, 0f, 4f), Scale = new Vector3(2f) }
        };
        var pivot = Vector3.Zero;

        var quarterTurn = GizmoDelta.Identity with { Rotation = TransformMath.AxisAngle(Vector3.UnitY, MathHelper.PiOver2) };
        var turned = objects.Select(o => SelectionTransform.Apply(o, GizmoMode.Rotate, quarterTurn, pivot, Matrix3.Identity)).ToArray();
        // A right-handed turn about +Y takes +X to -Z.
        AssertClose(turned[0].Position, new Vector3(0f, 0f, -2f));
        AssertClose(turned[1].Position, new Vector3(0f, 1f, 2f));
        AssertClose(turned[2].Position, new Vector3(4f, 0f, 0f));
        Assert.Equal(120f, turned[1].Rotation.Y, 3);
        Assert.Equal(new Vector3(2f), turned[2].Scale);

        var doubled = GizmoDelta.Identity with { Scale = new Vector3(2f) };
        var grown = objects.Select(o => SelectionTransform.Apply(o, GizmoMode.Scale, doubled, pivot, Matrix3.Identity)).ToArray();
        AssertClose(grown[0].Position, new Vector3(4f, 0f, 0f));
        Assert.Equal(new Vector3(4f), grown[2].Scale);

        var stretchX = GizmoDelta.Identity with { Scale = new Vector3(3f, 1f, 1f) };
        var stretched = SelectionTransform.Apply(objects[1], GizmoMode.Scale, stretchX, pivot, Matrix3.Identity);
        AssertClose(stretched.Position, new Vector3(-6f, 1f, 0f));
        Assert.Equal(new Vector3(3f, 1f, 1f), stretched.Scale);

        var shrink = GizmoDelta.Identity with { Scale = new Vector3(0f) };
        var flattened = SelectionTransform.Apply(objects[0], GizmoMode.Scale, shrink, pivot, Matrix3.Identity).Scale;
        Assert.True(flattened.X > 0f && flattened.Y > 0f && flattened.Z > 0f);
    }

    [Fact]
    public void DropToGround_RestsTheLowestBoundsCorner_AndAlignUpFollowsTheNormal()
    {
        var min = new Vector3(-1f, -0.5f, -2f);
        var max = new Vector3(1f, 1.5f, 2f);
        var upright = new LevelObject { Position = new Vector3(5f, 30f, 5f), Scale = new Vector3(2f) };
        // Scaled twice, the lowest corner is a metre below the position.
        Assert.Equal(10f - 29f, TransformMath.DropOffset(upright, min, max, 10f), 4);

        // On its side, z = -2..2 becomes the height: 4 m below the position at scale 2.
        var onItsSide = upright with { Rotation = new Vector3(90f, 0f, 0f) };
        Assert.Equal(10f - 26f, TransformMath.DropOffset(onItsSide, min, max, 10f), 3);

        var normal = Vector3.Normalize(new Vector3(0.3f, 1f, -0.2f));
        var aligned = TransformMath.AlignUp(new Vector3(0f, 40f, 0f), normal);
        var rotation = TransformMath.Rotation(aligned);
        AssertClose(rotation.Row1, normal);
        // Still facing about the same way: forward keeps its heading.
        var before = TransformMath.Rotation(new Vector3(0f, 40f, 0f)).Row2;
        Assert.True(Vector2.Dot(rotation.Row2.Xz.Normalized(), before.Xz.Normalized()) > 0.98f);
    }

    [Fact]
    public void LiveCameraLink_RoundtripsPose()
    {
        // Loopback UDP.
        using var receiver = LiveCameraLink.CreateReceiver(port: 0);
        using var sender = LiveCameraLink.CreateSender(receiver.LocalPort);
        var expected = new LiveCameraPose(new Vector3(12.5f, 34.25f, -56.75f), 135f, -22.5f, 65f);
        sender.Send(expected);

        LiveCameraPose got = default;
        var ok = false;
        for (var i = 0; i < 40 && !ok; i++)
        {
            ok = receiver.TryReceiveLatest(out got);
            if (!ok) Thread.Sleep(5);
        }
        Assert.True(ok, "Expected LiveCameraLink UDP packet on loopback.");
        Assert.Equal(expected, got);
    }

    // Two 1 m pillars at x = ±1.5 under a lintel from y = 2 to 3, 1 m deep: its bounds cover the opening between them.
    private static (Vector3[] Vertices, int[] Indices) Arch()
    {
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        AddBox(new Vector3(-2f, 0f, -0.5f), new Vector3(-1f, 2f, 0.5f));
        AddBox(new Vector3(1f, 0f, -0.5f), new Vector3(2f, 2f, 0.5f));
        AddBox(new Vector3(-2f, 2f, -0.5f), new Vector3(2f, 3f, 0.5f));
        return ([.. vertices], [.. indices]);

        void AddBox(Vector3 a, Vector3 b)
        {
            var first = vertices.Count;
            for (var i = 0; i < 8; i++)
                vertices.Add(new Vector3((i & 1) == 0 ? a.X : b.X, (i & 2) == 0 ? a.Y : b.Y, (i & 4) == 0 ? a.Z : b.Z));
            int[] faces = [0, 1, 3, 2, 4, 6, 7, 5, 0, 4, 5, 1, 2, 3, 7, 6, 0, 2, 6, 4, 1, 5, 7, 3];
            for (var f = 0; f < 6; f++)
            {
                var q = faces.AsSpan(f * 4, 4);
                indices.AddRange([first + q[0], first + q[1], first + q[2], first + q[0], first + q[2], first + q[3]]);
            }
        }
    }

    private static bool BruteForce(Vector3[] vertices, int[] indices, Vector3 origin, Vector3 direction, out float t)
    {
        t = float.MaxValue;
        for (var i = 0; i < indices.Length; i += 3)
            if (MeshBvh.IntersectTriangle(origin, direction, vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]], out var hit) &&
                hit <= 100f && hit < t)
                t = hit;
        return t < float.MaxValue;
    }

    private static GizmoView ViewFrom(Vector3 eye, Vector3 target)
    {
        var front = Vector3.Normalize(target - eye);
        var right = Vector3.Normalize(Vector3.Cross(front, Vector3.UnitY));
        return new GizmoView(eye, front, right, Vector3.Cross(right, front), MathHelper.DegreesToRadians(60f), 720f);
    }

    private static Vector3 Ray(Vector3 eye, Vector3 target) => Vector3.Normalize(target - eye);
    private static Vector3 Inverse(Vector3 v) => new(1f / v.X, 1f / v.Y, 1f / v.Z);

    private static void AssertClose(Vector3 actual, Vector3 expected, float tolerance = 1e-4f) =>
        Assert.True((actual - expected).Length <= tolerance, $"Expected {expected}, got {actual}.");

    private static void AssertClose(Matrix3 actual, Matrix3 expected)
    {
        AssertClose(actual.Row0, expected.Row0);
        AssertClose(actual.Row1, expected.Row1);
        AssertClose(actual.Row2, expected.Row2);
    }
}
