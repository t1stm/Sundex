using Sundex.Engine.Renderer;
using Sundex.Reactive;
using Sundex.Render3D;

namespace Sundex.Render3D.Landscape;

/// <summary>Creates renderers with the settings the landscape is authored for.</summary>
public static class LandscapeRenderer
{
    /// <summary>The height the haze is thickest at over generated ground.</summary>
    internal const float HazeBaseHeight = -15f;

    public static ReferenceRenderer3D Create(IGraphicsDevice device, ReferenceRenderer3D? sharesMeshesWith = null)
    {
        var renderer = new ReferenceRenderer3D(device, sharesMeshesWith)
        {
            Samples = 4,
            Tonemapper = Tonemapper.TonyMcMapface,
            LastCascadeFadeFraction = 0.18f,
            LastCascadePlaneBiasMeters = 0.50f,
            CloudShadowContrast = 0.85f,
            // Night is authored about 4.5 EV under day; auto exposure lifts it part way, and rod vision tints it.
            AutoExposure = true,
            AutoExposureStrength = DayNight.ExposureStrength,
            NightVision = DayNight.RodRange,
            // GpuTrees culls its forward pass by the depth prepass. Two-phase culling measured about even here: the
            // tree records the depth prepass leaves out cost about what retesting them in the late prepass costs.
            CustomOcclusionCulling = CustomOcclusion.Forward,
            // GpuTrees leaves out of the near cascades the trees whose shadows the camera can't see.
            ShadowReceiverCulling = true,
            SkyReflections = true,
            ContactShadows = true
            // ShadowTiles measured even here: the forest's dappled light leaves few tiles fully lit or shadowed.
        };
        if (SundexEnvironment.RtGi is null)
            renderer.RtGiQuality = renderer.SupportsRayTracing ? RtGiQuality.FinalGatherHalfRes : RtGiQuality.Off;

        // Tune aerial haze for 10+ km mountain/valley depth layering.
        renderer.Atmosphere.HazeDensity = 0.00024f;
        renderer.Atmosphere.HazeHeightFalloff = 0.0095f;
        renderer.Atmosphere.HazeBaseHeight = HazeBaseHeight;
        return renderer;
    }
}
