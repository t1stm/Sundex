module meadow_surface;

import world_terrain;
import surface_noise;
import seasons;

public void meadowBladePalette(float lushness, float biome, float dryness,
    out float3 rootCol, out float3 midCol, out float3 tipCol, float season = 2.0)
{
    // Desaturated, natural rural meadow palette (linear space).
    float3 meadowRoot = lerp(float3(0.048, 0.072, 0.019), float3(0.068, 0.082, 0.024), lushness);
    float3 meadowMid  = lerp(float3(0.088, 0.158, 0.033), float3(0.132, 0.175, 0.040), lushness);
    float3 meadowTip  = lerp(float3(0.155, 0.228, 0.050), float3(0.230, 0.242, 0.064), lushness);

    // Darker, cooler woodland grass beneath tree canopies.
    float3 forestRoot = float3(0.032, 0.048, 0.015);
    float3 forestMid  = float3(0.058, 0.105, 0.026);
    float3 forestTip  = float3(0.102, 0.158, 0.038);

    float openW = saturate((biome - 0.35) / 0.55);
    rootCol = lerp(forestRoot, meadowRoot, openW);
    midCol  = lerp(forestMid,  meadowMid,  openW);
    tipCol  = lerp(forestTip,  meadowTip,  openW);

    // Seasonal meadow modulation (exact baseline at Season == 2.0).
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float snowW = seasonSnowWeight(season);
    if (springW > 0.001)
    {
        float3 springMul = float3(0.94, 1.18, 0.84);
        rootCol *= lerp(float3(1.0), springMul, springW * 0.65);
        midCol  *= lerp(float3(1.0), springMul, springW * 0.78);
        tipCol  *= lerp(float3(1.0), springMul, springW * 0.88);
    }
    if (autumnW > 0.001)
    {
        float3 autRoot = float3(0.085, 0.068, 0.022);
        float3 autMid  = float3(0.178, 0.135, 0.040);
        float3 autTip  = float3(0.275, 0.190, 0.058);
        rootCol = lerp(rootCol, autRoot, autumnW * 0.72);
        midCol  = lerp(midCol,  autMid,  autumnW * 0.78);
        tipCol  = lerp(tipCol,  autTip,  autumnW * 0.82);
    }

    // Dry cured straw / hay stalks mixed naturally into rural meadows (stronger in autumn/winter).
    float3 strawRoot = float3(0.075, 0.060, 0.024);
    float3 strawMid  = float3(0.195, 0.160, 0.062);
    float3 strawTip  = float3(0.290, 0.240, 0.098);
    float effDry = saturate(dryness + autumnW * 0.32 + snowW * 0.78);

    rootCol = lerp(rootCol, strawRoot, effDry * 0.85);
    midCol  = lerp(midCol,  strawMid,  effDry * 0.90);
    tipCol  = lerp(tipCol,  strawTip,  effDry * 0.92);

    if (snowW > 0.001)
    {
        // Dormant weathered grey-tan grass under frost in mid-winter.
        float3 winterMul = float3(0.86, 0.84, 0.82);
        rootCol *= lerp(float3(1.0), winterMul, snowW * 0.55);
        midCol  *= lerp(float3(1.0), winterMul, snowW * 0.45);
        tipCol   = lerp(tipCol, SnowAlbedo * 0.88, snowW * 0.48);
    }
}

public float3 integratedMeadowColor(float lush, float biome, float season = 2.0)
{
    float dry = saturate((lush - 0.48) * 0.65);
    // Population (60/25/15%) weighted by the average height and width of each archetype.
    float areaDryness = dry * 0.519 + saturate(dry + 0.06) * 0.335 + 0.84 * 0.146;
    float3 root, middle, tip;
    meadowBladePalette(lush, biome, areaDryness, root, middle, tip, season);
    // The projected L2 strip narrows to 25% of base width at the tip.
    return root * (0.32 * 0.85) + middle * (0.51 * 0.95) + tip * (0.17 * 0.99);
}

// start/end of the distance fade, CPU pixel cutoff, and projected size of a 1.28 m base patch.
public float grassFootprintCoverage(float dist, float4 handoff)
{
    float px = handoff.w / max(dist, 0.5);
    return smoothstep(handoff.z, handoff.z * 1.40, px);
}

public float meadowGrassCoverage(float dist, float4 handoff, uint features)
{
    float end = handoff.y;
    if ((features & L2Feathering) != 0u) end -= 5.0;
    return (1.0 - smoothstep(handoff.x, end, dist)) * grassFootprintCoverage(dist, handoff);
}

// How much of the distant meadow's color grass has. Blades and the ground between them take it on before the blades end, so
// that there's no edge there.
public float distantMeadowWeight(float dist)
{
    return smoothstep(110.0, 164.0, dist);
}

public struct MeadowDetailSample
{
    public float3 Tint;
    public float3 NormalOffset;
};

public MeadowDetailSample sampleMeadowDetail(float2 worldXZ, float footprint)
{
    float2 tuftP = worldXZ * 1.55;
    float tuftNoise = surfacePerlin(tuftP);
    float tuftFilter = frequencyFade(footprint * 1.55);
    float tuft = (tuftNoise - 0.5) * tuftFilter;
    float patch = (surfacePerlin(worldXZ * 0.21 + 19.35) - 0.5) * frequencyFade(footprint * 0.21);
    float meadow = (surfacePerlin(worldXZ * 0.032 + 37.2) - 0.5) * frequencyFade(footprint * 0.032);
    float2 tuftSlope = float2(surfacePerlin(tuftP + float2(0.20, 0.0)),
                             surfacePerlin(tuftP + float2(0.0, 0.20))) - tuftNoise;
    MeadowDetailSample result;
    result.Tint = (1.0 + tuft * 0.16 + patch * 0.25 + meadow * 0.39)
                * lerp(float3(1.0), float3(1.22, 1.04, 0.78), saturate(patch * 1.25 + meadow * 0.95));
    result.NormalOffset = float3(tuftSlope.x, 0.0, tuftSlope.y) * tuftFilter * 0.14;
    return result;
}
