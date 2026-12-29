module foliage_lighting;

import r3d_common;
import r3d_lighting;
import foliage_features;
import meadow_surface;
import forest_crown;
import world_terrain;
import meadow_lighting;
import seasons;

public float3 OrientThinNormal(float3 normal, float3 view)
{
    return dot(normal, view) < 0.0 ? -normal : normal;
}

public float3 VegetationTransmission(float3 albedo, float thinness, float3 normal, float3 view, float3 sun,
    float3 tintColor = float3(1.42, 1.10, 0.52))
{
    float facing = saturate(dot(view, -sun + normal * 0.20));
    float back = saturate(0.28 - dot(normal, sun) * 0.85);
    float3 tint = albedo * tintColor;
    return tint * (facing * facing * facing * back * thinness);
}

// Fraction in [0, 1] by which a grass blade at camDist is narrower than ~2.5 screen pixels.
float grassSubpixelFactor(float camDist)
{
    float approxWidth = 0.027 * lerp(1.0, 2.75, smoothstep(6.0, 36.0, camDist))
                              * lerp(1.0, 1.65, smoothstep(32.0, 105.0, camDist));
    float bladePx = approxWidth * 0.5 * Frame.ScreenProj.y * abs(Frame.ScreenProj.w) / max(camDist, 0.25);
    return 1.0 - smoothstep(0.65, 2.5, bladePx);
}

// Distance-continuous rural grass shading: zero discrete jumps across LOD0 / LOD1 / LOD2 boundaries.
void shadeGrassSurface(
    float2 uv,
    float ribWidth,
    float lushness,
    float bladeHash,
    float trample,
    float dryness,
    float clumpAo,
    float biome,
    float heightRatio,
    float camDist,
    float season,
    float subpixel,
    out float3 baseColor,
    out float roughness,
    out float selfShadow)
{
    // Analytically prefilter per-blade straw dryness toward the population mean (integratedMeadowColor)
    // once blades shrink below ~2 px, preventing sub-pixel straw vs green salt-and-pepper shimmer.
    float baseDry = saturate((lushness - 0.48) * 0.65);
    float meanDryness = baseDry * 0.519 + saturate(baseDry + 0.06) * 0.335 + 0.84 * 0.146;
    float filteredDryness = lerp(dryness, meanDryness, subpixel * 0.82);

    float3 rootCol, midCol, tipCol;
    meadowBladePalette(lushness, biome, filteredDryness, rootCol, midCol, tipCol, season);

    float t = saturate(uv.y);
    // Soften root-to-tip luminance contrast at sub-pixel widths toward the tapered blade's area-weighted mean t (~0.35)
    // so overlapping roots & tips don't battle 4:1 inside one pixel and macro meadow brightness stays preserved.
    float tFilt = lerp(t, 0.35, subpixel * 0.80);
    float3 col = tFilt < 0.45
        ? lerp(rootCol, midCol, tFilt / 0.45)
        : lerp(midCol, tipCol, (tFilt - 0.45) / 0.55);

    // Procedural longitudinal fibrous blade ribs (anti-aliased via fwidth or analytical derivative).
    float u = clamp(uv.x, -1.0, 1.0);
    float ribPhase = u * 16.0;
    float ribMask = (1.0 - smoothstep(0.4, 1.8, ribWidth)) * (1.0 - subpixel);
    float ribs = lerp(1.0, 0.93 + 0.14 * (0.5 + 0.5 * cos(ribPhase)), ribMask);
    float midrib = 1.0 + 0.08 * exp(-abs(u) * 6.0) * ribMask;

    // Continuous distance-driven AO & self-shadow lift (C1 smooth from 0 m to 112 m, zero LOD seam!).
    float distBlend = smoothstep(10.0, 75.0, camDist);
    float tone = lerp(0.85 + 0.32 * bladeHash, 1.01, subpixel * 0.85);
    float minRootAo = lerp(0.46, 0.72, distBlend);
    float rootAo = lerp(minRootAo, 1.0, pow(tFilt, 0.65));
    float clumpMod = lerp(clumpAo, 1.0, lerp(0.25 + tFilt * 0.65, 0.90, distBlend));
    float trampleDark = lerp(1.0, 0.78, trample);

    baseColor = col * (tone * ribs * midrib * rootAo * clumpMod * trampleDark);
    roughness = lerp(0.88, 0.68, tFilt) + filteredDryness * 0.10 - (ribs - 1.0) * 0.18;
    roughness = clamp(roughness, 0.62, 0.96);

    float minSun = lerp(0.72, 0.88, distBlend);
    selfShadow = lerp(minSun, 1.0, saturate(tFilt * 0.85 + heightRatio * 0.35));
}

void prepareGrassLighting(float3 normal, float2 uv, float ribWidth, float footprint, float4 meta, float4 meta2,
    float3 worldPos, uint features, float season,
    out Surface s, out float3 v, out float3 sunL, out DirectSurfaceLighting direct,
    out float ambientOcclusion, out float selfShadow, out bool transmission)
{
    float camDist = meta.w;
    float dryness = meta2.x;
    float subpixel = grassSubpixelFactor(camDist);
    float3 baseCol;
    float roughness;
    shadeGrassSurface(uv, ribWidth, meta.x, meta.y, meta.z, dryness, meta2.y, meta2.z, meta2.w, camDist, season, subpixel,
        baseCol, roughness, selfShadow);

    float snowW = seasonSnowWeight(season);
    float autumnW = seasonAutumnWeight(season);
    if (snowW > 0.001)
    {
        // Frost/snow dusting at snow-buried grass roots and frosted tips.
        float rootSnow = (1.0 - smoothstep(0.0, 0.42, saturate(uv.y))) * snowW;
        float tipFrost = smoothstep(0.55, 1.0, saturate(uv.y)) * snowW * 0.55;
        float frostMask = saturate(rootSnow * 0.78 + tipFrost);
        baseCol = lerp(baseCol, SnowAlbedo * 0.92, frostMask);
        roughness = lerp(roughness, 0.68, frostMask);
    }

    if (!SimpleShading)
    {
        float weight = distantMeadowWeight(camDist) * (1.0 - snowW * 0.85);
        if (weight > 0.0)
        {
            float stand = saturate((1.0 - meta2.z) / (1.0 - SurfaceTagTree));
            float3 tint = botanicalTint(worldPos.xz, footprint, meta.x, stand) * sampleMeadowDetail(worldPos.xz, footprint).Tint;
            baseCol *= lerp(float3(1.0), tint, weight);
        }
    }

    s.BaseColor = baseCol;
    s.Alpha = 1.0;
    s.Normal = normal;
    s.Metallic = 0.0;
    s.Roughness = roughness;
    s.Emissive = 0.0;

    v = normalize(Frame.CameraPosNear.xyz - worldPos);
    sunL = -normalize(Frame.SunDirIntensity.xyz);
    float3 bladeN = OrientThinNormal(normal, v);
    float t = saturate(uv.y);
    float tFilt = lerp(t, 0.35, subpixel * 0.80);
    direct = (DirectSurfaceLighting)0;
    // Blades stand in each other's shade and are ribbed. As flat strips they'd turn white against the sun.
    direct.SpecularDim = 0.82;
    if ((features & FoliageCuticleSpecular) != 0u)
    {
        float detail = (1.0 - smoothstep(13.0, 55.0, camDist)) * (1.0 - subpixel * 0.60);
        float waxRoughness = lerp(lerp(0.64, 0.45, tFilt), 0.82, dryness);
        direct.SpecularNormal = bladeN;
        direct.SpecularRoughness = detail > 0.0 ? lerp(roughness, waxRoughness, detail) : 0.0;
    }

    transmission = (features & FoliageTransmission) != 0u;
    if (transmission)
    {
        float thinness = lerp(0.09, 0.78, smoothstep(0.06, 0.92, tFilt)) * lerp(1.0, 0.50, dryness);
        thinness *= (1.0 - smoothstep(55.0, 112.0, camDist)) * (1.0 - snowW * 0.75);
        float3 transTint = lerp(float3(1.42, 1.10, 0.52), float3(1.55, 0.96, 0.34), autumnW);
        direct.SunTransmission = VegetationTransmission(baseCol, thinness, bladeN, v, sunL, transTint);
    }

    ambientOcclusion = 1.0;
    if ((features & GrassRootAo) != 0u)
    {
        float minRootAo = lerp(0.36, 1.0, smoothstep(12.0, 95.0, camDist));
        minRootAo *= lerp(meta2.y, 1.0, smoothstep(12.0, 95.0, camDist));
        ambientOcclusion = lerp(minRootAo, 1.0, smoothstep(0.0, 0.67, tFilt));
    }

    {
        float rtGiWeight = ((Frame.RtGiFlags & 1u) != 0u) ? (1.0 - smoothstep(95.0, 125.0, camDist)) : 0.0;
        float stand = saturate((1.0 - meta2.z) / (1.0 - SurfaceTagTree));
        ambientOcclusion *= lerp(lerp(understorySkyVisibility(stand), 1.0, 0.30 * t), 1.0, rtGiWeight);
    }
}

float3 finishGrassLighting(float3 lit, float3 baseCol, float3 v, float3 sunL, float3 worldPos,
    float t, float camDist, float dryness, float selfShadow, bool transmission)
{
    if (!transmission)
    {
        float back = pow(saturate(dot(v, -sunL)), 2.8) * (0.20 + 0.78 * t);
        float distBack = lerp(0.30, 0.20, smoothstep(15.0, 75.0, camDist));
        float transWeight = lerp(distBack, distBack * 0.45, dryness) * selfShadow;
        lit = lit * selfShadow + baseCol * Frame.SunColor.rgb * (Frame.SunDirIntensity.w * back * transWeight * MacroSunVisibility(worldPos));
    }
    return lit;
}

public float3 ShadeGrass(float3 normal, float2 uv, float4 meta, float4 meta2, float3 worldPos, float4 fragCoord,
    uint features, float distantSunVisibility, float season = 2.0)
{
    float ribWidth = fwidth(clamp(uv.x, -1.0, 1.0) * 16.0);
    float footprint = SimpleShading ? 0.0 : max(length(ddx(worldPos.xz)), length(ddy(worldPos.xz)));
    Surface s;
    float3 v, sunL;
    DirectSurfaceLighting direct;
    float ambientOcclusion, selfShadow;
    bool transmission;
    prepareGrassLighting(normal, uv, ribWidth, footprint, meta, meta2, worldPos, features, season,
        s, v, sunL, direct, ambientOcclusion, selfShadow, transmission);
    float3 lit = ShadeWithDirectLighting(s, worldPos, fragCoord, v, sunL, direct, ambientOcclusion,
        transmission ? selfShadow : 1.0, distantSunVisibility);
    return finishGrassLighting(lit, s.BaseColor, v, sunL, worldPos, saturate(uv.y), meta.w, meta2.x, selfShadow, transmission);
}

public float3 ShadeGrassWithDerivatives(float3 normal, float2 uv, float ribWidth, float footprint,
    float4 meta, float4 meta2, float3 worldPos, float4 fragCoord, PixelDerivatives pixel,
    uint features, float distantSunVisibility, float season = 2.0)
{
    Surface s;
    float3 v, sunL;
    DirectSurfaceLighting direct;
    float ambientOcclusion, selfShadow;
    bool transmission;
    prepareGrassLighting(normal, uv, ribWidth, footprint, meta, meta2, worldPos, features, season,
        s, v, sunL, direct, ambientOcclusion, selfShadow, transmission);
    if (Frame.Counts.y != 0u) return DebugShading(Frame.Counts.y, s, worldPos);
    float3 lit = ShadeWithDerivatives(s, worldPos, fragCoord, v, sunL, direct, ambientOcclusion, pixel,
        transmission ? selfShadow : 1.0, distantSunVisibility);
    return finishGrassLighting(lit, s.BaseColor, v, sunL, worldPos, saturate(uv.y), meta.w, meta2.x, selfShadow, transmission);
}
