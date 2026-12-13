module forest_crown;

public float edgeCrownWeight(uint species, float stand)
{
    return species == 2u ? 0.0 : 1.0 - smoothstep(0.17, 0.83, stand);
}

public float edgeCrownLowering(uint species, float edge)
{
    return edge * (species == 0u ? 0.13 : 0.10);
}

public float edgeCrownSpread(uint species, float edge)
{
    return edge * (species == 0u ? 0.32 : 0.25);
}

public float crownSkyVisibility(float height, float radialExposure, float stand)
{
    float dense = smoothstep(0.27, 0.88, stand);
    float top = smoothstep(0.16, 0.90, height);
    float fringe = smoothstep(0.23, 0.98, radialExposure);
    float exposure = top + (1.0 - top) * fringe * (0.38 + 0.15 * top);
    return lerp(lerp(0.60, 0.34, dense), 1.0, exposure);
}

public float understorySkyVisibility(float stand)
{
    return 1.0 - 0.44 * smoothstep(0.21, 0.90, stand);
}
