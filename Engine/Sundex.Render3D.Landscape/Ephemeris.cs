using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     Where the sun, moon, planets and stars stand over the forest at a date and time. Low precision but
///     self-consistent: the sun and planets follow Paul Schlyter's orbital elements
///     (stjarnhimlen.se/comp/ppcomp.html), the moon sits on the ecliptic at an angle from the sun set by its age,
///     and everything shares one J2000 equatorial frame that turns with local sidereal time. The clock is apparent
///     solar time, so the sun always crosses the meridian at 12:00. Precession, nutation, lunar perturbations and
///     inclination, libration and refraction are left out.
/// </summary>
/// <remarks>The world frame is −Z = north, +X = east and +Y = up.</remarks>
public static class Ephemeris
{
    public const float LatitudeDeg = 46f;
    public const float SynodicMonth = 29.53f;
    public const double TropicalYear = 365.2422;

    private const double Obliquity = 23.4393 * Math.PI / 180;

    // Schlyter's day number, which his elements run on, is 0 at 2000 Jan 0.0 UT. The December 1999 solstice fell
    // on 22 Dec at 07:44 UT, and a new moon on 6 Jan 2000 at 18:14 UT.
    private const double Solstice1999 = -8.678;
    private const double NewMoon2000 = 6.760;

    /// <summary>The planets' B−V colour indices, in <see cref="Planet" /> order.</summary>
    private static readonly float[] ColorIndices = [0.93f, 0.82f, 1.36f, 0.83f, 1.04f];

    /// <summary>The bodies' directions in world space, and the J2000 equatorial to world rotation.</summary>
    /// <param name="Planets">Mercury, Venus, Mars, Jupiter and Saturn.</param>
    public readonly record struct Sky(Vector3 TowardSun, Vector3 TowardMoon, Matrix3 StarRotation, SkyPoint[] Planets);

    private enum Planet { Mercury, Venus, Mars, Jupiter, Saturn }

    /// <summary>
    ///     Schlyter's day number for a year, a season in [0, 4) and a time of day in hours. Season 0 is the
    ///     December solstice that starts <paramref name="year" />.
    /// </summary>
    public static double Day(int year, float season, float timeOfDay) =>
        Solstice1999 + TropicalYear * (year - 2000) + season * TropicalYear / 4 + (timeOfDay - 12) / 24;

    /// <summary>The real moon's age in days on <paramref name="day" />.</summary>
    public static float MoonAgeOn(double day) => (float)Wrap(day - NewMoon2000, 29.530589);

    public static Sky At(int year, float season, float timeOfDay, float moonAge)
    {
        var day = Day(year, season, timeOfDay);
        var (sunLon, sunDistance) = Sun(day);
        var sunEquatorial = FromEcliptic(sunLon, 0);

        // The sun's hour angle is the clock, so local sidereal time is its right ascension plus that.
        var hourAngle = (timeOfDay - 12) * Math.PI / 12;
        var siderealTime = Math.Atan2(sunEquatorial.Y, sunEquatorial.X) + hourAngle;
        var rotation = StarRotation(siderealTime);

        var moonEquatorial = FromEcliptic(sunLon + 2 * Math.PI * moonAge / SynodicMonth, 0);
        var sunGeocentric = new Vector3d(Math.Cos(sunLon), Math.Sin(sunLon), 0) * sunDistance;
        var planets = new SkyPoint[5];
        for (var i = 0; i < planets.Length; i++)
            planets[i] = PlanetAt((Planet)i, day, sunGeocentric);

        return new Sky(sunEquatorial * rotation, moonEquatorial * rotation, rotation, planets);
    }

    /// <summary>Altitude in degrees of a world direction.</summary>
    public static float Altitude(Vector3 direction) => MathHelper.RadiansToDegrees(MathF.Asin(Math.Clamp(direction.Y, -1f, 1f)));

    /// <summary>Azimuth in degrees of a world direction, clockwise from north.</summary>
    public static float Azimuth(Vector3 direction)
    {
        var azimuth = MathHelper.RadiansToDegrees(MathF.Atan2(direction.X, -direction.Z));
        return azimuth < 0 ? azimuth + 360 : azimuth;
    }

    /// <summary>
    ///     J2000 equatorial to world at a local sidereal time in radians. Its rows are the world directions of the
    ///     equatorial axes: the March equinox, 90° east of it, and the north celestial pole.
    /// </summary>
    private static Matrix3 StarRotation(double siderealTime)
    {
        var latitude = MathHelper.DegreesToRadians(LatitudeDeg);
        var (sinLat, cosLat) = MathF.SinCos(latitude);
        // On the local meridian: the celestial equator's highest point, due east, and the pole.
        var meridian = new Vector3(0, cosLat, sinLat);
        var east = Vector3.UnitX;
        var pole = new Vector3(0, sinLat, -cosLat);
        var (sin, cos) = Math.SinCos(siderealTime);
        return new Matrix3(
            meridian * (float)cos - east * (float)sin,
            meridian * (float)sin + east * (float)cos,
            pole);
    }

    /// <summary>The sun's geocentric J2000 ecliptic longitude in radians and its distance in AU.</summary>
    private static (double Longitude, double Distance) Sun(double day)
    {
        var perihelion = Deg(282.9404 + 4.70935e-5 * day);
        var e = 0.016709 - 1.151e-9 * day;
        var anomaly = Deg(356.0470 + 0.9856002585 * day);
        var eccentric = anomaly + e * Math.Sin(anomaly) * (1 + e * Math.Cos(anomaly));
        var x = Math.Cos(eccentric) - e;
        var y = Math.Sqrt(1 - e * e) * Math.Sin(eccentric);
        return (Math.Atan2(y, x) + perihelion + ToJ2000(day), Math.Sqrt(x * x + y * y));
    }

    private static SkyPoint PlanetAt(Planet planet, double d, Vector3d sunGeocentric)
    {
        // Longitude of the ascending node, inclination, argument of perihelion, semi-major axis (AU),
        // eccentricity and mean anomaly, all in degrees.
        var (node, inclination, perihelion, a, e, anomaly) = planet switch
        {
            Planet.Mercury => (48.3313 + 3.24587e-5 * d, 7.0047 + 5.00e-8 * d, 29.1241 + 1.01444e-5 * d,
                0.387098, 0.205635 + 5.59e-10 * d, 168.6562 + 4.0923344368 * d),
            Planet.Venus => (76.6799 + 2.46590e-5 * d, 3.3946 + 2.75e-8 * d, 54.8910 + 1.38374e-5 * d,
                0.723330, 0.006773 - 1.302e-9 * d, 48.0052 + 1.6021302244 * d),
            Planet.Mars => (49.5574 + 2.11081e-5 * d, 1.8497 - 1.78e-8 * d, 286.5016 + 2.92961e-5 * d,
                1.523688, 0.093405 + 2.516e-9 * d, 18.6021 + 0.5240207766 * d),
            Planet.Jupiter => (100.4542 + 2.76854e-5 * d, 1.3030 - 1.557e-7 * d, 273.8777 + 1.64505e-5 * d,
                5.20256, 0.048498 + 4.469e-9 * d, 19.8950 + 0.0830853001 * d),
            _ => (113.6634 + 2.38980e-5 * d, 2.4886 - 1.081e-7 * d, 339.3939 + 2.97661e-5 * d,
                9.55475, 0.055546 - 9.499e-9 * d, 316.9670 + 0.0334442282 * d)
        };

        var m = Deg(anomaly);
        var eccentric = m + e * Math.Sin(m) * (1 + e * Math.Cos(m));
        for (var i = 0; i < 5; i++)
            eccentric -= (eccentric - e * Math.Sin(eccentric) - m) / (1 - e * Math.Cos(eccentric));
        var xv = a * (Math.Cos(eccentric) - e);
        var yv = a * Math.Sqrt(1 - e * e) * Math.Sin(eccentric);
        var r = Math.Sqrt(xv * xv + yv * yv);
        var u = Math.Atan2(yv, xv) + Deg(perihelion);
        var (n, i0) = (Deg(node), Deg(inclination));
        var xh = r * (Math.Cos(n) * Math.Cos(u) - Math.Sin(n) * Math.Sin(u) * Math.Cos(i0));
        var yh = r * (Math.Sin(n) * Math.Cos(u) + Math.Cos(n) * Math.Sin(u) * Math.Cos(i0));
        var zh = r * Math.Sin(u) * Math.Sin(i0);
        var lon = Math.Atan2(yh, xh);
        var lat = Math.Atan2(zh, Math.Sqrt(xh * xh + yh * yh));

        // Jupiter and Saturn pull on each other enough to move both by up to a degree.
        if (planet is Planet.Jupiter or Planet.Saturn)
        {
            var mj = 19.8950 + 0.0830853001 * d;
            var ms = 316.9670 + 0.0334442282 * d;
            if (planet == Planet.Jupiter)
            {
                lon += Deg(-0.332 * SinD(2 * mj - 5 * ms - 67.6) - 0.056 * SinD(2 * mj - 2 * ms + 21)
                           + 0.042 * SinD(3 * mj - 5 * ms + 21) - 0.036 * SinD(mj - 2 * ms)
                           + 0.022 * CosD(mj - ms) + 0.023 * SinD(2 * mj - 3 * ms + 52)
                           - 0.016 * SinD(mj - 5 * ms - 69));
            }
            else
            {
                lon += Deg(0.812 * SinD(2 * mj - 5 * ms - 67.6) - 0.229 * CosD(2 * mj - 4 * ms - 2)
                           + 0.119 * SinD(mj - 2 * ms - 3) + 0.046 * SinD(2 * mj - 6 * ms - 69)
                           + 0.014 * SinD(mj - 3 * ms + 32));
                lat += Deg(-0.020 * CosD(2 * mj - 4 * ms - 2) + 0.018 * SinD(2 * mj - 6 * ms - 49));
            }
        }

        lon += ToJ2000(d);
        var heliocentric = new Vector3d(Math.Cos(lon) * Math.Cos(lat), Math.Sin(lon) * Math.Cos(lat), Math.Sin(lat)) * r;
        var geocentric = heliocentric + sunGeocentric;
        var distance = geocentric.Length;
        var sunDistance = sunGeocentric.Length;

        // Phase angle at the planet, between the sun and the Earth, in degrees.
        var phase = MathHelper.RadiansToDegrees(Math.Acos(Math.Clamp(
            (r * r + distance * distance - sunDistance * sunDistance) / (2 * r * distance), -1, 1)));
        var magnitude = 5 * Math.Log10(r * distance) + planet switch
        {
            Planet.Mercury => -0.36 + 0.027 * phase + 2.2e-13 * Math.Pow(phase, 6),
            Planet.Venus => -4.34 + 0.013 * phase + 4.2e-7 * phase * phase * phase,
            Planet.Mars => -1.51 + 0.016 * phase,
            Planet.Jupiter => -9.25 + 0.014 * phase,
            _ => -9.0 + 0.044 * phase + RingMagnitude(geocentric)
        };

        var geoLon = Math.Atan2(geocentric.Y, geocentric.X);
        var geoLat = Math.Asin(geocentric.Z / distance);
        return new SkyPoint(FromEcliptic(geoLon, geoLat), (float)magnitude, ColorIndices[(int)planet]);
    }

    /// <summary>Saturn's rings brighten it by up to 2.6 magnitudes as they open towards the Earth.</summary>
    private static double RingMagnitude(Vector3d geocentric)
    {
        var lon = Math.Atan2(geocentric.Y, geocentric.X);
        var lat = Math.Asin(geocentric.Z / geocentric.Length);
        // The ring plane's inclination to the ecliptic and its ascending node.
        var (ir, nr) = (Deg(28.06), Deg(169.51));
        var b = Math.Asin(Math.Sin(lat) * Math.Cos(ir) - Math.Cos(lat) * Math.Sin(ir) * Math.Sin(lon - nr));
        var sinB = Math.Sin(Math.Abs(b));
        return -2.6 * sinB + 1.2 * sinB * sinB;
    }

    /// <summary>A unit J2000 equatorial direction from J2000 ecliptic longitude and latitude in radians.</summary>
    private static Vector3 FromEcliptic(double lon, double lat)
    {
        var x = Math.Cos(lat) * Math.Cos(lon);
        var y = Math.Cos(lat) * Math.Sin(lon);
        var z = Math.Sin(lat);
        return new Vector3((float)x, (float)(y * Math.Cos(Obliquity) - z * Math.Sin(Obliquity)),
            (float)(y * Math.Sin(Obliquity) + z * Math.Cos(Obliquity)));
    }

    // Schlyter's longitudes are for the equinox of date; this turns them back to J2000's.
    private static double ToJ2000(double day) => Deg(-3.82394e-5 * day);

    private static double Deg(double degrees) => degrees * Math.PI / 180;
    private static double SinD(double degrees) => Math.Sin(Deg(degrees));
    private static double CosD(double degrees) => Math.Cos(Deg(degrees));
    private static double Wrap(double value, double period) => value - period * Math.Floor(value / period);

    private static float AngleDeg(Vector3 a, Vector3 b) =>
        MathHelper.RadiansToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(a.Normalized(), b.Normalized()), -1f, 1f)));

    /// <summary>Asserts the sky against known events and limits. Debug builds run it once at startup.</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    public static void SelfCheck()
    {
        static void Check(bool condition, string what) => System.Diagnostics.Debug.Assert(condition, "Ephemeris: " + what);

        var solstice = At(2027, Seasons.Summer, 12, 0);
        Check(MathF.Abs(Altitude(solstice.TowardSun) - (90 - LatitudeDeg + 23.44f)) < 0.1f,
            $"summer solstice noon sun at {Altitude(solstice.TowardSun):F2}°, not 67.44°");

        // Find the March equinox, when the sun's declination crosses zero, then look at it at 06:00.
        float lo = 0.8f, hi = 1.2f;
        for (var i = 0; i < 40; i++)
        {
            var mid = (lo + hi) / 2;
            var declination = Vector3.Dot(At(2027, mid, 6, 0).TowardSun, At(2027, mid, 6, 0).StarRotation.Row2);
            if (declination < 0) lo = mid;
            else hi = mid;
        }
        var sunrise = At(2027, lo, 6, 0).TowardSun;
        Check(MathF.Abs(Altitude(sunrise)) < 0.1f && MathF.Abs(Azimuth(sunrise) - 90) < 0.1f,
            $"equinox sun at 06:00 is at {Altitude(sunrise):F2}° altitude, {Azimuth(sunrise):F2}° azimuth");

        var winterMoon = At(2027, Seasons.Winter, 0, SynodicMonth / 2).TowardMoon;
        var summerMoon = At(2027, Seasons.Summer, 0, SynodicMonth / 2).TowardMoon;
        Check(MathF.Abs(Azimuth(winterMoon) - 180) < 1 && MathF.Abs(Azimuth(summerMoon) - 180) < 1,
            "a full moon at midnight isn't due south");
        Check(Altitude(winterMoon) > Altitude(summerMoon) + 40, "the winter full moon isn't higher than the summer one");

        foreach (var hour in (float[])[0, 7, 13, 19])
        {
            var pole = At(2027, 1.3f, hour, 0).StarRotation.Row2;
            Check(MathF.Abs(Altitude(pole) - LatitudeDeg) < 0.01f && MathF.Abs(pole.X) < 1e-4f && pole.Z < 0,
                $"the celestial pole isn't due north at {LatitudeDeg}° at {hour}:00");
        }

        // The great conjunction of 21 December 2020 brought Jupiter and Saturn within 0.1°.
        var conjunction = At(2021, 0, 18, 0).Planets;
        var separation = AngleDeg(conjunction[(int)Planet.Jupiter].Equatorial, conjunction[(int)Planet.Saturn].Equatorial);
        Check(separation < 0.3f, $"Jupiter and Saturn are {separation:F2}° apart at the 2020 great conjunction");

        var venusFarthest = 0f;
        for (var season = 0f; season < 4; season += 0.01f)
        {
            var sky = At(2027, season, 12, 0);
            var sunEquatorial = sky.TowardSun * sky.StarRotation.Inverted();
            venusFarthest = MathF.Max(venusFarthest, AngleDeg(sky.Planets[(int)Planet.Venus].Equatorial, sunEquatorial));
        }
        Check(venusFarthest is > 20 and < 47.8f, $"Venus strays {venusFarthest:F1}° from the sun");
    }
}
