using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     A placed interior reflection + L2 SH irradiance probe volume in a <see cref="Level" /> (<c>probes[]</c>).
///     Baked cubemaps are saved under <c>Assets/Probes/&lt;id&gt;.ktx2</c>.
/// </summary>
public sealed record LevelProbe
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Reflection Probe";
    public Vector3 Position { get; init; }

    /// <summary>Euler degrees [X, Y, Z] applied Rx * Ry * Rz.</summary>
    public Vector3 Rotation { get; init; }

    /// <summary>Influence box half-extents in meters (or sphere radius via max component when <see cref="IsSphere" />).</summary>
    public Vector3 HalfExtents { get; init; } = new(6f, 4f, 6f);

    public float BlendDistance { get; init; } = 1.0f;
    public uint Priority { get; init; }
    public float Intensity { get; init; } = 1.0f;
    public bool IsSphere { get; init; }
    public bool Enabled { get; init; } = true;

    /// <summary>Relative asset path to the baked 6-face KTX2 cubemap (e.g. <c>Assets/Probes/&lt;id&gt;.ktx2</c>).</summary>
    public string CubemapPath { get; init; } = "";

    /// <summary>Optional 27-float baked L2 Spherical Harmonics irradiance/pi coefficients.</summary>
    public float[]? ShCoefficients { get; init; }

    public Quaternion BuildRotation() =>
        Quaternion.FromEulerAngles(
            MathHelper.DegreesToRadians(Rotation.X),
            MathHelper.DegreesToRadians(Rotation.Y),
            MathHelper.DegreesToRadians(Rotation.Z));

    public string DefaultCubemapPath => $"Assets/Probes/{Id:N}.ktx2";
}
