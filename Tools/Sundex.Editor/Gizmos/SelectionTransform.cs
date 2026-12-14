using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Gizmos;

/// <summary>Applies a gizmo drag to each selected object, as it was when the drag began.</summary>
public static class SelectionTransform
{
    private const float MinScale = 0.01f;

    /// <summary>
    ///     <paramref name="start" /> moved, turned about <paramref name="pivot" /> or scaled from it by
    ///     <paramref name="delta" />. A scale along one gizmo axis scales the object along its own matching axis.
    /// </summary>
    public static LevelObject Apply(LevelObject start, GizmoMode mode, in GizmoDelta delta, Vector3 pivot, in Matrix3 axes)
    {
        switch (mode)
        {
            case GizmoMode.Translate:
                return start with { Position = start.Position + delta.Translation };

            case GizmoMode.Rotate:
                var rotation = TransformMath.Rotation(start.Rotation) * delta.Rotation;
                return start with
                {
                    Position = pivot + Vector3.TransformRow(start.Position - pivot, delta.Rotation),
                    Rotation = TransformMath.Euler(rotation, start.Rotation)
                };

            default:
                var factor = delta.Scale;
                var offset = start.Position - pivot;
                if (factor.X == factor.Y && factor.Y == factor.Z)
                    return start with { Position = pivot + offset * factor.X, Scale = Clamp(start.Scale * factor.X) };

                var position = start.Position;
                for (var i = 0; i < 3; i++)
                {
                    if (factor[i] == 1f) continue;
                    var axis = i == 0 ? axes.Row0 : i == 1 ? axes.Row1 : axes.Row2;
                    position += axis * (Vector3.Dot(offset, axis) * (factor[i] - 1f));
                }
                return start with { Position = position, Scale = Clamp(start.Scale * factor) };
        }
    }

    private static Vector3 Clamp(Vector3 scale) =>
        new(MathF.Max(MinScale, scale.X), MathF.Max(MinScale, scale.Y), MathF.Max(MinScale, scale.Z));
}
