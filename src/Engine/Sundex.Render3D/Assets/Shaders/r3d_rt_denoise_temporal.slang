// Phase 6 RTGI Pass 2: Spatiotemporal reprojection & variance estimation (Compute, at trace resolution).
// Reprojects current worldPos using PrevViewProj (no forward velocity dependency), validates history with
// 2x2 bilateral depth-plane + normal + world-distance tests, keeps a short history on foliage so wind-blown leaves & grass
// never ghost, drops history where a second, fast one shows that the light changed, and tracks luminance moments
// (mean, mean^2) + hitT.
import r3d_rt_gather_common;
import r3d_rt_light_changes;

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
    float    FastAlpha;       // how much of the fast history each frame replaces
    float    InvExposure;     // scene radiance that displays as 1
    float    FoliageHistory;  // in frames
    float    DeltaTime;
    uint     Pad1;
    uint     Pad2;
};
[[vk::binding(1, 0)]] ConstantBuffer<RtTemporalParams> Params;
[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] Sampler2D RawGatherTex;
[[vk::binding(5, 0)]] Sampler2D PrevIndirectTex;
[[vk::binding(6, 0)]] Sampler2D PrevMomentsTex;
[[vk::binding(7, 0)]] Texture2D<uint2> PrevDepthNormalTex;
[[vk::binding(8, 0)]] RWTexture2D<float4> OutIndirect;     // rgb = accumulated E/Pi, a = variance
[[vk::binding(9, 0)]] RWTexture2D<float4> OutMoments;      // x = m1, y = m2, z = histLen, w = filteredHitT
[[vk::binding(10, 0)]] [[vk::image_format("rg32ui")]] RWTexture2D<uint2> OutDepthNormal; // x = packed oct N, y = asuint(depth) (0 = no surface)
[[vk::binding(11, 0)]] Sampler2D PrevFastTex;
[[vk::binding(12, 0)]] RWTexture2D<float4> OutFast;        // rgb = E/Pi over a few frames, a = root mean square of its luminance
[[vk::binding(13, 0)]] ConstantBuffer<RtLightChanges> Changes;

static const float AntiLagSigmas = 2.5;     // how many standard errors apart the two histories have to be
static const float AntiLagRange = 0.15;     // the relative difference beyond that which drops the slow one entirely
static const float AntiLagNoise = 0.02;     // differences below this, relative and as displayed, never count

int2 FullPixel(int2 tracePx, uint frameIndex)
{
    return RtGatherFullPixel(tracePx, frameIndex, Params.HalfRes != 0u, uint2(Params.FullWidth, Params.FullHeight));
}

float3 WorldPos(int2 fullPx, float depth, float4x4 invViewProj)
{
    return RtGatherWorldPos(fullPx, depth, uint2(Params.FullWidth, Params.FullHeight), invViewProj);
}

// 0 where the slow history still agrees with the fast one, 1 where the light changed since. Both are averaged over the same
// 16 pixels of the previous frame, so that edges in the light cancel out, and compared by the error left in the averages.
float AntiLag(int2 center, int2 traceMax, float3 worldPos, float3 N, float maxPlaneDist, float histLen, float maxHistLen)
{
    float sumFast = 0.0, sumSlow = 0.0, sumVar = 0.0, count = 0.0;
    [unroll]
    for (int y = -3; y <= 3; y += 2)
    {
        [unroll]
        for (int x = -3; x <= 3; x += 2)
        {
            int2 q = center + int2(x, y);
            if (any(q < 0) || any(q > traceMax)) continue;
            uint2 dn = PrevDepthNormalTex.Load(int3(q, 0));
            float qDepth = asfloat(dn.y);
            if (qDepth <= 1e-6) continue;
            float3 qN = UnpackRtNormal(dn.x);
            if (dot(N, qN) < 0.9) continue;
            float3 p = WorldPos(FullPixel(q, Params.PrevFrameIndex), qDepth, Params.PrevInvViewProj);
            if (abs(dot(worldPos - p, N)) > maxPlaneDist) continue;
            float4 fast = PrevFastTex.Load(int3(q, 0));
            float lumaFast = RtGatherLuma(fast.rgb);
            sumFast += lumaFast;
            // Per-pixel temporal variance of 1-frame samples; subtracting the spatial mean would add lighting edges into noise.
            sumVar += max(fast.a * fast.a - lumaFast * lumaFast, 0.0);
            sumSlow += RtGatherLuma(PrevIndirectTex.Load(int3(q, 0)).rgb);
            count += 1.0;
        }
    }
    if (count < 6.0) return 0.0;

    float fast = sumFast / count;
    float slow = sumSlow / count;
    // Effective sample counts of the two EMAs; correct the EMA variance estimator's small-sample bias (1 - 1/N_eff),
    // which otherwise underestimates variance by ~40% at low frame rates where FastAlpha is large.
    float fastFrames = min(histLen, 2.0 / Params.FastAlpha - 1.0);
    float slowFrames = min(histLen, 2.0 * maxHistLen - 1.0);
    float variance = (sumVar / count) / max(1.0 - rcp(max(fastFrames, 1.0)), 0.25); // of one frame's sample
    // Factor of 2.5 accounts for spatial correlation between neighbours that share pre-blur taps, cache cells, and bilinear history.
    float error = sqrt(variance * 2.5 / count * (rcp(fastFrames) + rcp(slowFrames)));
    float brightest = max(fast, slow);
    float excess = abs(fast - slow) - AntiLagSigmas * error - AntiLagNoise * max(brightest, Params.InvExposure);
    return saturate(excess / (AntiLagRange * max(brightest, 1e-6)));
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
        OutDepthNormal[tid.xy] = uint2(0u, 0u);
        OutFast[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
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
        OutDepthNormal[tid.xy] = uint2(0u, 0u);
        OutFast[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    OutDepthNormal[tid.xy] = PackRtDepthNormal(N, depth);

    float4 raw = RawGatherTex.Load(int3(px, 0));
    float3 rawRad = (any(isnan(raw.rgb)) || any(isinf(raw.rgb))) ? float3(0.0) : max(raw.rgb, float3(0.0));
    float rawHitT = (isnan(raw.a) || isinf(raw.a)) ? 180.0 : clamp(raw.a, 0.0, 180.0);

    // 3x3 spatial statistics on RawGather for firefly suppression & newly-disoccluded variance estimation.
    // Track neighbor-only stats and the brightest neighbor separately so 1-2 adjacent fireflies cannot inflate their own clamp.
    int2 traceMax = int2(int(Params.TraceWidth) - 1, int(Params.TraceHeight) - 1);
    float3 sumC = rawRad;
    float3 sumC2 = rawRad * rawRad;
    float rawL = RtGatherLuma(rawRad);
    float sumL = rawL;
    float sumL2 = rawL * rawL;
    float nbSumL = 0.0;
    float nbSumL2 = 0.0;
    float nbMaxL = 0.0;
    float nbCount = 0.0;
    float nCount = 1.0;

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            int2 q = px + int2(dx, dy);
            if (any(q < 0) || any(q > traceMax)) continue;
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
            nbSumL += ql;
            nbSumL2 += ql * ql;
            nbMaxL = max(nbMaxL, ql);
            nbCount += 1.0;
            nCount += 1.0;
        }
    }

    float invN = rcp(nCount);
    float3 meanC = sumC * invN;
    float3 stdC = sqrt(max(sumC2 * invN - meanC * meanC, float3(0.0)));
    float meanL = sumL * invN;
    float spatialVar = max(sumL2 * invN - meanL * meanL, 0.0);
    float nbMeanL = nbCount > 0.0 ? nbSumL / nbCount : meanL;
    float trimmedMeanL = nbCount >= 3.0 ? (nbSumL - nbMaxL) / (nbCount - 1.0) : nbMeanL;
    float nbStdL = nbCount > 0.0 ? sqrt(max(nbSumL2 / nbCount - nbMeanL * nbMeanL, 0.0)) : sqrt(spatialVar);

    float displayUnit = max(Params.InvExposure, 1e-4);

    // Reproject current worldPos into previous frame screen space.
    bool validHistory = false;
    float3 prevRad = float3(0.0);
    float4 prevFast = float4(0.0);
    float antiLag = 0.0;
    float maxHistLen = isFoliage ? Params.FoliageHistory : Params.MaxHistory;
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
                // The pixels that the previous frame traced, which half resolution moves around within its 2x2 blocks.
                float2 prevTraceF = prevUv * float2(Params.FullWidth, Params.FullHeight) - 0.5;
                if (Params.HalfRes != 0u) prevTraceF = (prevTraceF - float2(RtGatherOffset(Params.PrevFrameIndex))) * 0.5;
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
                float4 accFast = float4(0.0);
                float accW = 0.0;

                [unroll]
                for (int k = 0; k < 4; k++)
                {
                    int2 q = baseQ + off[k];
                    if (q.x < 0 || q.y < 0 || q.x > traceMax.x || q.y > traceMax.y) continue;

                    uint2 prevDN = PrevDepthNormalTex.Load(int3(q, 0));
                    float prevDepth = asfloat(prevDN.y);
                    if (prevDepth <= 1e-6) continue;
                    float3 prevN = UnpackRtNormal(prevDN.x);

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
                    accFast += PrevFastTex.Load(int3(q, 0)) * w;
                    accW += w;
                }

                if (accW > 1e-4)
                {
                    float invW = rcp(accW);
                    prevRad = accRad * invW;
                    prevMoments = accMom * invW;
                    prevFast = accFast * invW;
                    validHistory = true;
                    if (!isFoliage && prevMoments.z > 3.0)
                        antiLag = AntiLag(int2(round(prevTraceF)), traceMax, worldPos, N, maxPlaneDist, prevMoments.z, maxHistLen);
                }
            }
        }
    }

    // Local-luminance & history-aware firefly suppression:
    // On settled surfaces we know the local brightness (even when a bright flashlight spot elsewhere lowers auto-exposure),
    // so the floor stays tight (0.002 * displayUnit) instead of letting 0.04 * displayUnit blotches through on dark walls.
    // Right after a light jump or disocclusion, keep the clamp generous so rare first-frame bounce rays don't lose energy.
    float heldFrames = RtLightChangeFrames(Changes, worldPos, 8.0, Params.DeltaTime);
    bool freshJump = heldFrames < 2.2;
    bool settled = validHistory && !freshJump && prevMoments.z >= 3.0;
    float refL = settled ? max(RtGatherLuma(prevRad), trimmedMeanL) : trimmedMeanL;
    float fireflyFloor = (settled ? 0.003 : 1.2) * displayUnit;
    float fireflySlack = (settled ? 0.001 : 0.5) * displayUnit;
    // Allow up to ~10x local mean so legitimate 1-spp rays hitting a small flashlight bounce spot (~10% hemisphere) stay unbiased,
    // while still crushing dark-wall 2nd-bounce fireflies (100x-2000x local mean) before the 8-tap pre-blur.
    float maxFireflyL = max(refL * (settled ? 10.0 : 12.0) + nbStdL * (settled ? 4.0 : 4.0) + fireflySlack, fireflyFloor);
    if (rawL > maxFireflyL)
        rawRad *= maxFireflyL / max(rawL, 1e-5);

    // NRD ReBLUR-style plane-validated spatial pre-blur on RawGather BEFORE temporal accumulation:
    // uses 8 taps (radius 2.5 px) in steady state / smooth motion and widens to 16 taps (up to 10 px) only on truly
    // freshly-reset or disoccluded pixels so toggle frames stay smooth without slowing continuous camera motion.
    if (!isFoliage && rawHitT > 0.05)
    {
        float freshness = saturate(1.0 - min(heldFrames, validHistory ? prevMoments.z : 1.0) / 8.0);
        float contactAllow = saturate(rawHitT / 0.5);
        float preRadius = lerp(2.5 * contactAllow, 10.0, freshness);
        if (preRadius >= 0.75)
        {
            uint tapCount = (heldFrames < 1.5 || !validHistory) ? 16u : (freshness > 0.25 ? 8u : 4u);
            float prePlaneDist = max(0.08, 0.02 * viewDist);
            float ign = frac(52.9829189 * frac(dot(
                float2(px) + float2(5.588238, 17.1319) * float(Params.FrameIndex & 63u),
                float2(0.06711056, 0.00583715))));
            float baseAngle = ign * 6.2831853;

            float3 preSum = rawRad;
            float preW = 1.0;
            for (uint i = 0u; i < tapCount; i++)
            {
                float r = sqrt((float(i) + 0.5) / float(tapCount)) * preRadius;
                float a = float(i) * 2.39996323 + baseAngle;
                int2 off = int2(round(r * float2(cos(a), sin(a))));
                if (off.x == 0 && off.y == 0) continue;
                int2 q = px + off;
                if (any(q < 0) || any(q > traceMax)) continue;

                int2 qFull = FullPixel(q, Params.FrameIndex);
                float qDepth = DepthTex.Load(int3(qFull, 0)).r;
                if (qDepth <= 1e-6) continue;
                float4 qNr = NormalRoughnessTex.Load(int3(qFull, 0));
                float qLenSq = dot(qNr.rgb, qNr.rgb);
                if (qLenSq < 1e-4 || qNr.a > 1.1) continue;
                float3 qN = qNr.rgb * rsqrt(qLenSq);
                float nDot = dot(N, qN);
                if (nDot < 0.90) continue;

                float3 qPos = WorldPos(qFull, qDepth, Params.InvViewProj);
                if (length(qPos - Params.CameraPosNear.xyz) > Params.FgTraceMaxDist) continue;
                float pDist = abs(dot(qPos - worldPos, N));
                if (pDist > prePlaneDist) continue;

                float3 qRad = max(RawGatherTex.Load(int3(q, 0)).rgb, float3(0.0));
                if (any(isnan(qRad)) || any(isinf(qRad))) continue;
                float ql = RtGatherLuma(qRad);
                if (ql > maxFireflyL)
                    qRad *= maxFireflyL / max(ql, 1e-5);

                float rn = r / max(preRadius, 1.0);
                float w = exp(-1.5 * rn * rn) * saturate((nDot - 0.88) / 0.12) * (1.0 - pDist / prePlaneDist);
                preSum += qRad * w;
                preW += w;
            }
            rawRad = preSum * rcp(preW);
        }
    }

    float luma = RtGatherLuma(rawRad);
    float3 outRad;
    float4 outFast;
    float outM1, outM2, outHistLen, outHitT, outVar;

    if (validHistory)
    {
        // Foliage motion guard: wind-animated leaves/grass keep a short history so swaying crowns never ghost.
        outHistLen = min(prevMoments.z + 1.0, maxHistLen);
        // Lamps that are known to have changed count at once, as the comparison needs a few frames to be sure.
        float fastFrames = rcp(Params.FastAlpha);
        float changed = max(antiLag, saturate(fastFrames / heldFrames));
        outHistLen = min(lerp(outHistLen, min(outHistLen, fastFrames), changed), heldFrames);
        float alpha = rcp(outHistLen);
        float fastAlpha = max(Params.FastAlpha, alpha);
        float3 history = lerp(prevRad, prevFast.rgb, changed);

        // Soft neighborhood anti-ghosting clamp on dynamic foliage / rapid lighting changes.
        float clampSigma = isFoliage ? 2.5 : 4.5;
        float3 minBox = max(meanC - stdC * clampSigma - float3(0.08 * displayUnit), float3(0.0));
        float3 maxBox = meanC + stdC * clampSigma + float3(0.15 * displayUnit);
        history = lerp(history, clamp(history, minBox, maxBox), isFoliage ? 0.45 : 0.20);

        outRad = lerp(history, rawRad, alpha);
        outFast = float4(lerp(prevFast.rgb, rawRad, fastAlpha), sqrt(lerp(prevFast.a * prevFast.a, luma * luma, fastAlpha)));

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
        outFast = float4(rawRad, luma);
        outM1 = luma;
        outM2 = luma * luma;
        outHistLen = 1.0;
        outHitT = rawHitT;
        outVar = max(spatialVar, 0.25 * luma * luma + 0.04 * displayUnit * displayUnit);
    }

    OutIndirect[tid.xy] = float4(max(outRad, float3(0.0)), clamp(outVar, 0.0, 64.0));
    OutMoments[tid.xy] = float4(outM1, outM2, outHistLen, outHitT);
    OutFast[tid.xy] = max(outFast, float4(0.0));
}
