using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelLightTests
{
    [Fact]
    public void Light_NightOnly_And_TimeCurve_ToggleAcrossDayNightCycle()
    {
        var world = new World(1337);
        var dayNight = new DayNight { DayLengthMinutes = 0f, Year = 2027 };
        var lights = new LightTable();
        var atmo = new AtmosphereSettings();

        var streetlamp = new LevelLight
        {
            Name = "Streetlamp",
            Intensity = 20f,
            Radius = 18f,
            NightOnly = true
        };
        var timedLight = new LevelLight
        {
            Name = "NightShop",
            Intensity = 15f,
            Radius = 12f,
            TimeCurve = new LightTimeCurve(19.5f, 5.5f, 0.5f)
        };

        // High noon in summer: sun is high -> nightOnly and overnight timeCurve are completely off.
        world.Season = Seasons.Summer;
        dayNight.TimeOfDay = 12.0f;
        dayNight.Update(0f, 0f, world, lights, atmo);
        var noonSunAlt = Ephemeris.Altitude(dayNight.Sky.TowardSun);
        Assert.True(noonSunAlt > 20f);
        Assert.Equal(0f, streetlamp.EvaluateIntensity(dayNight.TimeOfDay, noonSunAlt));
        Assert.Equal(0f, timedLight.EvaluateIntensity(dayNight.TimeOfDay, noonSunAlt));

        // Midnight: sun is well below horizon -> both lights are at full intensity.
        dayNight.TimeOfDay = 0.0f;
        dayNight.Update(0f, 0f, world, lights, atmo);
        var midnightSunAlt = Ephemeris.Altitude(dayNight.Sky.TowardSun);
        Assert.True(dayNight.KeyIsMoon);
        Assert.True(midnightSunAlt < -3.5f);
        Assert.Equal(20f, streetlamp.EvaluateIntensity(dayNight.TimeOfDay, midnightSunAlt), 3);
        Assert.Equal(15f, timedLight.EvaluateIntensity(dayNight.TimeOfDay, midnightSunAlt), 3);

        // Verify Kelvin color temperature presets produce warm candle vs neutral daylight.
        var candle = LevelLight.KelvinToLinearRgb(LevelLight.CandleKelvin);
        var daylight = LevelLight.KelvinToLinearRgb(LevelLight.DaylightKelvin);
        Assert.True(candle.X > candle.Y && candle.Y > candle.Z);
        Assert.True(MathF.Abs(daylight.X - daylight.Z) < 0.15f);
    }
}
