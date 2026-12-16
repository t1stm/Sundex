using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelVolumeTests
{
    [Fact]
    public void Volume_Containment_RotatedOBB_Sphere_And_Polygon()
    {
        // Box rotated 45° around Y: half-extents (10, 2, 2), centered at (100, 10, 50).
        var obb = new LevelVolume
        {
            Name = "RotatedHallway",
            Kind = LevelVolumeKind.Audio,
            Shape = LevelVolumeShape.Box,
            Position = new Vector3(100f, 10f, 50f),
            Rotation = new Vector3(0f, 45f, 0f),
            Extents = new Vector3(10f, 2f, 2f)
        };
        var diag = 8f / MathF.Sqrt(2f);
        // Point along the rotated X axis (inside OBB). Note: OpenTK Ry(+45°) maps +X to (+cos, 0, -sin).
        Assert.True(obb.Contains(new Vector3(100f + diag, 10.5f, 50f - diag)));
        // Point along the orthogonal diagonal (outside thin Z=2m thickness, even though within axis-aligned AABB).
        Assert.False(obb.Contains(new Vector3(100f + diag, 10.5f, 50f + diag)));
        // Point above Y half-extent.
        Assert.False(obb.Contains(new Vector3(100f, 12.5f, 50f)));

        // Sphere volume: radius 6m centered at (-20, 5, 30).
        var sphere = new LevelVolume
        {
            Name = "FogPocket",
            Kind = LevelVolumeKind.Fog,
            Shape = LevelVolumeShape.Sphere,
            Position = new Vector3(-20f, 5f, 30f),
            Extents = new Vector3(6f, 6f, 6f)
        };
        Assert.True(sphere.Contains(new Vector3(-20f, 5f, 30f)));
        Assert.True(sphere.Contains(new Vector3(-20f + 5.9f, 5f, 30f)));
        Assert.False(sphere.Contains(new Vector3(-20f + 4.5f, 5f + 4.5f, 30f))); // dist = 6.36 > 6

        // Concave L-shaped extruded 2D polygon volume.
        var poly = new LevelVolume
        {
            Name = "CourtyardL",
            Kind = LevelVolumeKind.Trigger,
            Shape = LevelVolumeShape.Polygon,
            Position = new Vector3(0f, 10f, 0f),
            Extents = new Vector3(1f, 3f, 1f),
            Polygon =
            [
                new Vector2(0f, 0f),
                new Vector2(10f, 0f),
                new Vector2(10f, 4f),
                new Vector2(4f, 4f),
                new Vector2(4f, 10f),
                new Vector2(0f, 10f)
            ]
        };
        Assert.True(poly.Contains(new Vector3(2f, 11f, 8f)));
        Assert.True(poly.Contains(new Vector3(8f, 9f, 2f)));
        Assert.False(poly.Contains(new Vector3(7f, 10f, 7f))); // inside concave cutout
        Assert.False(poly.Contains(new Vector3(2f, 14f, 2f))); // above Y half-height
    }

    [Fact]
    public void VolumeResizeGizmo_BoxFaceDrag_AnchorsOppositeFace_And_SphereScalesRadius()
    {
        var box = new LevelVolume
        {
            Shape = LevelVolumeShape.Box,
            Position = Vector3.Zero,
            Extents = new Vector3(4f, 3f, 4f)
        };
        // Camera looking toward origin from (0, 2, 15).
        var view = new GizmoView(new Vector3(0f, 2f, 15f), Vector3.Normalize(new Vector3(0f, -2f, -15f)),
            Vector3.UnitX, Vector3.UnitY, MathHelper.DegreesToRadians(60f), 720f);

        var gizmo = new VolumeResizeGizmo();
        // Ray straight at +X face handle (4, 0, 0).
        var handlePos = new Vector3(4f, 0f, 0f);
        var rayDir = Vector3.Normalize(handlePos - view.Position);
        Assert.True(gizmo.Begin(view, view.Position, rayDir, box));

        // Drag +X face outward to x = 6 (delta = +2): opposite face stays at x = -4, so new center X = +1, half-extent X = 5.
        var targetPos = new Vector3(6f, 0f, 0f);
        var dragDir = Vector3.Normalize(targetPos - view.Position);
        var resized = gizmo.Drag(view.Position, dragDir);
        Assert.NotNull(resized);
        Assert.InRange(resized!.Extents.X, 4.9f, 5.1f);
        Assert.InRange(resized.Position.X, 0.9f, 1.1f);
        Assert.InRange(resized.Position.X - resized.Extents.X, -4.1f, -3.9f);
        gizmo.End();

        // Sphere resize adjusts radius symmetrically.
        var sphere = new LevelVolume { Shape = LevelVolumeShape.Sphere, Position = Vector3.Zero, Extents = new Vector3(4f) };
        Assert.True(gizmo.Begin(view, view.Position, rayDir, sphere));
        var resizedSphere = gizmo.Drag(view.Position, dragDir);
        Assert.NotNull(resizedSphere);
        Assert.InRange(resizedSphere!.Extents.X, 5.9f, 6.1f);
        Assert.Equal(Vector3.Zero, resizedSphere.Position);
    }
}
