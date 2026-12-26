using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>
///     Physical sky scattering, volumetric cloud layer, projected cloud shadows, and aerial perspective
///     parameters for <see cref="ReferenceRenderer3D" />.
/// </summary>
public sealed class AtmosphereSettings
{
    /// <summary>Enables the physical Rayleigh/Mie sky, volumetric clouds, cloud shadows, and aerial haze.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Macro cloud coverage in [0, 1] (0 = clear sky, ~0.52 = partly cloudy, ~0.82 = overcast).</summary>
    public float CloudCoverage { get; set; } = 0.54f;

    /// <summary>Optical density multiplier for volumetric cumulus clouds.</summary>
    public float CloudDensity { get; set; } = 0.90f;

    /// <summary>Bottom altitude of the volumetric cloud shell in metres above Y = 0.</summary>
    public float CloudAltitude { get; set; } = 1400f;

    /// <summary>Vertical thickness of the volumetric cloud layer in metres.</summary>
    public float CloudThickness { get; set; } = 2200f;

    /// <summary>How many samples a pixel's view through the clouds takes, 30 or fewer. Fewer are faster and grainier.</summary>
    public int CloudSteps { get; set; } = 30;

    /// <summary>
    ///     Traces one in four of the clouds' pixels each frame and moves the others from the last frame. Much faster, and a
    ///     change in the clouds takes four times as long to settle.
    /// </summary>
    public bool CloudQuarterRate { get; set; }

    /// <summary>Strength of cloud shadows cast onto the scene [0, 1].</summary>
    public float CloudShadowStrength { get; set; } = 0.55f;

    /// <summary>Upper-atmosphere cloud drift velocity (m/s along world X and Z).</summary>
    public Vector2 CloudWindVelocity { get; set; } = new(22f, 13f);

    /// <summary>Exponential aerial-perspective distance haze density (per metre).</summary>
    public float HazeDensity { get; set; } = 0.00050f;

    /// <summary>Vertical decay rate of low-altitude atmospheric haze.</summary>
    public float HazeHeightFalloff { get; set; } = 0.016f;

    /// <summary>Base world altitude for height-haze concentration.</summary>
    public float HazeBaseHeight { get; set; } = -10f;

    /// <summary>Density per metre, inverse height scale, base world altitude, and cool tint for a shallow haze layer.</summary>
    public Vector4 ValleyHaze { get; set; }

    /// <summary>
    ///     Gives the haze within 160 m the shadows of the sun and the beams of lamps. It also shows closer than without: haze
    ///     otherwise starts at 45 m. Lamps count only with <see cref="ReferenceRenderer3D.LightShadowMaps" /> or
    ///     <see cref="ReferenceRenderer3D.RtLightShadows" />, without which their light would pass through walls.
    /// </summary>
    public FogVolume VolumetricFog { get; set; }

    /// <summary>How bright lamps make the air in <see cref="VolumetricFog" />. 1 is what the haze's density gives.</summary>
    public float FogLampStrength { get; set; } = 1f;

    /// <summary>Mie forward-scattering anisotropy g in [0, 0.95] controlling sun halo sharpness.</summary>
    public float MieAnisotropy { get; set; } = 0.78f;

    /// <summary>Overall sky radiance multiplier feeding HDR sky and ambient bounce.</summary>
    public float SkyIntensity { get; set; } = 1.0f;

    /// <summary>
    ///     Sun, moon, planets and stars for the sky. Null keeps the sky lit by the scene's sun light alone, with
    ///     no night sky.
    /// </summary>
    public CelestialSky? Celestial { get; set; }
}

/// <summary>How finely <see cref="AtmosphereSettings.VolumetricFog" /> divides the view. Coarse is a quarter of the work.</summary>
public enum FogVolume
{
    Off,
    Coarse,
    Fine
}
