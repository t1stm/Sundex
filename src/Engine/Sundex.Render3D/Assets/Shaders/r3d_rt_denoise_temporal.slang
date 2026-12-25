// Phase 6 RTGI Pass 2: Spatiotemporal reprojection & variance estimation (Compute, at trace resolution).
// Reprojects current worldPos using PrevViewProj (no forward velocity dependency), validates history with
// 2x2 bilateral depth-plane + normal + world-distance tests, applies a strict foliage motion history cap
// (<= 8 frames) so wind-blown leaves & grass never ghost, and tracks luminance moments (mean, mean^2) + hitT.
import r3d_rt_gather_common;

struct RtTemporalParams
{
    float4x4 InvViewProj;
    float4x4 PrevViewProj;
    float4x4 PrevInvViewProj;
    float4   CameraPosNear;
    uint     FullWidth;
    uint     FullHeight;
    uint     TraceWidth;
    uint     TraceHeight;
    uint     FrameIndex;
    uint     PrevFrameIndex;
    uint     HalfRes;
    uint     HistoryValid;
    float    FgTraceMaxDist;
    float    MaxHistory; // in frames, for what doesn't sway in the wind
    uint     Pad1;
    uint     Pad2;
};
[[vk::binding(1, 0)]] ConstantBuffer<RtTemporalParams> Params;
[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] Sampler2D RawGatherTex;
[[vk::binding(5, 0)]] Sampler2D PrevIndirectTex;
[[vk::binding(6, 0)]] Sampler2D PrevMomentsTex;
[[vk::binding(7, 0)]] Sampler2D PrevDepthNormalTex;
[[vk::binding(8, 0)]] RWTexture2D<float4> OutIndirect;     // rgb = accumulated E/Pi, a = variance
[[vk::binding(9, 0)]] RWTexture2D<float4> OutMoments;      // x = m1, y = m2, z = histLen, w = filteredHitT
[[vk::binding(10, 0)]] RWTexture2D<float4> OutDepthNormal; // rgb = unit world N, w = float32 depth (0 = no surface)

int2 FullPixel(int2 tracePx, uint frameIndex)
{
    return RtGatherFullPixel(tracePx, frameIndex, Params.HalfRes != 0u, uint2(Params.FullWidth, Params.FullHeight));
}

float3 WorldPos(int2 fullPx, float depth, float4x4 invViewProj)
{
    return RtGatherWorldPos(fullPx, depth, uint2(Params.FullWidth, Params.FullHeight), invViewProj);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Params.TraceWidth || tid.y >= Params.TraceHeight) return;

    int2 px = int2(tid.xy);
    int2 fullPx = FullPixel(px, Params.FrameIndex);

    float depth = DepthTex.Load(int3(fullPx, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(fullPx, 0));
    float nrLenSq = dot(nr.rgb, nr.rgb);

    if (depth <= 1e-6 || nrLenSq < 1e-4)
    {
        OutIndirect[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        OutMoments[tid.xy] = float4(0.0, 0.0, 0.0, 180.0);
        OutDepthNormal[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float3 N = nr.rgb * rsqrt(nrLenSq);
    bool isFoliage = nr.a > 1.1;
    float3 worldPos = WorldPos(fullPx, depth, Params.InvViewProj);
    float viewDist = length(worldPos - Params.CameraPosNear.xyz);

    // Hybrid distance gate: zero OutDepthNormal past FgTraceMaxDist so all 3 à-trous passes
    // automatically early-out AND reject out-of-range neighbor taps with zero black-bleed.
    if (viewDist > Params.FgTraceMaxDist)
    {
        OutIndirect[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        OutMoments[tid.xy] = float4(0.0, 0.0, 0.0, 180.0);
        OutDepthNormal[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    OutDepthNormal[tid.xy] = float4(N, depth);

    float4 raw = RawGatherTex.Load(int3(px, 0));
    float3 rawRad = (any(isnan(raw.rgb)) || any(isinf(raw.rgb))) ? float3(0.0) : max(raw.rgb, float3(0.0));
    float rawHitT = (isnan(raw.a) || isinf(raw.a)) ? 180.0 : clamp(raw.a, 0.0, 180.0);

    // 3x3 spatial statistics on RawGather for firefly suppression & newly-disoccluded variance estimation.
    int2 traceMax = int2(int(Params.TraceWidth) - 1, int(Params.TraceHeight) - 1);
    float3 sumC = rawRad;
    float3 sumC2 = rawRad * rawRad;
    float sumL = RtGatherLuma(rawRad);
    float sumL2 = sumL * sumL;
    float nCount = 1.0;

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            int2 q = clamp(px + int2(dx, dy), int2(0, 0), traceMax);
            int2 qFull = FullPixel(q, Params.FrameIndex);
            float qDepth = DepthTex.Load(int3(qFull, 0)).r;
            if (qDepth <= 1e-6) continue;
            float4 qNr = NormalRoughnessTex.Load(int3(qFull, 0));
            float qLenSq = dot(qNr.rgb, qNr.rgb);
            if (qLenSq < 1e-4) continue;
            float3 qN = qNr.rgb * rsqrt(qLenSq);
            if (dot(N, qN) < 0.85) continue;

            float3 qPos = WorldPos(qFull, qDepth, Params.InvViewProj);
            if (length(qPos - Params.CameraPosNear.xyz) > Params.FgTraceMaxDist) continue;
            if (abs(dot(qPos - worldPos, N)) > max(0.12, 0.03 * viewDist)) continue;

            float3 qRad = max(RawGatherTex.Load(int3(q, 0)).rgb, float3(0.0));
            if (any(isnan(qRad)) || any(isinf(qRad))) continue;
            float ql = RtGatherLuma(qRad);
            sumC += qRad;
            sumC2 += qRad * qRad;
            sumL += ql;
            sumL2 += ql * ql;
            nCount += 1.0;
        }
    }

    float invN = rcp(nCount);
    float3 meanC = sumC * invN;
    float3 stdC = sqrt(max(sumC2 * invN - meanC * meanC, float3(0.0)));
    float meanL = sumL * invN;
    float spatialVar = max(sumL2 * invN - meanL * meanL, 0.0);

    // Gentle firefly clamp on the single-spp sample relative to its valid local neighborhood.
    float rawL = RtGatherLuma(rawRad);
    float maxFireflyL = max(meanL * 5.0 + 1.5, 4.0);
    if (rawL > maxFireflyL)
        rawRad *= maxFireflyL / max(rawL, 1e-5);

    // Reproject current worldPos into previous frame screen space.
    bool validHistory = false;
    float3 prevRad = float3(0.0);
    float4 prevMoments = float4(0.0);

    if (Params.HistoryValid != 0u)
    {
        float4 prevClip = mul(float4(worldPos, 1.0), Params.PrevViewProj);
        if (prevClip.w > 1e-5)
        {
            float2 prevNdc = prevClip.xy / prevClip.w;
            float2 prevUv = float2(prevNdc.x * 0.5 + 0.5, 0.5 - prevNdc.y * 0.5);

            if (all(prevUv > float2(0.0)) && all(prevUv < float2(1.0)))
            {
                float2 prevTraceF = prevUv * float2(float(Params.TraceWidth), float(Params.TraceHeight)) - 0.5;
                int2 baseQ = int2(floor(prevTraceF));
                float2 f = frac(prevTraceF);

                float wBilin[4] = {
                    (1.0 - f.x) * (1.0 - f.y),
                    f.x * (1.0 - f.y),
                    (1.0 - f.x) * f.y,
                    f.x * f.y
                };
                int2 off[4] = { int2(0, 0), int2(1, 0), int2(0, 1), int2(1, 1) };

                float maxPlaneDist = max(0.08, 0.02 * viewDist);
                float maxWorldDist = max(0.45, 0.08 * viewDist);

                float3 accRad = float3(0.0);
                float4 accMom = float4(0.0);
                float accW = 0.0;

                [unroll]
                for (int k = 0; k < 4; k++)
                {
                    int2 q = baseQ + off[k];
                    if (q.x < 0 || q.y < 0 || q.x > traceMax.x || q.y > traceMax.y) continue;

                    float4 prevDN = PrevDepthNormalTex.Load(int3(q, 0));
                    float prevDepth = prevDN.w;
                    if (prevDepth <= 1e-6) continue;
                    float3 prevN = prevDN.rgb;

                    float nDot = dot(N, prevN);
                    if (nDot < 0.90) continue;

                    int2 qPrevFull = FullPixel(q, Params.PrevFrameIndex);
                    float3 prevPos = WorldPos(qPrevFull, prevDepth, Params.PrevInvViewProj);

                    float planeDist = abs(dot(worldPos - prevPos, N));
                    if (planeDist > maxPlaneDist) continue;
                    if (length(worldPos - prevPos) > maxWorldDist) continue;

                    float4 pInd = PrevIndirectTex.Load(int3(q, 0));
                    float4 pMom = PrevMomentsTex.Load(int3(q, 0));
                    if (any(isnan(pInd.rgb)) || any(isinf(pInd.rgb)) || pMom.z <= 0.0) continue;

                    float w = wBilin[k] * saturate((nDot - 0.88) / 0.12) * (1.0 - planeDist / maxPlaneDist);
                    accRad += max(pInd.rgb, float3(0.0)) * w;
                    accMom += pMom * w;
                    accW += w;
                }

                if (accW > 1e-4)
                {
                    float invW = rcp(accW);
                    prevRad = accRad * invW;
                    prevMoments = accMom * invW;
                    validHistory = true;
                }
            }
        }
    }

    float luma = RtGatherLuma(rawRad);
    float3 outRad;
    float outM1, outM2, outHistLen, outHitT, outVar;

    if (validHistory)
    {
        // Foliage motion guard: wind-animated leaves/grass cap history to 8 frames so swaying crowns never ghost.
        float maxHistLen = isFoliage ? 8.0 : Params.MaxHistory;
        outHistLen = min(prevMoments.z + 1.0, maxHistLen);
        float alpha = max(rcp(outHistLen), rcp(maxHistLen));

        // Soft neighborhood anti-ghosting clamp on dynamic foliage / rapid lighting changes.
        float clampSigma = isFoliage ? 2.5 : 4.5;
        float3 minBox = max(meanC - stdC * clampSigma - float3(0.08), float3(0.0));
        float3 maxBox = meanC + stdC * clampSigma + float3(0.15);
        float3 clampedPrev = lerp(prevRad, clamp(prevRad, minBox, maxBox), isFoliage ? 0.45 : 0.20);

        outRad = lerp(clampedPrev, rawRad, alpha);

        float momAlpha = max(alpha, 0.12);
        outM1 = lerp(prevMoments.x, luma, momAlpha);
        outM2 = lerp(prevMoments.y, luma * luma, momAlpha);
        float tempVar = max(0.0, outM2 - outM1 * outM1);

        // During the first 4 frames after disocclusion, blend in spatial variance so à-trous cleans noise immediately.
        float disoccBlend = saturate((4.0 - outHistLen) * 0.25);
        outVar = max(tempVar, spatialVar * disoccBlend);

        // Favor shorter hitT slightly so contact shadows tighten promptly after disocclusion.
        float targetHitT = min(rawHitT, prevMoments.w * 1.5 + 0.5);
        outHitT = lerp(prevMoments.w, targetHitT, max(alpha, 0.25));
    }
    else
    {
        outRad = rawRad;
        outM1 = luma;
        outM2 = luma * luma;
        outHistLen = 1.0;
        outHitT = rawHitT;
        outVar = max(spatialVar, 0.25 * luma * luma + 0.04);
    }

    OutIndirect[tid.xy] = float4(max(outRad, float3(0.0)), clamp(outVar, 0.0, 64.0));
    OutMoments[tid.xy] = float4(outM1, outM2, outHistLen, outHitT);
}
