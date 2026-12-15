using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     A placed clustered projected OBB decal in a <see cref="Level" /> (<c>decals[]</c>).
///     Projects along local <c>-Y</c> inside the unit cube <c>[-0.5, 0.5]^3</c> transformed by
///     <see cref="BuildModelMatrix" />.
/// </summary>
public sealed record LevelDecal
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Decal";
    public Vector3 Position { get; init; }

    /// <summary>Euler degrees [X, Y, Z] applied Rx * Ry * Rz.</summary>
    public Vector3 Rotation { get; init; }

    /// <summary>OBB full extents (width, projection depth, length) in meters.</summary>
    public Vector3 Scale { get; init; } = new(2f, 1f, 2f);

    public string AlbedoTexture { get; init; } = "";
    public string NormalTexture { get; init; } = "";
    public string OrmTexture { get; init; } = "";
    public Vector4 TintAndOpacity { get; init; } = Vector4.One;
    public byte Priority { get; init; }
    public float FadeAngleCos { get; init; } = 0.25f;
    public DecalChannelMask Channels { get; init; } = DecalChannelMask.All;
    public bool Enabled { get; init; } = true;

    public Matrix4 BuildModelMatrix() =>
        Matrix4.CreateScale(Vector3.ComponentMax(Scale, new Vector3(0.05f)))
        * Matrix4.CreateRotationX(MathHelper.DegreesToRadians(Rotation.X))
        * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(Rotation.Y))
        * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(Rotation.Z))
        * Matrix4.CreateTranslation(Position);

    /// <summary>
    ///     Computes Euler degrees [X, Y, Z] aligning the decal's projection up axis (<c>+Y</c>) with
    ///     <paramref name="surfaceNormal" /> (so local <c>-Y</c> projects directly into the surface).
    /// </summary>
    public static Vector3 AlignToNormal(Vector3 surfaceNormal)
    {
        var n = surfaceNormal.LengthSquared > 1e-8f ? Vector3.Normalize(surfaceNormal) : Vector3.UnitY;
        var dot = Math.Clamp(Vector3.Dot(Vector3.UnitY, n), -1f, 1f);
        if (dot > 0.9999f) return Vector3.Zero;
        if (dot < -0.9999f) return new Vector3(180f, 0f, 0f);

        var axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, n));
        var angle = MathF.Acos(dot);
        var q = Quaternion.FromAxisAngle(axis, angle);
        var euler = q.ToEulerAngles();
        return new Vector3(
            MathHelper.RadiansToDegrees(euler.X),
            MathHelper.RadiansToDegrees(euler.Y),
            MathHelper.RadiansToDegrees(euler.Z));
    }
}
