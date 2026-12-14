using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Gizmos;

/// <summary>Transform helpers for <see cref="LevelObject" />s, whose rotation is Euler degrees applied X, then Y, then Z.</summary>
public static class TransformMath
{
    /// <summary>The rotation <see cref="LevelObject.BuildWorldMatrix" /> applies, for row vectors.</summary>
    public static Matrix3 Rotation(Vector3 eulerDegrees) =>
        Matrix3.CreateRotationX(MathHelper.DegreesToRadians(eulerDegrees.X))
        * Matrix3.CreateRotationY(MathHelper.DegreesToRadians(eulerDegrees.Y))
        * Matrix3.CreateRotationZ(MathHelper.DegreesToRadians(eulerDegrees.Z));

    /// <summary>
    ///     Euler degrees that <see cref="Rotation" /> turns back into <paramref name="m" />, a pure rotation: of the two
    ///     that do, the one nearest <paramref name="near" />, each angle a whole number of turns from it at most half a
    ///     turn away. Edits then change the angles a user sees as little as they can.
    /// </summary>
    public static Vector3 Euler(in Matrix3 m, Vector3 near = default)
    {
        // Rx * Ry * Rz puts -sin(y) at M13, sin(x)cos(y), cos(x)cos(y) at M23, M33 and cos(y)sin(z), cos(y)cos(z) at M12, M11.
        var sinY = Math.Clamp(-m.M13, -1f, 1f);
        var y = MathF.Asin(sinY);
        float x, z;
        if (MathF.Abs(sinY) < 0.99999f)
        {
            x = MathF.Atan2(m.M23, m.M33);
            z = MathF.Atan2(m.M12, m.M11);
        }
        else
        {
            // Gimbal lock: only x - z (or x + z) is known, so z takes the hint's value.
            z = MathHelper.DegreesToRadians(near.Z);
            x = MathF.Atan2(-m.M32, m.M22) + (sinY > 0f ? z : -z);
        }
        var first = Near(new Vector3(MathHelper.RadiansToDegrees(x), MathHelper.RadiansToDegrees(y), MathHelper.RadiansToDegrees(z)), near);
        // The same rotation the other way round: x and z half a turn on, y mirrored about a quarter turn.
        var second = Near(new Vector3(first.X + 180f, 180f - first.Y, first.Z + 180f), near);
        return Distance(second, near) < Distance(first, near) - 1e-3f ? second : first;

        static Vector3 Near(Vector3 angles, Vector3 to) => new(Wrap(angles.X, to.X), Wrap(angles.Y, to.Y), Wrap(angles.Z, to.Z));
        static float Wrap(float angle, float to) => to + ((angle - to) % 360f + 540f) % 360f - 180f;
        static float Distance(Vector3 a, Vector3 b) => MathF.Abs(a.X - b.X) + MathF.Abs(a.Y - b.Y) + MathF.Abs(a.Z - b.Z);
    }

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
