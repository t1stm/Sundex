using OpenTK.Mathematics;
using Sundex.Render3D;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     The clock, the calendar and the light from the sky. The key light, the scene's one shadowed directional
///     light, is the sun by day and the moon by night. It swaps when the sun is 3.4° under the horizon, where
///     neither gives any light, so shadows, GI and clouds see no jump.
/// </summary>
public sealed class DayNight
{
    /// <summary>The sun above the atmosphere: the high-sun key light the day look was tuned with.</summary>
    private static readonly Vector3 SunTop = new Vector3(1.0f, 0.95f, 0.87f) * 4f;

    /// <summary>The full moon above the atmosphere, 4.5 EV under the sun. The blue is perceptual, not physical.</summary>
    private static readonly Vector3 FullMoonTop = new Vector3(0.62f, 0.74f, 1.0f) * 0.15f;

    /// <summary>The air the key lights shine through at 60° up, where they equal their tops.</summary>
    private static readonly Vector3 TuningAir =
        CelestialSky.Transmittance(new Vector3(0, MathF.Sin(MathF.PI / 3), 0.5f));

    /// <summary>Where the sun's light leaves the clouds and the key light swaps to the moon: 3.4° under the horizon.</summary>
    private const float KeySwapY = -0.06f;

    private float _lastSeason = float.NaN;

    /// <summary>Scene luminances where rod vision starts and where it takes over, for the renderer's night vision.</summary>
    public static readonly Vector2 RodRange = new(0.03f, 0.003f);

    /// <summary>The share of a brightness change auto exposure cancels, so a full-moon night sits about 2.5 EV under day.</summary>
    public const float ExposureStrength = 0.45f;

    /// <summary>The same share by day for what lies in deep shade, such as a room, where eyes adapt fully.</summary>
    public const float DeepShadeExposureStrength = 0.9f;

    /// <summary>The highest EV auto exposure applies by day, which a room with small windows needs.</summary>
    public const float MaxDayExposureEv = 9.5f;

    /// <summary>The highest EV auto exposure applies at night.</summary>
    public const float MaxNightExposureEv = 6f;

    /// <summary>Apparent solar time in hours, in [0, 24).</summary>
    public float TimeOfDay { get; set; } = 16f + 50f / 60f;

    /// <summary>Real minutes per game day; 0 pauses the clock.</summary>
    public float DayLengthMinutes { get; set; } = 24f;

    /// <summary>Days since new moon, in [0, 29.53).</summary>
    public float MoonAge { get; set; }

    /// <summary>The year whose December solstice is season 0. It sets where the planets are.</summary>
    public int Year { get; set; } = 2027;

    /// <summary>Advances the season by a day's share each midnight, so the year turns.</summary>
    public bool FollowCalendar { get; set; } = true;

    /// <summary>Scale on the stars, planets and Milky Way.</summary>
    public float NightSkyBrightness { get; set; } = 1f;

    /// <summary>This frame's sky.</summary>
    public Ephemeris.Sky Sky { get; private set; }

    /// <summary>Whether the moon is the key light; it is between the swap and sunrise even while it's down.</summary>
    public bool KeyIsMoon { get; private set; }

    /// <summary>Advances the clock by real time plus <paramref name="scrubHours" />, then lights the scene for it.</summary>
    public void Update(float dt, float scrubHours, World world, LightTable lights, AtmosphereSettings atmosphere)
    {
        var hours = scrubHours + (DayLengthMinutes > 0 ? dt * 24f / (DayLengthMinutes * 60f) : 0f);
        MoonAge = Wrap(MoonAge + hours / 24f, Ephemeris.SynodicMonth);
        TimeOfDay += hours;
        // The time of day already moves the date within a day, so the calendar steps at midnight.
        var midnights = (int)MathF.Floor(TimeOfDay / 24f);
        TimeOfDay -= midnights * 24f;
        if (FollowCalendar && midnights != 0) world.Season += midnights * 4f / (float)Ephemeris.TropicalYear;

        // The season wraps from the calendar or the season keys; a jump between seasons isn't a new year.
        if (_lastSeason > 3.5f && world.Season < 0.5f) Year++;
        else if (_lastSeason < 0.5f && world.Season > 3.5f) Year--;
        _lastSeason = world.Season;

        var sky = Ephemeris.At(Year, world.Season, TimeOfDay, MoonAge);
        Sky = sky;

        // Allen's phase law, with the opposition surge, on the phase angle at the moon in degrees.
        var phase = 180f - MathHelper.RadiansToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(sky.TowardSun, sky.TowardMoon), -1f, 1f)));
        var moonTop = FullMoonTop * MathF.Pow(10f, -0.4f * (0.026f * phase + 4e-9f * phase * phase * phase * phase));

        var sunAltitude = Ephemeris.Altitude(sky.TowardSun);
        Vector3 key;
        KeyIsMoon = sky.TowardSun.Y <= KeySwapY;
        if (!KeyIsMoon)
        {
            lights.SunDirection = -sky.TowardSun;
            key = SunTop * Air(sky.TowardSun) * SmoothStep(-0.6f, 2f, sunAltitude);
        }
        else
        {
            lights.SunDirection = -sky.TowardMoon;
            key = moonTop * Air(sky.TowardMoon) * SmoothStep(-0.6f, 2f, Ephemeris.Altitude(sky.TowardMoon))
                  * SmoothStep(-3.44f, -10f, sunAltitude);
        }

        var intensity = MathF.Max(key.X, MathF.Max(key.Y, key.Z));
        lights.SunIntensity = intensity;
        if (intensity > 0f) lights.SunColor = key / intensity;

        atmosphere.Celestial = new CelestialSky(-sky.TowardSun, SunTop, -sky.TowardMoon, moonTop, sky.StarRotation,
            sky.Planets, NightSkyBrightness);
    }

    /// <summary>The share of a body's light that reaches the ground, relative to the tuning altitude.</summary>
    private static Vector3 Air(Vector3 towardBody) => CelestialSky.Transmittance(towardBody) / TuningAir;

    private static float Wrap(float value, float period) => value - period * MathF.Floor(value / period);

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
