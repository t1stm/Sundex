using OpenTK.Mathematics;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Gizmos;

/// <summary>
///     Interactive 6-face drag handles for resizing a selected <see cref="LevelVolume" /> (Box or Sphere) directly in
///     the 3D viewport. Dragging a Box face moves that face while keeping the opposite face anchored; dragging any
///     Sphere handle scales the radius symmetrically.
/// </summary>
public sealed class VolumeResizeGizmo
{
    private const float HandlePickPixels = 14f;
    private const float HandleBoxPixels = 6f;
    private const float MinExtent = 0.25f;

    private static readonly Vector4 HandleColor = new(0.95f, 0.95f, 0.98f, 0.95f);
    private static readonly Vector4 HoverColor = new(1f, 0.88f, 0.25f, 1f);

    private int _hoveredFace = -1;
    private int _activeFace = -1;
    private LevelVolume? _dragStart;
    private Vector3 _dragAxisWorld;
    private float _dragStartParam;

    public bool IsDragging => _activeFace >= 0 && _dragStart is not null;
    public int HoveredFace => _hoveredFace;

    public void UpdateHover(in GizmoView view, Vector3 rayOrigin, Vector3 rayDir, LevelVolume? volume)
    {
        if (IsDragging) return;
        _hoveredFace = volume is not null ? HitTest(view, rayOrigin, rayDir, volume) : -1;
    }

    public bool Begin(in GizmoView view, Vector3 rayOrigin, Vector3 rayDir, LevelVolume volume)
    {
        var face = HitTest(view, rayOrigin, rayDir, volume);
        if (face < 0) return false;
        _activeFace = face;
        _hoveredFace = face;
        _dragStart = volume;
        GetFaceHandle(volume, face, out var center, out _dragAxisWorld);
        _dragStartParam = ClosestAxisParam(rayOrigin, rayDir, center, _dragAxisWorld);
        return true;
    }

    public LevelVolume? Drag(Vector3 rayOrigin, Vector3 rayDir, float snapStep = 0f, bool symmetric = false)
    {
        if (_activeFace < 0 || _dragStart is not { } start) return null;
        GetFaceHandle(start, _activeFace, out var startHandlePos, out var axisDir);
        var currentParam = ClosestAxisParam(rayOrigin, rayDir, startHandlePos, axisDir);
        var delta = currentParam - _dragStartParam;
        if (snapStep > 0f)
            delta = MathF.Round(delta / snapStep) * snapStep;

        if (start.Shape == LevelVolumeShape.Sphere)
        {
            var newRadius = MathF.Max(MinExtent, start.Extents.X + delta);
            return start with { Extents = new Vector3(newRadius, newRadius, newRadius) };
        }

        var axisIdx = _activeFace / 2;
        var extents = start.Extents;
        var pos = start.Position;
        if (symmetric)
        {
            extents[axisIdx] = MathF.Max(MinExtent, start.Extents[axisIdx] + delta);
        }
        else
        {
            var minDelta = (MinExtent - start.Extents[axisIdx]) * 2f;
            var clamped = MathF.Max(delta, minDelta);
            extents[axisIdx] = start.Extents[axisIdx] + clamped * 0.5f;
            pos = start.Position + axisDir * (clamped * 0.5f);
        }
        return start with { Position = pos, Extents = extents };
    }

    public LevelVolume? End()
    {
        var start = _dragStart;
        _dragStart = null;
        _activeFace = -1;
        return start;
    }

    public void Draw(DebugDraw3D debug, in GizmoView view, LevelVolume volume)
    {
        if (volume.Shape == LevelVolumeShape.Polygon) return;
        for (var f = 0; f < 6; f++)
        {
            GetFaceHandle(volume, f, out var center, out _);
            var wpp = view.WorldPerPixel(center);
            var half = MathF.Max(0.06f, wpp * HandleBoxPixels);
            var color = (f == _activeFace || f == _hoveredFace) ? HoverColor : HandleColor;
            var rot = volume.Shape == LevelVolumeShape.Sphere ? Matrix4.Identity : volume.BuildWorldMatrix().ClearTranslation();
            var xform = rot * Matrix4.CreateTranslation(center);
            debug.SolidBox(xform, new Vector3(-half), new Vector3(half), color, DebugDepth.OnTop);
        }
    }

    public static int HitTest(in GizmoView view, Vector3 rayOrigin, Vector3 rayDir, LevelVolume volume)
    {
        if (volume.Shape == LevelVolumeShape.Polygon) return -1;
        var bestFace = -1;
        var bestDistSq = float.MaxValue;
        for (var f = 0; f < 6; f++)
        {
            GetFaceHandle(volume, f, out var center, out _);
            var t = Vector3.Dot(center - rayOrigin, rayDir);
            if (t <= 0f) continue;
            var closest = rayOrigin + rayDir * t;
            var radius = MathF.Max(0.12f, view.WorldPerPixel(center) * HandlePickPixels);
            var dSq = (closest - center).LengthSquared;
            if (dSq <= radius * radius && dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestFace = f;
            }
        }
        return bestFace;
    }

    public static void GetFaceHandle(LevelVolume volume, int faceIndex, out Vector3 worldCenter, out Vector3 outwardNormal)
    {
        var axisIdx = faceIndex / 2;
        var sign = (faceIndex & 1) == 0 ? 1f : -1f;
        var localAxis = axisIdx switch
        {
            0 => Vector3.UnitX,
            1 => Vector3.UnitY,
            _ => Vector3.UnitZ
        } * sign;

        if (volume.Shape == LevelVolumeShape.Sphere)
        {
            outwardNormal = localAxis;
            worldCenter = volume.Position + localAxis * volume.Extents.X;
            return;
        }

        var rot = volume.BuildRotationMatrix3();
        outwardNormal = Vector3.Normalize(localAxis * rot);
        var extent = axisIdx switch
        {
            0 => volume.Extents.X,
            1 => volume.Extents.Y,
            _ => volume.Extents.Z
        };
        worldCenter = volume.Position + outwardNormal * extent;
    }

    private static float ClosestAxisParam(Vector3 rayOrigin, Vector3 rayDir, Vector3 axisOrigin, Vector3 axisDir)
    {
        var w0 = axisOrigin - rayOrigin;
        var b = Vector3.Dot(axisDir, rayDir);
        var d = Vector3.Dot(axisDir, w0);
        var e = Vector3.Dot(rayDir, w0);
        var denom = 1f - b * b;
        if (denom < 1e-5f) return -d;
        return (b * e - d) / denom;
    }
}
