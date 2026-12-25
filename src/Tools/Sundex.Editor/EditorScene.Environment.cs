using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Environment authoring: time, season, weather, sky, haze, exposure and bloom.
public sealed partial class EditorScene
{
    private void WireEnvironmentCallbacks()
    {
        _state.OnEnvironmentChanged = ApplyEnvironmentFromUi;
        _state.OnCycleWeather = () => EditEnvironment(ActiveLevel.Environment with
        {
            Weather = (WeatherMode)(((int)ActiveLevel.Environment.Weather + 1) % 6)
        });
        _state.OnCycleTonemapper = () => EditEnvironment(ActiveLevel.Environment with
        {
            Tonemapper = (Tonemapper)(((int)ActiveLevel.Environment.Tonemapper + 1) % 4)
        });
        _state.OnToggleDayPlay = () =>
        {
            var playing = !_state.DayPlaying.Peek;
            _state.DayPlaying.Value = playing;
            var speed = playing ? (float)Math.Clamp(_state.DayLengthMinutes.Peek, 0.25, 1440.0) : 0f;
            EditEnvironment(ActiveLevel.Environment with { DayLengthMinutes = speed });
        };
        _state.OnSetTimePreset = hour =>
        {
            _state.TimeOfDay.Value = hour;
            EditEnvironment(ActiveLevel.Environment with { Time = (float)hour });
        };
        _state.OnSetSeasonPreset = season =>
        {
            _state.Season.Value = season;
            EditEnvironment(ActiveLevel.Environment with { Season = Seasons.Wrap((float)season) });
        };
        _state.OnSetSkyPreset = preset =>
        {
            EditEnvironment(WithSky(ActiveLevel.Environment, preset));
            _renderer.ResetTemporalHistory();
        };
        _state.OnResetMoonPhaseAuto = () =>
        {
            _state.MoonAgeAuto.Value = true;
            EditEnvironment(ActiveLevel.Environment with { MoonAge = null });
        };
    }

    private static LevelEnvironment WithSky(LevelEnvironment environment, string preset)
    {
        var (coverage, density, shadow) = preset switch
        {
            "Partly cloudy" => (0.56f, 0.92f, 0.52f),
            "Dramatic cumulus" => (0.68f, 1.15f, 0.65f),
            "Overcast" => (0.84f, 1.25f, 0.72f),
            "Clear sky" => (0.0f, 0.80f, 0.0f),
            _ => (environment.CloudCoverage, environment.CloudDensity, environment.CloudShadowStrength)
        };
        return environment with { CloudCoverage = coverage, CloudDensity = density, CloudShadowStrength = shadow };
    }

    private void EditEnvironment(LevelEnvironment after)
    {
        var before = ActiveLevel.Environment;
        if (after == before) return;
        ActiveLevel.Environment = after;
        _runtime.ApplyEnvironment();
        _state.SyncEnvironmentFromLevel(ActiveLevel, _runtime.DayNight);
        RefreshGraphicsUi();
        _undo.Push(new EnvironmentEditCommand(_runtime, before, after, () =>
        {
            _state.SyncEnvironmentFromLevel(ActiveLevel, _runtime.DayNight);
            RefreshGraphicsUi();
        }));
        SyncUndoAndChunksUi();
    }

    private static LevelEnvironment Clamped(LevelEnvironment e) => e with
    {
        Time = Math.Clamp(e.Time, 0f, 23.999f),
        Season = Seasons.Wrap(e.Season),
        Year = Math.Clamp(e.Year, 1900, 2200),
        DayLengthMinutes = e.DayLengthMinutes <= 0f ? 0f : Math.Clamp(e.DayLengthMinutes, 0.25f, 1440f),
        MoonAge = e.MoonAge is { } age ? Math.Clamp(age, 0f, Ephemeris.SynodicMonth - 0.01f) : null,
        NightSkyBrightness = Math.Clamp(e.NightSkyBrightness, 0f, 2f),
        PrecipitationAmount = Math.Clamp(e.PrecipitationAmount, 0f, 1f),
        FallingLeafAmount = Math.Clamp(e.FallingLeafAmount, 0f, 1f),
        WindStrength = Math.Clamp(e.WindStrength, 0f, 5f),
        HazeDensity = Math.Clamp(e.HazeDensity, 0f, 0.05f),
        HazeHeightFalloff = Math.Clamp(e.HazeHeightFalloff, 0.001f, 1f),
        CloudCoverage = Math.Clamp(e.CloudCoverage, 0f, 1f),
        CloudDensity = Math.Clamp(e.CloudDensity, 0f, 2f),
        CloudShadowStrength = Math.Clamp(e.CloudShadowStrength, 0f, 1f),
        SkyIntensity = Math.Clamp(e.SkyIntensity, 0.25f, 2f),
        MieAnisotropy = Math.Clamp(e.MieAnisotropy, 0.6f, 0.9f),
        ExposureEv = Math.Clamp(e.ExposureEv, -2f, 2f),
        BloomIntensity = Math.Clamp(e.BloomIntensity, 0f, 2f),
        BloomThreshold = Math.Clamp(e.BloomThreshold, 0.5f, 4f)
    };

    private void ApplyEnvironmentFromUi() => EditEnvironment(Clamped(ActiveLevel.Environment with
    {
        Time = (float)_state.TimeOfDay.Peek,
        Season = (float)_state.Season.Peek,
        Year = (int)Math.Round(_state.EnvYear.Peek ?? ActiveLevel.Environment.Year),
        DayLengthMinutes = _state.DayPlaying.Peek ? (float)Math.Max(0.25, _state.DayLengthMinutes.Peek) : 0f,
        MoonAge = _state.MoonAgeAuto.Peek ? null : (float)_state.MoonAge.Peek,
        FollowCalendar = _state.FollowCalendar.Peek,
        NightSkyBrightness = (float)_state.NightSkyBrightness.Peek,
        PrecipitationAmount = (float)_state.PrecipitationAmount.Peek,
        FallingLeafAmount = (float)_state.FallingLeafAmount.Peek,
        WindDirectionDeg = (float)_state.WindDirectionDeg.Peek,
        WindStrength = (float)_state.WindStrength.Peek,
        HazeDensity = (float)_state.HazeDensity.Peek,
        HazeHeightFalloff = (float)_state.HazeHeightFalloff.Peek,
        CloudCoverage = (float)_state.CloudCoverage.Peek,
        CloudDensity = (float)_state.CloudDensity.Peek,
        CloudShadowStrength = (float)_state.CloudShadowStrength.Peek,
        SkyIntensity = (float)_state.SkyIntensity.Peek,
        MieAnisotropy = (float)_state.MieAnisotropy.Peek,
        AutoExposure = _state.AutoExposure.Peek,
        ExposureEv = (float)_state.ExposureEv.Peek,
        NightVision = _state.NightVision.Peek,
        BloomIntensity = (float)_state.BloomIntensity.Peek,
        BloomThreshold = (float)_state.BloomThreshold.Peek
    }));
}
