// One-time startup compute pass baking a dedicated 256x256 2x2 single-leaf atlas for autumn falling leaves.
// Tile 0 (0,0): Oak A (classic multi-lobed oak leaf with midrib, lateral veins, petiole, organic mottle)
// Tile 1 (1,0): Oak B (slightly narrower/asymmetric curled oak leaf with subtle dried-edge variation)
// Tile 2 (0,1): Birch A (pointed ovate birch leaf with double-serrated margin and crisp herringbone veins)
// Tile 3 (1,1): Birch B (slightly curled/asymmetric birch leaf variant)
// Outputs premultiplied linear surface modulation (RGB * A, A) in RGBA16F for clean alpha-weighted mipmaps.
import surface_noise;

[[vk::binding(2, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> LeafAtlas;

static const uint AtlasSize = 256u;
static const uint TileSize  = 128u;
static const float Pi       = 3.14159265;

float aaCoverage(float signedDist)
{
    return saturate(0.5 + signedDist * float(TileSize));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= AtlasSize || tid.y >= AtlasSize)
        return;

    uint2 tile    = tid.xy / TileSize;
    uint  variant = tile.x + tile.y * 2u; // 0,1 = Oak; 2,3 = Birch
    bool  isBirch = variant >= 2u;
    bool  isAlt   = (variant & 1u) != 0u;

    // Tile-local UV in (0, 1)^2 with generous transparent margins to prevent mip bleed.
    float2 uv = (float2(tid.xy % TileSize) + 0.5) / float(TileSize);

    // Leaf coordinate space: base of petiole at y = 0.08, apex near y = 0.91.
    float2 p = uv - float2(0.5, 0.08);
    float petioleLen = isBirch ? 0.13 : 0.11;
    float bladeLen   = isBirch ? 0.69 : 0.71;

    float tRaw = (p.y - petioleLen) / bladeLen;
    float u    = saturate(tRaw);

    // Organic gentle spine curvature per tile variant.
    float bend = 0.0;
    if (variant == 0u)      bend =  0.022 * sin(Pi * u);
    else if (variant == 1u) bend = -0.044 * sin(Pi * u) + 0.018 * u * u;
    else if (variant == 2u) bend = -0.018 * sin(Pi * u);
    else                    bend =  0.042 * sin(Pi * u) - 0.016 * u;

    // Blend spine bend smoothly through petiole into blade.
    float petT = saturate(p.y / max(petioleLen, 1e-4));
    float spineX = p.y < petioleLen ? (-bend * 0.15 * (1.0 - petT)) : bend;
    float offset = p.x - spineX;

    // 1. Petiole (leaf stalk) SDF.
    float stemRadius = lerp(0.013, 0.0085, petT);
    float2 stemDelta = float2(offset, p.y - clamp(p.y, 0.0, petioleLen + 0.035));
    float stemAlpha  = aaCoverage(stemRadius - length(stemDelta));
    float3 stemDetail = float3(0.58, 0.45, 0.30) * (0.90 + 0.20 * surfacePerlin(uv * 24.0 + float(variant) * 7.1));

    // 2. Leaf blade silhouette SDF.
    float halfWidth = 0.0;
    float vein = 0.0;
    if (!isBirch)
    {
        // Oak: obovate profile (wider in upper half) with deep rounded pinnate lobes.
        float env = pow(max(sin(Pi * u), 0.0), 0.70)
                  * (0.72 + 0.56 * smoothstep(0.0, 0.65, u))
                  * (1.0 - 0.14 * smoothstep(0.76, 1.0, u));
        float baseW = isAlt ? 0.295 : 0.335;
        float asym  = isAlt ? (offset >= 0.0 ? 1.06 : 0.90) : 1.0;

        float lobeFreq  = isAlt ? 6.0 : 7.0;
        float lobeShift = isAlt ? (offset >= 0.0 ? 0.18 : -0.18) : 0.0;
        float lobeWave  = 0.5 + 0.5 * cos(u * Pi * lobeFreq - 1.10 + lobeShift);
        float lobeMod   = lerp(0.54, 1.08, pow(lobeWave, 0.72));
        float lobeBlend = smoothstep(0.04, 0.16, u) * (1.0 - 0.62 * smoothstep(0.84, 0.98, u));
        float subNotch  = 0.965 + 0.035 * sin(u * Pi * 19.0 + float(variant) * 1.9);

        halfWidth = baseW * asym * env * lerp(1.0, lobeMod, lobeBlend) * subNotch;

        // Pinnate lateral veins arching into each oak lobe.
        float veinPhase = u * (isAlt ? 3.0 : 3.5) - abs(offset) * 2.15 + lobeShift * 0.15;
        float veinDist  = abs(frac(veinPhase + 0.25) - 0.5);
        vein = smoothstep(0.13, 0.02, veinDist)
             * smoothstep(0.05, 0.14, u) * (1.0 - smoothstep(0.86, 0.98, u));
    }
    else
    {
        // Birch: ovate-deltoid profile (widest at lower third, acute pointed tip) with finely serrated margin.
        float env = pow(max(sin(Pi * u), 0.0), 0.76)
                  * (1.28 - 0.64 * u)
                  * (1.0 - 0.28 * pow(u, 2.2));
        float baseW = isAlt ? 0.285 : 0.325;
        float asym  = isAlt ? (offset >= 0.0 ? 0.91 : 1.07) : 1.0;

        float tooth1    = abs(frac(u * 13.0 + float(variant) * 0.17) * 2.0 - 1.0);
        float tooth2    = abs(frac(u * 26.0 + 0.35) * 2.0 - 1.0);
        float toothMask = smoothstep(0.06, 0.16, u) * (1.0 - smoothstep(0.86, 0.97, u));
        float serration = lerp(1.0, 0.89 + 0.08 * tooth1 + 0.03 * tooth2, toothMask);

        halfWidth = baseW * asym * env * serration;

        // Crisp herringbone lateral veins characteristic of birch leaves.
        float veinPhase = u * 7.5 - abs(offset) * 4.35;
        float veinDist  = abs(frac(veinPhase) - 0.5);
        vein = smoothstep(0.15, 0.03, veinDist)
             * smoothstep(0.04, 0.12, u) * (1.0 - smoothstep(0.88, 0.98, u));
    }

    float boundaryX = halfWidth - abs(offset);
    float boundaryY = min(tRaw, 1.0 - tRaw) * bladeLen;
    float bladeDist = min(boundaryX, boundaryY);
    float bladeAlpha = aaCoverage(bladeDist);

    // 3. Linear surface luminance & subtle autumn mottle/venation modulation (~0.75..1.16).
    float crossBlade = clamp(offset / max(halfWidth, 0.012), -1.0, 1.0);
    float ribWidth   = lerp(0.015, 0.0045, u);
    float rib        = exp(-abs(offset) / ribWidth) * smoothstep(-0.02, 0.05, tRaw) * (1.0 - smoothstep(0.92, 1.0, u));
    float veinFade   = (1.0 - smoothstep(0.70, 0.98, abs(crossBlade)));
    vein *= veinFade;

    float2 noiseP = float2(crossBlade, u) * float2(3.8, 7.2) + float2(float(variant) * 19.3, float(variant) * 11.7);
    float mottle1 = surfacePerlin(noiseP) - 0.5;
    float mottle2 = surfacePerlin(noiseP * 2.7 + float2(7.1, 13.4)) - 0.5;
    float freckle = smoothstep(0.76, 0.92, surfacePerlin(noiseP * 5.2 + float2(31.2, 5.7)));

    // Warm neutral linear modulation so species autumn colors tint cleanly without muddying.
    float3 bladeDetail = float3(1.0)
        + mottle1 * float3(0.20, 0.16, 0.10)
        + mottle2 * 0.10
        + rib  * float3(0.15, 0.11, 0.04)
        + vein * float3(0.08, 0.06, 0.02);

    // Subtle dried/curled autumn margin darkening and natural leaf spots.
    float edgeDry = smoothstep(0.68, 1.0, abs(crossBlade)) * (0.55 + 0.45 * saturate(mottle1 + 0.5));
    float dryStrength = isAlt ? 0.42 : 0.24;
    bladeDetail = lerp(bladeDetail, bladeDetail * float3(0.84, 0.72, 0.60), edgeDry * dryStrength);
    bladeDetail *= 1.0 - freckle * (isAlt ? 0.22 : 0.12);
    bladeDetail = clamp(bladeDetail, float3(0.55), float3(1.22));

    // Composite blade over petiole with clean premultiplied linear output (zero RGB outside alpha).
    float alpha = saturate(max(stemAlpha, bladeAlpha));
    float bladeWeight = bladeAlpha / max(alpha, 1e-4);
    float3 unpremulColor = lerp(stemDetail, bladeDetail, bladeWeight);
    float3 premul = alpha > 1e-4 ? (unpremulColor * alpha) : float3(0.0);

    LeafAtlas[tid.xy] = float4(premul, alpha);
}
