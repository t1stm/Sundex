// Phase 6 RTGI Pass 4 (Half-Res only): Depth + normal bilateral upsample into full-res IndirectGi.
// Samples the 2x2 half-res denoised neighborhood around each full-res pixel using depth plane distance
// and normal similarity, avoiding silhouette bleeding across trunks, foliage, and terrain boundaries.
import r3d_rt_gather_common;

struct RtUpsamplePush
{
    float4x4 InvViewProj;
    float4   CameraPosNear;
    uint     FullWidth;
    uint     FullHeight;
    uint     TraceWidth;
    uint     TraceHeight;
    uint     FrameIndex;
    float    FgTraceMaxDist;
    uint     CacheActive;
    uint     Pad;
};
[[vk::push_constant]] ConstantBuffer<RtUpsamplePush> Push;

[[vk::binding(2, 0)]] Sampler2D FullDepthTex;
[[vk::binding(3, 0)]] Sampler2D FullNormalRoughnessTex;
[[vk::binding(4, 0)]] Sampler2D HalfIndirectTex;
[[vk::binding(5, 0)]] Texture2D<uint2> HalfDepthNormalTex;
[[vk::binding(6, 0)]] RWTexture2D<float4> OutFullIndirect;

float3 WorldPos(int2 fullPx, float depth)
{
    return RtGatherWorldPos(fullPx, depth, uint2(Push.FullWidth, Push.FullHeight), Push.InvViewProj);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.FullWidth || tid.y >= Push.FullHeight) return;

    int2 fullPx = int2(tid.xy);
    float fullDepth = FullDepthTex.Load(int3(fullPx, 0)).r;
    float4 fullNr = FullNormalRoughnessTex.Load(int3(fullPx, 0));
    float nrLenSq = dot(fullNr.rgb, fullNr.rgb);
    if (fullDepth <= 1e-6 || nrLenSq < 1e-4)
    {
        OutFullIndirect[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float3 fullN = fullNr.rgb * rsqrt(nrLenSq);
    float3 fullPos = WorldPos(fullPx, fullDepth);
    float viewDist = length(fullPos - Push.CameraPosNear.xyz);
    if (viewDist > Push.FgTraceMaxDist)
    {
        OutFullIndirect[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    int2 halfMax = int2(int(Push.TraceWidth) - 1, int(Push.TraceHeight) - 1);
    int2 checkerOff = RtGatherOffset(Push.FrameIndex);

    // Map full-res pixel center to half-res grid accounting for this frame's checkerboard offset.
    float2 halfF = (float2(fullPx) - float2(checkerOff)) * 0.5;
    int2 baseH = int2(floor(halfF));
    float2 f = saturate(halfF - float2(baseH));

    float wBilin[4] = {
        (1.0 - f.x) * (1.0 - f.y),
        f.x * (1.0 - f.y),
        (1.0 - f.x) * f.y,
        f.x * f.y
    };
    int2 off[4] = { int2(0, 0), int2(1, 0), int2(0, 1), int2(1, 1) };

    float depthSigma = max(0.06, 0.018 * viewDist);
    float3 sumRad = float3(0.0);
    float sumW = 0.0;

    // Light from another surface is worse than what the radiance cache knows about this one. Without a cache only the open
    // sky's light would be left, which is worse still.
    float leastScore = Push.CacheActive != 0u ? 1e-3 : -1.0;
    float bestFallbackScore = leastScore;
    float3 bestFallbackRad = float3(0.0);

    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 hq = clamp(baseH + off[k], int2(0, 0), halfMax);
        uint2 hDN = HalfDepthNormalTex.Load(int3(hq, 0));
        float hDepth = asfloat(hDN.y);
        if (hDepth <= 1e-6) continue;

        int2 hFullPx = RtGatherFullPixel(hq, Push.FrameIndex, true, uint2(Push.FullWidth, Push.FullHeight));
        float3 hPos = WorldPos(hFullPx, hDepth);
        float planeDist = abs(dot(hPos - fullPos, fullN));
        float nDot = saturate(dot(fullN, UnpackRtNormal(hDN.x)));

        float wDepth = exp(-planeDist / depthSigma);
        float wNormal = pow(nDot, 32.0);
        float score = wDepth * wNormal;
        float w = wBilin[k] * score;

        float3 hRad = max(HalfIndirectTex.Load(int3(hq, 0)).rgb, float3(0.0));
        if (any(isnan(hRad)) || any(isinf(hRad))) continue;

        if (score > bestFallbackScore)
        {
            bestFallbackScore = score;
            bestFallbackRad = hRad;
        }

        if (w > 1e-5)
        {
            sumRad += hRad * w;
            sumW += w;
        }
    }

    float3 result = sumW > 1e-4 ? (sumRad * rcp(sumW)) : bestFallbackRad;
    // Alpha 0 says that there's no light known here, which isn't the same as darkness.
    OutFullIndirect[tid.xy] = float4(max(result, float3(0.0)), bestFallbackScore > leastScore ? 1.0 : 0.0);
}
