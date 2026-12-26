// Phase 6 RTGI Pass 3: Edge-stopping à-trous wavelet spatial denoiser (3x ping-pong, step sizes 1, 2, 4).
// Filters temporally accumulated indirect irradiance weighted by depth plane distance, normal power
// (pow(saturate(dot(N, qN)), 64)), pre-filtered luminance variance, and hitT (tightens spatial weight
// when hitT is small so trunk-to-ground and rock-to-ground contact shadows stay razor-sharp).
import r3d_rt_gather_common;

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

[[vk::binding(2, 0)]] Sampler2D InIndirectTex;   // rgb = E/Pi, a = variance
[[vk::binding(3, 0)]] Sampler2D MomentsTex;      // z = histLen, w = filteredHitT
[[vk::binding(4, 0)]] Sampler2D DepthNormalTex;  // rgb = unit world N, w = float32 depth (0 = no surface)
[[vk::binding(5, 0)]] RWTexture2D<float4> OutIndirect;

static const float Kernel1D_5[3] = { 0.375, 0.25, 0.0625 }; // [1/16, 1/4, 3/8, 1/4, 1/16]
static const float Kernel1D_3[2] = { 0.5, 0.25 };           // [1/4, 1/2, 1/4]

float3 WorldPos(int2 tracePx, float depth)
{
    uint2 fullSize = uint2(Push.FullWidth, Push.FullHeight);
    int2 fullPx = RtGatherFullPixel(tracePx, Push.FrameIndex, Push.HalfRes != 0u, fullSize);
    return RtGatherWorldPos(fullPx, depth, fullSize, Push.InvViewProj);
}

// 3x3 Gaussian pre-filter of variance (SVGF) and plane-validated luminance guidance for passes 1 and 2.
void ComputeFilteredStats(int2 px, int2 maxPx, float3 centerN, float3 centerPos, float maxPlaneDist, out float filteredVar, out float guideLuma)
{
    static const float gw[3] = { 0.25, 0.5, 0.25 };
    float vSum = 0.0, vwSum = 0.0;
    float lSum = 0.0, lwSum = 0.0;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 q = px + int2(dx, dy);
            if (any(q < 0) || any(q > maxPx)) continue;
            float w = gw[dx + 1] * gw[dy + 1];
            float4 qVal = InIndirectTex.Load(int3(q, 0));
            // Pixels without a surface have no variance to count. After the first pass alpha is negative only there.
            bool surface = qVal.a >= 0.0;
            float4 qDN = float4(0.0);
            if (Push.StepSize <= 2u)
            {
                qDN = DepthNormalTex.Load(int3(q, 0));
                surface = qDN.w > 1e-6;
            }
            if (!surface) continue;
            vSum += max(qVal.a, 0.0) * w;
            vwSum += w;

            if (Push.StepSize <= 2u && dot(centerN, qDN.rgb) > 0.85
                && abs(dot(WorldPos(q, qDN.w) - centerPos, centerN)) <= maxPlaneDist)
            {
                lSum += RtGatherLuma(max(qVal.rgb, float3(0.0))) * w;
                lwSum += w;
            }
        }
    }
    filteredVar = vSum * rcp(max(vwSum, 1e-5));
    guideLuma = lSum * rcp(max(lwSum, 1e-5));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.TraceWidth || tid.y >= Push.TraceHeight) return;

    int2 px = int2(tid.xy);
    int2 maxPx = int2(int(Push.TraceWidth) - 1, int(Push.TraceHeight) - 1);

    float4 centerDN = DepthNormalTex.Load(int3(px, 0));
    float centerDepth = centerDN.w;
    if (centerDepth <= 1e-6)
    {
        OutIndirect[tid.xy] = float4(0.0, 0.0, 0.0, -1.0);
        return;
    }

    float3 centerN = centerDN.rgb;
    float3 centerPos = WorldPos(px, centerDepth);
    float viewDist = length(centerPos - Push.CameraPosNear.xyz);

    float4 centerVal = InIndirectTex.Load(int3(px, 0));
    float3 centerRad = max(centerVal.rgb, float3(0.0));
    float centerVar = max(centerVal.a, 0.0);
    float centerLuma = RtGatherLuma(centerRad);

    float filteredVar, guideLuma;
    ComputeFilteredStats(px, maxPx, centerN, centerPos, max(0.08, 0.02 * viewDist), filteredVar, guideLuma);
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

    int radius = Push.KernelRadius > 1u ? 2 : 1;
    int step = int(Push.StepSize);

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
            int2 q = px + int2(dx, dy) * step;
            if (q.x < 0 || q.y < 0 || q.x > maxPx.x || q.y > maxPx.y) continue;

            float4 qDN = DepthNormalTex.Load(int3(q, 0));
            if (qDN.w <= 1e-6) continue;

            float nDot = saturate(dot(centerN, qDN.rgb));
            if (nDot < 0.83) continue; // to the power of 64 it weighs less than the 1e-6 below

            float3 qPos = WorldPos(q, qDN.w);
            float planeDist = abs(dot(qPos - centerPos, centerN));
            if (planeDist > 12.0 * depthSigma) continue; // e^-12 weighs less than that too

            float4 qVal = InIndirectTex.Load(int3(q, 0));
            float3 qRad = max(qVal.rgb, float3(0.0));
            float qLuma = RtGatherLuma(qRad);

            float offsetDist = length(float2(dx, dy)) * float(step);
            float falloff = planeDist / depthSigma + abs(edgeCenterLuma - qLuma) / phiL + offsetDist * hitTighten * 0.35;

            float wx = radius == 2 ? Kernel1D_5[abs(dx)] : Kernel1D_3[abs(dx)];
            float w = wx * wy * pow(nDot, 64.0) * exp(-falloff);
            if (w <= 1e-6) continue;

            sumRad += qRad * w;
            sumVar += max(qVal.a, 0.0) * w * w;
            sumW += w;
        }
    }

    float invW = rcp(max(sumW, 1e-6));
    float3 outRad = sumRad * invW;
    float outVar = sumVar * invW * invW;
    OutIndirect[tid.xy] = float4(max(outRad, float3(0.0)), clamp(outVar, 0.0, 64.0));
}
