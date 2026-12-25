namespace Sundex.Render3D;

/// <summary>
///     How much of their work the passes that run at a reduced rate do at a time. 1 is the full rate. The light on the
///     back of leaves has its own constant, BackLightCells in tree_leaf_forward.slang.
/// </summary>
internal static class RenderRates
{
    /// <summary>
    ///     One in this many pixels traces its light shadows, 1 or 2. At 2 they form a checkerboard, and the lit shaders
    ///     blend them for the pixels between.
    /// </summary>
    public const int LightShadowPixels = 2;

    /// <summary>
    ///     How many point and spot lights get their shadow map drawn in a frame, and how many are checked for whether it's
    ///     out of date. The rest wait for the next frames.
    /// </summary>
    public const int LightShadowMapDraws = 2;
    public const int SimpleLightShadowMapDraws = 1; // with ReferenceRenderer3D.SimpleShading
    public const int LightShadowMapChecks = 6;

    /// <summary>
    ///     Shadow cascade 2 is redrawn once in this many frames, in the frames that leave out the last one. It never waits
    ///     longer than <see cref="ReferenceRenderer3D.LastCascadeUpdateInterval" />.
    /// </summary>
    public const int MiddleCascadeFrames = 2;

    /// <summary>
    ///     Up to this sun intensity, as at night, the two shadow cascades nearest the camera take turns too, each redrawn
    ///     once in <see cref="DimNearCascadeFrames" /> frames.
    /// </summary>
    public const float DimSunIntensity = 0.05f;
    public const int DimNearCascadeFrames = 2;

    /// <summary>
    ///     With <see cref="ReferenceRenderer3D.SimpleShading" /> the cascades wait this many times as long, and the camera may
    ///     move as many times as far from where they were drawn.
    /// </summary>
    public const int SimpleCascadeFrames = 2;

    /// <summary>
    ///     An object casts no shadow in a cascade where its bounding sphere is smaller across than two of these texels, and
    ///     with <see cref="ReferenceRenderer3D.MeshDetail" /> below 1 it isn't drawn where it's smaller than two of these pixels.
    ///     The detail divides both.
    /// </summary>
    public const float SmallestCasterTexels = 1f;
    public const float SmallestObjectPixels = 1.5f;

    /// <summary>The surfaces on screen enter the radiance cache once in this many frames.</summary>
    public const int CacheSeedFrames = 2;

    /// <summary>
    ///     The difference, of a displayed range of 0 to 1, up to which <see cref="ReferenceRenderer3D.VariableRateShading" />
    ///     lets pixels share a color. Higher is faster and blurs more.
    /// </summary>
    public const float CoarseShadingMaxError = 2f / 255f;

    /// <summary>Every tile of the picture is shaded in full once in this many frames, so that new detail shows up.</summary>
    public const int CoarseShadingRefreshFrames = 16;
}
