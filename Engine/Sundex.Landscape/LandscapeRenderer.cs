using Sundex.Engine.Renderer;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Landscape;

/// <summary>Creates renderers with the settings the landscape is authored for.</summary>
public static class LandscapeRenderer
{
    public static ReferenceRenderer3D Create(IGraphicsDevice device)
    {
        var renderer = new ReferenceRenderer3D(device)
        {
            Samples = 4,
            Tonemapper = Tonemapper.TonyMcMapface,
            LastCascadeFadeFraction = 0.18f,
            LastCascadePlaneBiasMeters = 0.50f,
            CloudShadowContrast = 0.85f,
            // Night is authored about 4.5 EV under day; auto exposure lifts it part way, and rod vision tints it.
            AutoExposure = true,
            AutoExposureStrength = DayNight.ExposureStrength,
            NightVision = DayNight.RodRange
        };
        if (SundexEnvironment.RtGi is null)
            renderer.RtGiQuality = renderer.SupportsRayTracing ? RtGiQuality.FinalGatherHalfRes : RtGiQuality.Off;

        // Tune aerial haze for 10+ km mountain/valley depth layering.
        renderer.Atmosphere.HazeDensity = 0.00024f;
        renderer.Atmosphere.HazeHeightFalloff = 0.0095f;
        renderer.Atmosphere.HazeBaseHeight = -15f;
        return renderer;
    }
}
