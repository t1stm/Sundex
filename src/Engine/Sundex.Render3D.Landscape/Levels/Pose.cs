using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Where something is and how it's turned.</summary>
public readonly record struct Pose(Vector3 Position, Quaternion Rotation)
{
    public static readonly Pose Identity = new(Vector3.Zero, Quaternion.Identity);

    public Matrix4 Matrix => Matrix4.CreateFromQuaternion(Rotation) * Matrix4.CreateTranslation(Position);

    /// <summary>This pose, which is relative to <paramref name="parent" />, in the world.</summary>
    public Pose In(in Pose parent) => new(parent.Position + Vector3.Transform(Position, parent.Rotation),
        Quaternion.Normalize(parent.Rotation * Rotation));

    /// <summary>This pose relative to <paramref name="parent" />.</summary>
    public Pose Against(in Pose parent)
    {
        var inverse = Quaternion.Invert(parent.Rotation);
        return new Pose(Vector3.Transform(Position - parent.Position, inverse), Quaternion.Normalize(inverse * Rotation));
    }

    /// <summary>Where <paramref name="obj" /> is placed in the level.</summary>
    public static Pose Of(LevelObject obj) => new(obj.Position, RotationOf(obj.Rotation));

    /// <summary>The rotation of angles in degrees as <see cref="LevelObject.Rotation" /> has them.</summary>
    public static Quaternion RotationOf(Vector3 degrees) =>
        (Matrix4.CreateRotationX(MathHelper.DegreesToRadians(degrees.X))
         * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(degrees.Y))
         * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(degrees.Z))).ExtractRotation();
}
