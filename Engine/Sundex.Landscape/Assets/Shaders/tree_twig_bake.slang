// Evaluated into a six-variant atlas at startup and re-baked when Season changes.
import tree_common;
import tree_twigs;
import surface_noise;
import seasons;

[[vk::binding(2, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorAtlas;
[[vk::binding(4, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> MaterialAtlas;

struct TwigBakePush
{
    float Season;
};
[[vk::push_constant]] ConstantBuffer<TwigBakePush> Push;

struct TwigSurface
{
    float3 Color;
    float Coverage;
    float2 Slope;
    float Thickness;
    float Roughness;
};

float twigCenter(float y, float bend)
{
    return bend * sin(Pi * saturate(y)) + 0.04 * bend * y;
}

float coverage(float distance)
{
    return saturate(0.5 + distance * float(TwigTileSize.x));
}

void layer(inout TwigSurface surface, float amount, float3 color, float2 slope, float thickness, float roughness)
{
    surface.Color = lerp(surface.Color, sqrt(color), amount);
    surface.Slope = lerp(surface.Slope, slope * 0.5 + 0.5, amount);
    surface.Thickness = lerp(surface.Thickness, thickness, amount);
    surface.Roughness = lerp(surface.Roughness, roughness, amount);
    surface.Coverage = lerp(surface.Coverage, 1.0, amount);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 tile = tid.xy / TwigTileSize;
    uint variant = tile.x + tile.y * 4u;
    if (variant >= 6u)
    {
        ColorAtlas[tid.xy] = 0.0;
        MaterialAtlas[tid.xy] = 0.0;
        return;
    }

    uint species = variant >> 1u;
    float season = Push.Season;
    float effSeason = seasonEffective(season, Species[species].SeasonOffset, 0.0);
    float frostW = seasonFrostWeight(season);
    float blossomW = species == 2u ? 0.0 : seasonBlossomWeight(effSeason);
    float3 summerGreen = Species[species].LeafColor.rgb;
    float3 green = seasonFoliageColor(summerGreen, species, effSeason, 0.0);
    float3 wood = lerp(Species[species].BarkColor.rgb, float3(0.094, 0.073, 0.035), 0.68);
    float2 p = (float2(tid.xy % TwigTileSize) + 0.5) / float2(TwigTileSize) - float2(0.5, 0.0);
    float bend = (variant & 1u) == 0u ? -0.066 : 0.081;
    float axisOffset = p.x - twigCenter(p.y, bend);
    float twigRadius = lerp(0.011, 0.002, saturate(p.y));
    float twig = coverage(min(twigRadius - abs(axisOffset), 0.91 - p.y));
    TwigSurface surface = (TwigSurface)0;
    layer(surface, twig, wood, float2(clamp(axisOffset / twigRadius, -0.65, 0.65), 0.0), 1.0, 0.89);

    for (uint blade = 0u; blade < 7u; ++blade)
    {
        float2 jitter = hashPair(int2(variant, blade) + int2(53, 17));
        float side = ((blade ^ variant) & 1u) == 0u ? -1.0 : 1.0;
        bool tip = blade == 6u;
        float tier = float(blade >> 1u);
        float y = tip ? 0.72 : 0.085 + tier * 0.195 + float(blade & 1u) * 0.063 + jitter.x * 0.037;
        float2 root = float2(twigCenter(y, bend), y);
        float2 direction = normalize(float2(tip ? bend * -2.0 : side * (0.77 + 0.38 * jitter.y), 0.70 + tier * 0.14));
        float2 across = float2(direction.y, -direction.x);
        float petiole = tip ? 0.026 : 0.048 + jitter.y * 0.031;
        float length = (tip ? 0.23 : 0.39 - tier * 0.045) * lerp(0.90, 1.06, jitter.x);
        float2 delta = p - root;
        float radial = dot(delta, across);
        float along = dot(delta, direction);
        float2 stemDelta = float2(radial, along - clamp(along, 0.0, petiole + 0.012));
        float stalk = coverage(0.0039 - sqrt(dot(stemDelta, stemDelta)));
        layer(surface, stalk, lerp(wood, green, 0.38), float2(clamp(radial * 92.0, -0.5, 0.5), 0.0),
            1.0, 0.77);

        float t = (along - petiole) / length;
        float u = saturate(t);
        float taper = max(0.0, sin(Pi * u));
        float bladeWidth = (species == 0u ? 0.107 : (species == 1u ? 0.093 : 0.091))
            * lerp(0.78, 1.08, jitter.y);
        float spine = 0.013 * side * sin(Pi * u) * (1.0 - u);
        float offset = radial - spine;
        float halfWidth = bladeWidth * pow(taper, 0.74) * (1.10 - 0.28 * u);
        float tooth = 1.0 - abs(frac(u * (species == 1u ? 16.0 : 12.0) + jitter.x) * 2.0 - 1.0);
        halfWidth *= 0.89 + 0.11 * tooth;
        if (species == 0u)
            halfWidth *= 0.86 + 0.14 * cos(u * Pi * 7.0);
        float boundary = halfWidth - abs(offset);
        if (species == 2u)
        {
            float needle = frac(u * 18.0 - abs(offset) * 18.0 + jitter.y);
            float gap = (0.38 - abs(needle - 0.5)) * 0.044;
            boundary = min(boundary, max(0.006 - abs(offset), gap));
        }
        float bladeCoverage = coverage(min(boundary, min(t, 1.0 - t) * length));
        if (bladeCoverage <= 0.0)
            continue;

        float crossBlade = offset / max(halfWidth, 0.01);
        float rib = saturate(1.0 - abs(offset) / (0.013 - 0.006 * u));
        float veinPhase = u * 9.0 - abs(crossBlade) * 1.7 + jitter.x;
        float vein = smoothstep(0.31, 0.49, abs(frac(veinPhase) - 0.5))
            * (1.0 - saturate(abs(crossBlade))) * taper;
        float mottle = surfacePerlin(float2(crossBlade, u) * float2(4.0, 9.0) + jitter * 31.0) - 0.5;
        float bladeVar = (jitter.x - 0.5) * 1.35 + (float(variant & 1u) - 0.5) * 0.25;
        float3 bladeGreen = seasonFoliageColor(summerGreen, species, effSeason, bladeVar);
        float3 albedo = bladeGreen * (0.88 + jitter.x * 0.23 + mottle * 0.30 + 0.095 * vein + 0.16 * rib);
        if ((variant == 1u && blade == 2u) || (variant == 3u && blade == 5u))
            albedo *= float3(1.42, 0.91, 0.69);
        float2 slope = across * (-0.33 * crossBlade + sign(offset) * rib * 0.24)
            + direction * (0.30 * (u - 0.44) + (vein - 0.25) * 0.09);
        float thickness = saturate(0.14 + 0.30 * (1.0 - abs(crossBlade)) + 0.57 * rib + 0.08 * vein);
        float roughness = clamp(0.37 + 0.10 * mottle + 0.07 * (1.0 - u) - 0.04 * rib,
            0.30, 0.52) + (species == 2u ? 0.08 : 0.0);

        if (species == 2u && frostW > 0.001)
        {
            float frostTip = frostW * smoothstep(0.20, 0.88, u) * (0.50 + 0.50 * abs(crossBlade));
            albedo = lerp(albedo, SnowAlbedo * (0.94 + 0.12 * mottle), frostTip * 0.82);
            roughness = lerp(roughness, 0.65, frostTip * 0.85);
        }

        if (blossomW > 0.01 && (variant & 1u) == 1u && (blade == 0u || blade == 2u || blade == 4u || blade == 6u))
        {
            float2 bOff = float2(offset, (u - 0.46) * length);
            float br = sqrt(dot(bOff, bOff));
            float bAng = atan2(bOff.y, bOff.x) + jitter.y * TwoPi;
            float petalR = 0.062 * (0.72 + 0.28 * cos(bAng * 5.0)) * blossomW;
            float petalMask = coverage(petalR - br) * blossomW;
            if (petalMask > 0.001)
            {
                float3 petalCol = species == 0u
                    ? float3(0.84, 0.66, 0.72)
                    : float3(0.88, 0.84, 0.64);
                float stamen = smoothstep(0.016 * blossomW, 0.005 * blossomW, br);
                float3 flowerCol = lerp(petalCol, float3(0.80, 0.58, 0.14), stamen);
                albedo = lerp(albedo, flowerCol, petalMask * 0.94);
                thickness = lerp(thickness, 0.20, petalMask);
                roughness = lerp(roughness, 0.44, petalMask);
            }
        }

        layer(surface, bladeCoverage, albedo, slope, thickness, roughness);
    }

    ColorAtlas[tid.xy] = float4(surface.Color, surface.Coverage);
    MaterialAtlas[tid.xy] = float4(surface.Slope, surface.Thickness, surface.Roughness);
}
