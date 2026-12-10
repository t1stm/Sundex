// One-time startup pass: fits a tight, conservative 8-vertex convex cutout octagon
// to each of the 6 baked twig atlas tiles (128x256) from TwigColor's alpha channel.
// Eliminates ~55-65% of empty-alpha candidate ray hits in tree leaf BLASes.
import tree_twigs;

[[vk::binding(2, 0)]] Sampler2D TwigColor;
[[vk::binding(3, 0)]] RWStructuredBuffer<float2> OutCutouts; // 6 tiles * 8 CCW local UVs

groupshared float4 sAxis[64]; // (uMin, uMax, vMin, vMax)
groupshared float4 sDiag[64]; // (dBR = max(u-v), dTR = max(u+v), dTL = max(-u+v), dBL = max(-u-v))

static const float AlphaThreshold = 0.15;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint variant = groupId.x;
    if (variant >= 6u) return;

    uint2 tileOrigin = uint2(variant & 3u, variant >> 2u) * TwigTileSize;
    float invAtlas = 1.0 / float(TwigAtlasSize);
    float invTileW = 1.0 / float(TwigTileSize.x);
    float invTileH = 1.0 / float(TwigTileSize.y);

    float uMin = 2.0, uMax = -1.0;
    float vMin = 2.0, vMax = -1.0;
    float dBR = -10.0, dTR = -10.0, dTL = -10.0, dBL = -10.0;

    // 256 rows / 64 lanes = 4 rows per lane.
    uint rowStart = lane * 4u;
    for (uint r = 0u; r < 4u; r++)
    {
        uint y = rowStart + r;
        float v = (float(y) + 0.5) * invTileH;
        for (uint x = 0u; x < TwigTileSize.x; x++)
        {
            float2 atlasUv = (float2(tileOrigin + uint2(x, y)) + 0.5) * invAtlas;
            float alpha = TwigColor.SampleLevel(atlasUv, 0.0).a;
            if (alpha >= AlphaThreshold)
            {
                float u = (float(x) + 0.5) * invTileW;
                uMin = min(uMin, u);
                uMax = max(uMax, u);
                vMin = min(vMin, v);
                vMax = max(vMax, v);
                dBR = max(dBR,  u - v);
                dTR = max(dTR,  u + v);
                dTL = max(dTL, -u + v);
                dBL = max(dBL, -u - v);
            }
        }
    }

    sAxis[lane] = float4(uMin, uMax, vMin, vMax);
    sDiag[lane] = float4(dBR, dTR, dTL, dBL);
    GroupMemoryBarrierWithGroupSync();

    if (lane != 0u) return;

    for (uint i = 1u; i < 64u; i++)
    {
        float4 ax = sAxis[i];
        float4 dg = sDiag[i];
        uMin = min(uMin, ax.x);
        uMax = max(uMax, ax.y);
        vMin = min(vMin, ax.z);
        vMax = max(vMax, ax.w);
        dBR = max(dBR, dg.x);
        dTR = max(dTR, dg.y);
        dTL = max(dTL, dg.z);
        dBL = max(dBL, dg.w);
    }

    if (uMin > uMax || vMin > vMax)
    {
        uMin = 0.0; uMax = 1.0; vMin = 0.0; vMax = 1.0;
        dBR = 1.0; dTR = 2.0; dTL = 1.0; dBL = 0.0;
    }
    else
    {
        // Conservative 2-texel margin so bilinear filtering never clips opaque alpha >= 0.5.
        float padU = 2.0 * invTileW;
        float padV = 2.0 * invTileH;
        float padD = padU + padV;
        uMin = saturate(uMin - padU);
        uMax = saturate(uMax + padU);
        vMin = saturate(vMin - padV);
        vMax = saturate(vMax + padV);
        dBR = min(dBR + padD, uMax - vMin);
        dTR = min(dTR + padD, uMax + vMax);
        dTL = min(dTL + padD, vMax - uMin);
        dBL = min(dBL + padD, -uMin - vMin);
    }

    // Intersect the 8 supporting half-planes in CCW order.
    float p0x = clamp(-dBL - vMin, uMin, uMax);
    float p1x = clamp( dBR + vMin, uMin, uMax);
    if (p0x > p1x) { float m = 0.5 * (p0x + p1x); p0x = m; p1x = m; }

    float p2y = clamp(uMax - dBR, vMin, vMax);
    float p3y = clamp(dTR - uMax, vMin, vMax);
    if (p2y > p3y) { float m = 0.5 * (p2y + p3y); p2y = m; p3y = m; }

    float p4x = clamp(dTR - vMax, uMin, uMax);
    float p5x = clamp(vMax - dTL, uMin, uMax);
    if (p5x > p4x) { float m = 0.5 * (p4x + p5x); p4x = m; p5x = m; }

    float p6y = clamp(uMin + dTL, vMin, vMax);
    float p7y = clamp(-dBL - uMin, vMin, vMax);
    if (p7y > p6y) { float m = 0.5 * (p6y + p7y); p6y = m; p7y = m; }

    uint baseIdx = variant * 8u;
    OutCutouts[baseIdx + 0u] = float2(p0x,  vMin);
    OutCutouts[baseIdx + 1u] = float2(p1x,  vMin);
    OutCutouts[baseIdx + 2u] = float2(uMax, p2y);
    OutCutouts[baseIdx + 3u] = float2(uMax, p3y);
    OutCutouts[baseIdx + 4u] = float2(p4x,  vMax);
    OutCutouts[baseIdx + 5u] = float2(p5x,  vMax);
    OutCutouts[baseIdx + 6u] = float2(uMin, p6y);
    OutCutouts[baseIdx + 7u] = float2(uMin, p7y);
}
