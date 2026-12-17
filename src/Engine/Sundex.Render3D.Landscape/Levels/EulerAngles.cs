using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Converts the rotation of things in a level, Euler degrees applied X, then Y, then Z.</summary>
public static class EulerAngles
{
    /// <summary>The rotation <see cref="LevelObject.BuildWorldMatrix" /> applies, for row vectors.</summary>
    public static Matrix3 ToMatrix(Vector3 eulerDegrees) =>
        Matrix3.CreateRotationX(MathHelper.DegreesToRadians(eulerDegrees.X))
        * Matrix3.CreateRotationY(MathHelper.DegreesToRadians(eulerDegrees.Y))
        * Matrix3.CreateRotationZ(MathHelper.DegreesToRadians(eulerDegrees.Z));

    /// <summary>
    ///     Euler degrees that <see cref="ToMatrix" /> turns back into <paramref name="m" />, a pure rotation: of the two
    ///     that do, the one nearest <paramref name="near" />, each angle a whole number of turns from it at most half a
    ///     turn away. Edits then change the angles a user sees as little as they can.
    /// </summary>
    public static Vector3 FromMatrix(in Matrix3 m, Vector3 near = default)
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
}
