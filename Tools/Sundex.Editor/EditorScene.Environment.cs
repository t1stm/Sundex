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
            var (coverage, density, shadow) = preset switch
            {
                "Partly cloudy" => (0.56f, 0.92f, 0.52f),
                "Dramatic cumulus" => (0.68f, 1.15f, 0.65f),
                "Overcast" => (0.84f, 1.25f, 0.72f),
                "Clear sky" => (0.0f, 0.80f, 0.0f),
                _ => (ActiveLevel.Environment.CloudCoverage, ActiveLevel.Environment.CloudDensity, ActiveLevel.Environment.CloudShadowStrength)
            };
            EditEnvironment(ActiveLevel.Environment with
            {
                CloudCoverage = coverage,
                CloudDensity = density,
                CloudShadowStrength = shadow
            });
            _renderer.ResetTemporalHistory();
        };
        _state.OnResetMoonPhaseAuto = () =>
        {
            _state.MoonAgeAuto.Value = true;
            EditEnvironment(ActiveLevel.Environment with { MoonAge = null });
        };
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

    private void ApplyEnvironmentFromUi()
    {
        var dayLen = _state.DayPlaying.Peek ? (float)Math.Clamp(_state.DayLengthMinutes.Peek, 0.25, 1440.0) : 0f;
        var year = Math.Clamp((int)Math.Round(_state.EnvYear.Peek ?? ActiveLevel.Environment.Year), 1900, 2200);
        float? moonAge = _state.MoonAgeAuto.Peek
            ? null
            : Math.Clamp((float)_state.MoonAge.Peek, 0f, Ephemeris.SynodicMonth - 0.01f);
        EditEnvironment(ActiveLevel.Environment with
        {
            Time = (float)Math.Clamp(_state.TimeOfDay.Peek, 0.0, 23.999),
            Season = Seasons.Wrap((float)_state.Season.Peek),
            Year = year,
            DayLengthMinutes = dayLen,
            MoonAge = moonAge,
            FollowCalendar = _state.FollowCalendar.Peek,
            NightSkyBrightness = (float)Math.Clamp(_state.NightSkyBrightness.Peek, 0.0, 2.0),
            PrecipitationAmount = (float)Math.Clamp(_state.PrecipitationAmount.Peek, 0.0, 1.0),
            FallingLeafAmount = (float)Math.Clamp(_state.FallingLeafAmount.Peek, 0.0, 1.0),
            WindDirectionDeg = (float)_state.WindDirectionDeg.Peek,
            WindStrength = (float)Math.Clamp(_state.WindStrength.Peek, 0.0, 5.0),
            HazeDensity = (float)Math.Clamp(_state.HazeDensity.Peek, 0.0, 0.05),
            HazeHeightFalloff = (float)Math.Clamp(_state.HazeHeightFalloff.Peek, 0.001, 1.0),
            CloudCoverage = (float)Math.Clamp(_state.CloudCoverage.Peek, 0.0, 1.0),
            CloudDensity = (float)Math.Clamp(_state.CloudDensity.Peek, 0.0, 2.0),
            CloudShadowStrength = (float)Math.Clamp(_state.CloudShadowStrength.Peek, 0.0, 1.0),
            SkyIntensity = (float)Math.Clamp(_state.SkyIntensity.Peek, 0.25, 2.0),
            MieAnisotropy = (float)Math.Clamp(_state.MieAnisotropy.Peek, 0.6, 0.9),
            AutoExposure = _state.AutoExposure.Peek,
            ExposureEv = (float)Math.Clamp(_state.ExposureEv.Peek, -2.0, 2.0),
            NightVision = _state.NightVision.Peek,
            BloomIntensity = (float)Math.Clamp(_state.BloomIntensity.Peek, 0.0, 2.0),
            BloomThreshold = (float)Math.Clamp(_state.BloomThreshold.Peek, 0.5, 4.0)
        });
    }
}
