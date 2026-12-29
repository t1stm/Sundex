// Phase 6 RTGI Pass 3: Edge-stopping à-trous wavelet spatial denoiser (ping-pong, step sizes 1, 2, 4, ...).
// Filters temporally accumulated indirect irradiance weighted by clip-space depth plane distance, normal power
// (pow(saturate(dot(N, qN)), 64)), pre-filtered luminance variance, and hitT (tightens spatial weight
// when hitT is small so trunk-to-ground and rock-to-ground contact shadows stay razor-sharp).
// Step 1 caches its 12x12 tile in LDS so both the 3x3 stats pre-filter and 5x5 wavelet loop make zero extra global loads.
import r3d_rt_gather_common;

[SpecializationConstant] const bool IndirectTiles = false;

struct RtAtrousPush
{
    float4x4 InvViewProj;
    float4   CameraPosNear;
    uint     FullWidth;
    uint     FullHeight;
    uint     TraceWidth;
    uint     TraceHeight;
    uint     StepSize;
    uint     FrameIndex;
    uint     HalfRes;
    uint     KernelRadius; // 1 = 3x3, 2 = 5x5
    float    InvExposure;  // scene radiance that displays as 1
};
[[vk::push_constant]] ConstantBuffer<RtAtrousPush> Push;

[[vk::binding(2, 0)]] Sampler2D InIndirectTex;          // rgb = E/Pi, a = variance
[[vk::binding(3, 0)]] Sampler2D MomentsTex;             // z = histLen, w = filteredHitT
[[vk::binding(4, 0)]] Texture2D<uint2> DepthNormalTex;  // x = packed oct N, y = asuint(depth) (0 = no surface)
[[vk::binding(5, 0)]] RWTexture2D<float4> OutIndirect;
[[vk::binding(6, 0)]] StructuredBuffer<uint> ActiveTiles; // [0..2]=dispatch, [3]=count, [4..]=tileX|(tileY<<16)

static const float Kernel1D_5[3] = { 0.375, 0.25, 0.0625 }; // [1/16, 1/4, 3/8, 1/4, 1/16]
static const float Kernel1D_3[2] = { 0.5, 0.25 };           // [1/4, 1/2, 1/4]
static const uint MaxTileGroupsX = 65535u;

groupshared float4 sIndirect[12][12];
groupshared uint2  sDepthNormal[12][12];

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 groupId : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    int2 tileOrigin;
    if (IndirectTiles)
    {
        uint tileIdx = groupId.y * MaxTileGroupsX + groupId.x;
        if (tileIdx >= ActiveTiles[3]) return;
        uint packedTile = ActiveTiles[4u + tileIdx];
        tileOrigin = int2(int(packedTile & 0xFFFFu), int(packedTile >> 16u)) * 8;
    }
    else
    {
        tileOrigin = int2(groupId.xy) * 8;
    }

    int2 px = tileOrigin + int2(gtid.xy);
    int2 maxPx = int2(int(Push.TraceWidth) - 1, int(Push.TraceHeight) - 1);

    // Step 1 (5x5 kernel + 3x3 stats) accesses [tileOrigin - 2 .. tileOrigin + 9] = 12x12 texels.
    // All 64 lanes populate LDS uniformly before any edge-lane return.
    if (Push.StepSize == 1u)
    {
        uint flat = gtid.y * 8u + gtid.x;
        [unroll]
        for (uint idx = flat; idx < 144u; idx += 64u)
        {
            uint ly = idx / 12u;
            uint lx = idx - ly * 12u;
            int2 q = tileOrigin + int2(int(lx) - 2, int(ly) - 2);
            uint2 dn = uint2(0u, 0u);
            float4 val = float4(0.0, 0.0, 0.0, -1.0);
            if (q.x >= 0 && q.y >= 0 && q.x <= maxPx.x && q.y <= maxPx.y)
            {
                dn = DepthNormalTex.Load(int3(q, 0));
                if (asfloat(dn.y) > 1e-6)
                    val = InIndirectTex.Load(int3(q, 0));
            }
            sDepthNormal[ly][lx] = dn;
            sIndirect[ly][lx] = val;
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (px.x > maxPx.x || px.y > maxPx.y) return;

    uint2 centerDN = Push.StepSize == 1u ? sDepthNormal[gtid.y + 2u][gtid.x + 2u] : DepthNormalTex.Load(int3(px, 0));
    float centerDepth = asfloat(centerDN.y);
    if (centerDepth <= 1e-6)
    {
        OutIndirect[uint2(px)] = float4(0.0, 0.0, 0.0, -1.0);
        return;
    }

    float3 centerN = UnpackRtNormal(centerDN.x);
    uint2 fullSize = uint2(Push.FullWidth, Push.FullHeight);
    bool halfRes = Push.HalfRes != 0u;
    int2 halfOff = RtGatherOffset(Push.FrameIndex);
    int2 fullMax = int2(fullSize) - 1;
    int2 centerFullPx = halfRes ? min(px * 2 + halfOff, fullMax) : px;
    float3 centerPos = RtGatherWorldPos(centerFullPx, centerDepth, fullSize, Push.InvViewProj);
    float viewDist = length(centerPos - Push.CameraPosNear.xyz);

    // Clip-space plane distance vectors (replacing per-tap 4x4 InvViewProj multiplies with two dot4s):
    // abs(dot(qPos - centerPos, centerN)) == abs(dot(float4(qFull, qDepth, 1), planeSidePx)) / max(dot(..., planeScalePx), 1e-7).
    float4 planeSide = mul(Push.InvViewProj, float4(centerN, -dot(centerN, centerPos)));
    float4 planeScale = mul(Push.InvViewProj, float4(0.0, 0.0, 0.0, 1.0));
    float2 invFullSize = rcp(float2(fullSize));
    float2 ndcScale = float2(2.0, -2.0) * invFullSize;
    float2 ndcBias = float2(invFullSize.x - 1.0, 1.0 - invFullSize.y);
    float4 planeSidePx = float4(
        planeSide.x * ndcScale.x,
        planeSide.y * ndcScale.y,
        planeSide.z,
        planeSide.x * ndcBias.x + planeSide.y * ndcBias.y + planeSide.w);
    float4 planeScalePx = float4(
        planeScale.x * ndcScale.x,
        planeScale.y * ndcScale.y,
        planeScale.z,
        planeScale.x * ndcBias.x + planeScale.y * ndcBias.y + planeScale.w);

    float4 centerVal = Push.StepSize == 1u ? sIndirect[gtid.y + 2u][gtid.x + 2u] : InIndirectTex.Load(int3(px, 0));
    float3 centerRad = max(centerVal.rgb, float3(0.0));
    float centerVar = max(centerVal.a, 0.0);
    float centerLuma = RtGatherLuma(centerRad);

    // 3x3 Gaussian pre-filter of variance (SVGF) and plane-validated luminance guidance for passes 1 and 2.
    static const float gw[3] = { 0.25, 0.5, 0.25 };
    float maxStatsPlaneDist = max(0.08, 0.02 * viewDist);
    float vSum = centerVar * 0.25;
    float vwSum = 0.25;
    float lSum = centerLuma * 0.25;
    float lwSum = 0.25;

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            float w = gw[dx + 1] * gw[dy + 1];
            if (Push.StepSize == 1u)
            {
                uint lx = uint(int(gtid.x) + 2 + dx);
                uint ly = uint(int(gtid.y) + 2 + dy);
                uint2 qDN = sDepthNormal[ly][lx];
                float qDepth = asfloat(qDN.y);
                if (qDepth <= 1e-6) continue;
                float4 qVal = sIndirect[ly][lx];
                vSum += max(qVal.a, 0.0) * w;
                vwSum += w;

                float3 qN = UnpackRtNormal(qDN.x);
                if (dot(centerN, qN) > 0.85)
                {
                    int2 q = px + int2(dx, dy);
                    int2 qFull = halfRes ? min(q * 2 + halfOff, fullMax) : q;
                    float4 qClip = float4(float2(qFull), qDepth, 1.0);
                    if (abs(dot(qClip, planeSidePx)) <= maxStatsPlaneDist * max(dot(qClip, planeScalePx), 1e-7))
                    {
                        lSum += RtGatherLuma(max(qVal.rgb, float3(0.0))) * w;
                        lwSum += w;
                    }
                }
            }
            else
            {
                int2 q = px + int2(dx, dy);
                if (any(q < 0) || any(q > maxPx)) continue;
                if (Push.StepSize == 2u)
                {
                    uint2 qDN = DepthNormalTex.Load(int3(q, 0));
                    float qDepth = asfloat(qDN.y);
                    if (qDepth <= 1e-6) continue;
                    float4 qVal = InIndirectTex.Load(int3(q, 0));
                    vSum += max(qVal.a, 0.0) * w;
                    vwSum += w;

                    float3 qN = UnpackRtNormal(qDN.x);
                    if (dot(centerN, qN) > 0.85)
                    {
                        int2 qFull = halfRes ? min(q * 2 + halfOff, fullMax) : q;
                        float4 qClip = float4(float2(qFull), qDepth, 1.0);
                        if (abs(dot(qClip, planeSidePx)) <= maxStatsPlaneDist * max(dot(qClip, planeScalePx), 1e-7))
                        {
                            lSum += RtGatherLuma(max(qVal.rgb, float3(0.0))) * w;
                            lwSum += w;
                        }
                    }
                }
                else
                {
                    // With IndirectTiles, skipped neighbor tiles can hold stale InIndirectTex values,
                    // so validate DepthNormal before reading variance.
                    if (IndirectTiles && asfloat(DepthNormalTex.Load(int3(q, 0)).y) <= 1e-6) continue;
                    float4 qVal = InIndirectTex.Load(int3(q, 0));
                    if (!IndirectTiles && qVal.a < 0.0) continue;
                    vSum += max(qVal.a, 0.0) * w;
                    vwSum += w;
                }
            }
        }
    }
    float filteredVar = vSum * rcp(max(vwSum, 1e-5));
    float guideLuma = lSum * rcp(max(lwSum, 1e-5));

    float4 moments = MomentsTex.Load(int3(px, 0));
    float hitT = moments.w;

    // Contact-shadow preservation: tighten spatial and luma weights only for true contact shadows (< 0.65 m)
    // or tight glossy lobes (moments.w < 0.65), ramping in with history confidence so hallway walls (1-2 m) still get
    // full wide wavelet filtering and freshly-reset frames smooth out 1-spp speckles cleanly.
    float histConf = saturate((moments.z - 1.0) / 5.0);
    // On step 1 (and step 2 while history is fresh), guide luminance edge-stopping with the 3x3 pre-filtered luminance
    // so isolated speckles/blotches cannot lock out their neighbors as sharp edges.
    float edgeCenterLuma = Push.StepSize == 1u ? guideLuma
        : (Push.StepSize == 2u ? lerp(guideLuma, centerLuma, histConf) : centerLuma);
    float hitScale = saturate(hitT / 0.65);
    float hitTighten = lerp(1.0, 0.0, hitScale) * histConf;
    float phiL = max(3.5 * sqrt(max(filteredVar, 0.0)) * lerp(0.50, 1.0, hitScale), 0.025 * Push.InvExposure);
    // The variance isn't known in the first frames. The rare rays that found light would pass for outliers and drop out,
    // which leaves the picture too dark.
    phiL /= max(histConf, 0.001);
    float depthSigma = max(0.045, 0.015 * viewDist) * float(Push.StepSize);
    float maxPlaneDist = 12.0 * depthSigma;
    float invDepthSigma = rcp(depthSigma);
    float invPhiL = rcp(phiL);

    int radius = Push.KernelRadius > 1u ? 2 : 1;
    int step = int(Push.StepSize);
    float hitTightenScaled = hitTighten * 0.35 * float(step);

    float wCenter = radius == 2 ? (Kernel1D_5[0] * Kernel1D_5[0]) : (Kernel1D_3[0] * Kernel1D_3[0]);
    float3 sumRad = centerRad * wCenter;
    float sumVar = centerVar * wCenter * wCenter;
    float sumW = wCenter;

    for (int dy = -radius; dy <= radius; dy++)
    {
        float wy = radius == 2 ? Kernel1D_5[abs(dy)] : Kernel1D_3[abs(dy)];
        for (int dx = -radius; dx <= radius; dx++)
        {
            if (dx == 0 && dy == 0) continue;

            uint2 qDN;
            int2 q;
            if (Push.StepSize == 1u)
            {
                uint lx = uint(int(gtid.x) + 2 + dx);
                uint ly = uint(int(gtid.y) + 2 + dy);
                qDN = sDepthNormal[ly][lx];
                q = px + int2(dx, dy);
            }
            else
            {
                q = px + int2(dx, dy) * step;
                if (q.x < 0 || q.y < 0 || q.x > maxPx.x || q.y > maxPx.y) continue;
                qDN = DepthNormalTex.Load(int3(q, 0));
            }

            float qDepth = asfloat(qDN.y);
            if (qDepth <= 1e-6) continue;

            float3 qN = UnpackRtNormal(qDN.x);
            float nDot = saturate(dot(centerN, qN));
            if (nDot < 0.83) continue; // to the power of 64 it weighs less than the 1e-6 below

            int2 qFull = halfRes ? min(q * 2 + halfOff, fullMax) : q;
            float4 qClip = float4(float2(qFull), qDepth, 1.0);
            float absSide = abs(dot(qClip, planeSidePx));
            float denom = max(dot(qClip, planeScalePx), 1e-7);
            if (absSide > maxPlaneDist * denom) continue; // e^-12 weighs less than that too
            float planeDist = absSide * rcp(denom);

            float4 qVal = Push.StepSize == 1u
                ? sIndirect[uint(int(gtid.y) + 2 + dy)][uint(int(gtid.x) + 2 + dx)]
                : InIndirectTex.Load(int3(q, 0));
            float3 qRad = max(qVal.rgb, float3(0.0));
            float qLuma = RtGatherLuma(qRad);

            float offsetDist = length(float2(dx, dy));
            float falloff = planeDist * invDepthSigma + abs(edgeCenterLuma - qLuma) * invPhiL + offsetDist * hitTightenScaled;

            float wx = radius == 2 ? Kernel1D_5[abs(dx)] : Kernel1D_3[abs(dx)];
            float n2 = nDot * nDot;
            float n4 = n2 * n2;
            float n8 = n4 * n4;
            float n16 = n8 * n8;
            float n32 = n16 * n16;
            float n64 = n32 * n32;
            float w = wx * wy * n64 * exp(-falloff);
            if (w <= 1e-6) continue;

            sumRad += qRad * w;
            sumVar += max(qVal.a, 0.0) * w * w;
            sumW += w;
        }
    }

    float invW = rcp(max(sumW, 1e-6));
    float3 outRad = sumRad * invW;
    float outVar = sumVar * invW * invW;
    OutIndirect[uint2(px)] = float4(max(outRad, float3(0.0)), clamp(outVar, 0.0, 64.0));
}
