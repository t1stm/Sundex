// NRD ReBLUR-style post-à-trous temporal stabilization pass for diffuse indirect GI.
// Reprojects the previous frame's already-denoised output, clamps it tightly to the current denoised 3x3 plane-validated
// neighborhood (variance clipping, zero ghosting), and blends with LightChanges anti-lag so low-frequency blotch jitter
// disappears while dynamic lights and camera motion remain razor-responsive.
import r3d_rt_gather_common;
import r3d_rt_light_changes;

struct RtStabilizeParams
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
    uint     WriteFullRes;
    float    DeltaTime;
    uint     Pad0;
    uint     Pad1;
};
[[vk::binding(1, 0)]] ConstantBuffer<RtStabilizeParams> Params;
[[vk::binding(2, 0)]] Sampler2D CurrDenoisedTex;
[[vk::binding(3, 0)]] Sampler2D PrevStabilizedTex;
[[vk::binding(4, 0)]] Sampler2D CurrMomentsTex;
[[vk::binding(5, 0)]] Texture2D<uint2> CurrDepthNormalTex;
[[vk::binding(6, 0)]] Texture2D<uint2> PrevDepthNormalTex;
[[vk::binding(7, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(8, 0)]] RWTexture2D<float4> OutStabilized;
[[vk::binding(9, 0)]] RWTexture2D<float4> OutIndirectGi;
[[vk::binding(10, 0)]] ConstantBuffer<RtLightChanges> Changes;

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
    int2 traceMax = int2(int(Params.TraceWidth) - 1, int(Params.TraceHeight) - 1);

    uint2 centerDN = CurrDepthNormalTex.Load(int3(px, 0));
    float centerDepth = asfloat(centerDN.y);
    if (centerDepth <= 1e-6)
    {
        OutStabilized[tid.xy] = float4(0.0);
        if (Params.WriteFullRes != 0u) OutIndirectGi[tid.xy] = float4(0.0);
        return;
    }

    int2 fullPx = FullPixel(px, Params.FrameIndex);
    float3 N = UnpackRtNormal(centerDN.x);
    float3 worldPos = WorldPos(fullPx, centerDepth, Params.InvViewProj);
    float viewDist = length(worldPos - Params.CameraPosNear.xyz);
    bool isFoliage = NormalRoughnessTex.Load(int3(fullPx, 0)).a > 1.1;

    float4 currVal = CurrDenoisedTex.Load(int3(px, 0));
    float3 curr = (any(isnan(currVal.rgb)) || any(isinf(currVal.rgb))) ? float3(0.0) : max(currVal.rgb, float3(0.0));
    float histLen = max(CurrMomentsTex.Load(int3(px, 0)).z, 1.0);
    float heldFrames = RtLightChangeFrames(Changes, worldPos, 8.0, Params.DeltaTime);

    float3 outRad = curr;

    if (Params.HistoryValid != 0u && heldFrames >= 3.0)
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

                float3 accPrev = float3(0.0);
                float accW = 0.0;
                [unroll]
                for (int k = 0; k < 4; k++)
                {
                    int2 q = baseQ + off[k];
                    if (q.x < 0 || q.y < 0 || q.x > traceMax.x || q.y > traceMax.y) continue;

                    uint2 prevDN = PrevDepthNormalTex.Load(int3(q, 0));
                    float prevDepth = asfloat(prevDN.y);
                    if (prevDepth <= 1e-6) continue;
                    float nDot = dot(N, UnpackRtNormal(prevDN.x));
                    if (nDot < 0.90) continue;

                    float3 prevPos = WorldPos(FullPixel(q, Params.PrevFrameIndex), prevDepth, Params.PrevInvViewProj);
                    float pDist = abs(dot(worldPos - prevPos, N));
                    if (pDist > maxPlaneDist || length(worldPos - prevPos) > maxWorldDist) continue;

                    float4 prevVal = PrevStabilizedTex.Load(int3(q, 0));
                    if (prevVal.a <= 0.0 || any(isnan(prevVal.rgb)) || any(isinf(prevVal.rgb))) continue;

                    float w = wBilin[k] * saturate((nDot - 0.88) / 0.12) * (1.0 - pDist / maxPlaneDist);
                    accPrev += max(prevVal.rgb, float3(0.0)) * w;
                    accW += w;
                }

                if (accW > 1e-4)
                {
                    float3 prevStab = accPrev * rcp(accW);

                    // Plane-validated 3x3 denoised neighborhood variance clamp (prevents any ghosting or lag).
                    float3 sumC = curr;
                    float3 sumC2 = curr * curr;
                    float count = 1.0;
                    [unroll]
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        [unroll]
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int2 q = px + int2(dx, dy);
                            if (any(q < 0) || any(q > traceMax)) continue;
                            uint2 qDN = CurrDepthNormalTex.Load(int3(q, 0));
                            float qDepth = asfloat(qDN.y);
                            if (qDepth <= 1e-6 || dot(N, UnpackRtNormal(qDN.x)) < 0.90) continue;
                            float3 qPos = WorldPos(FullPixel(q, Params.FrameIndex), qDepth, Params.InvViewProj);
                            if (abs(dot(qPos - worldPos, N)) > maxPlaneDist) continue;

                            float4 qVal = CurrDenoisedTex.Load(int3(q, 0));
                            if (any(isnan(qVal.rgb)) || any(isinf(qVal.rgb))) continue;
                            float3 qc = max(qVal.rgb, float3(0.0));
                            sumC += qc;
                            sumC2 += qc * qc;
                            count += 1.0;
                        }
                    }

                    float3 meanC = sumC * rcp(count);
                    float3 stdC = sqrt(max(sumC2 * rcp(count) - meanC * meanC, float3(0.0)));
                    float gamma = isFoliage ? 0.6 : (heldFrames < 8.0 ? 0.75 : 1.5);
                    float3 prevClamped = clamp(prevStab,
                        max(meanC - stdC * gamma - float3(1e-4), float3(0.0)),
                        meanC + stdC * gamma + float3(1e-4));

                    float baseAlpha = isFoliage ? 0.5 : 0.14;
                    float alpha = max(baseAlpha, max(rcp(max(heldFrames, 1.0)), rcp(max(histLen, 1.0))));
                    outRad = lerp(prevClamped, curr, alpha);
                }
            }
        }
    }

    float4 result = float4(max(outRad, float3(0.0)), 1.0);
    OutStabilized[tid.xy] = result;
    if (Params.WriteFullRes != 0u) OutIndirectGi[tid.xy] = result;
}
