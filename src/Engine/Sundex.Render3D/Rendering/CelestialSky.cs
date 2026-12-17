using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>
///     The sun, moon, planets and stars that light and fill the sky. Directions are the way the light travels.
///     Radiances are colour × intensity above the atmosphere: the sky applies its own transmittance and horizon fade.
/// </summary>
/// <param name="SunDirection">The way sunlight travels, towards the ground at day.</param>
/// <param name="SunRadiance">The sun's colour × intensity.</param>
/// <param name="MoonDirection">The way moonlight travels.</param>
/// <param name="MoonRadiance">The moon's colour × intensity at its current phase.</param>
/// <param name="StarRotation">
///     J2000 equatorial to world. Its rows are the world directions of the equatorial x (the March equinox),
///     y and z (the north celestial pole) axes, so a direction transforms as a row vector.
/// </param>
/// <param name="Planets">Planets, drawn as stars that don't twinkle.</param>
/// <param name="NightSkyBrightness">Scale on the stars, planets and Milky Way; 0 hides them.</param>
public readonly record struct CelestialSky(
    Vector3 SunDirection, Vector3 SunRadiance,
    Vector3 MoonDirection, Vector3 MoonRadiance,
    Matrix3 StarRotation,
    IReadOnlyList<SkyPoint>? Planets = null,
    float NightSkyBrightness = 1f)
{
    // Zenith optical depth from r3d_atmosphere.slang: each extinction coefficient times its scale height,
    // and ozone's 30 km tent profile, whose integral is 15 km.
    private static readonly Vector3 ZenithOpticalDepth =
        new Vector3(5.802e-3f, 13.558e-3f, 33.100e-3f) * 8f
        + new Vector3(4.440e-3f) * 1.2f
        + new Vector3(0.650e-3f, 1.881e-3f, 0.085e-3f) * 15f;

    /// <summary>
    ///     The share of light per channel that crosses the atmosphere from a body in direction
    ///     <paramref name="towardBody" /> to the ground, with Kasten and Young's air mass. Bodies below the
    ///     horizon take the horizon's value.
    /// </summary>
    public static Vector3 Transmittance(Vector3 towardBody)
    {
        var altitude = MathF.Asin(Math.Clamp(towardBody.Normalized().Y, 0f, 1f));
        var airMass = 1f / (MathF.Sin(altitude) + 0.50572f * MathF.Pow(MathHelper.RadiansToDegrees(altitude) + 6.07995f, -1.6364f));
        return new Vector3(MathF.Exp(-ZenithOpticalDepth.X * airMass), MathF.Exp(-ZenithOpticalDepth.Y * airMass),
            MathF.Exp(-ZenithOpticalDepth.Z * airMass));
    }
}

/// <summary>A point of light on the sky.</summary>
/// <param name="Equatorial">Unit J2000 equatorial direction.</param>
/// <param name="Magnitude">Visual (V) magnitude.</param>
/// <param name="ColorIndex">B−V colour index.</param>
public readonly record struct SkyPoint(Vector3 Equatorial, float Magnitude, float ColorIndex);
