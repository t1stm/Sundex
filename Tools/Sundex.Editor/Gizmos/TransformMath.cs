using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Gizmos;

/// <summary>Transform helpers for <see cref="LevelObject" />s, whose rotation is Euler degrees applied X, then Y, then Z.</summary>
public static class TransformMath
{
    /// <summary>The rotation <see cref="LevelObject.BuildWorldMatrix" /> applies, for row vectors.</summary>
    public static Matrix3 Rotation(Vector3 eulerDegrees) => EulerAngles.ToMatrix(eulerDegrees);

    /// <summary>The Euler degrees of <paramref name="m" /> nearest <paramref name="near" />; see <see cref="EulerAngles.FromMatrix" />.</summary>
    public static Vector3 Euler(in Matrix3 m, Vector3 near = default) => EulerAngles.FromMatrix(m, near);

    /// <summary>The rotation taking unit <paramref name="from" /> to unit <paramref name="to" /> the short way.</summary>
    public static Matrix3 Between(Vector3 from, Vector3 to)
    {
        var axis = Vector3.Cross(from, to);
        var sin = axis.Length;
        var cos = Vector3.Dot(from, to);
        if (sin < 1e-7f)
            return cos > 0f ? Matrix3.Identity : AxisAngle(AnyPerpendicular(from), MathF.PI);
        return AxisAngle(axis / sin, MathF.Atan2(sin, cos));
    }

    /// <summary>
    ///     How far up <paramref name="obj" /> must move so the lowest corner of its mesh bounds rests at
    ///     <paramref name="groundY" />.
    /// </summary>
    public static float DropOffset(LevelObject obj, Vector3 boundsMin, Vector3 boundsMax, float groundY)
    {
        var world = obj.BuildWorldMatrix();
        var lowest = float.MaxValue;
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? boundsMin.X : boundsMax.X, (i & 2) == 0 ? boundsMin.Y : boundsMax.Y,
                (i & 4) == 0 ? boundsMin.Z : boundsMax.Z);
            lowest = MathF.Min(lowest, Vector3.TransformPosition(corner, world).Y);
        }
        return groundY - lowest;
    }

    /// <summary>Tilts <paramref name="eulerDegrees" /> so the object's up is <paramref name="normal" />, keeping where it faces.</summary>
    public static Vector3 AlignUp(Vector3 eulerDegrees, Vector3 normal)
    {
        var n = Vector3.Normalize(normal);
        var rotation = Rotation(eulerDegrees);
        // Rows are the object's axes in the world.
        var forward = rotation.Row2;
        forward -= n * Vector3.Dot(forward, n);
        if (forward.LengthSquared < 1e-8f) forward = AnyPerpendicular(n);
        forward = Vector3.Normalize(forward);
        var right = Vector3.Cross(n, forward);
        return Euler(new Matrix3(right, n, forward), eulerDegrees);
    }

    /// <summary>
    ///     The right-handed rotation by <paramref name="radians" /> about the unit <paramref name="axis" />, for row
    ///     vectors: counter-clockwise looking down the axis. Rodrigues' formula, transposed.
    /// </summary>
    public static Matrix3 AxisAngle(Vector3 axis, float radians)
    {
        var (s, c) = MathF.SinCos(radians);
        var t = 1f - c;
        var (x, y, z) = (axis.X, axis.Y, axis.Z);
        return new Matrix3(
            t * x * x + c, t * x * y + s * z, t * x * z - s * y,
            t * x * y - s * z, t * y * y + c, t * y * z + s * x,
            t * x * z + s * y, t * y * z - s * x, t * z * z + c);
    }

    internal static Vector3 AnyPerpendicular(Vector3 n) =>
        Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
}
