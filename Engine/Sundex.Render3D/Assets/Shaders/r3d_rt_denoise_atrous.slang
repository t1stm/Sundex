// Phase 6 RTGI Pass 3: Edge-stopping à-trous wavelet spatial denoiser (3x ping-pong, step sizes 1, 2, 4).
// Filters temporally accumulated indirect irradiance weighted by depth plane distance, normal power
// (pow(saturate(dot(N, qN)), 64)), pre-filtered luminance variance, and hitT (tightens spatial weight
// when hitT is small so trunk-to-ground and rock-to-ground contact shadows stay razor-sharp).
import sundex;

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
};
[[vk::push_constant]] ConstantBuffer<RtAtrousPush> Push;

[[vk::binding(2, 0)]] Sampler2D InIndirectTex;   // rgb = E/Pi, a = variance
[[vk::binding(3, 0)]] Sampler2D MomentsTex;      // w = filteredHitT
[[vk::binding(4, 0)]] Sampler2D DepthNormalTex;  // rgb = unit world N, w = float32 depth
[[vk::binding(5, 0)]] RWTexture2D<float4> OutIndirect;

static const int2 CheckerOffsets[4] = {
    int2(0, 0), int2(1, 1), int2(1, 0), int2(0, 1)
};

static const float Kernel1D_5[3] = { 0.375, 0.25, 0.0625 }; // [1/16, 1/4, 3/8, 1/4, 1/16]
static const float Kernel1D_3[2] = { 0.5, 0.25 };           // [1/4, 1/2, 1/4]

float Luma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

int2 TraceToFullPx(int2 tracePx)
{
    int2 fullMax = int2(int(Push.FullWidth) - 1, int(Push.FullHeight) - 1);
    return Push.HalfRes != 0u
        ? min(tracePx * 2 + CheckerOffsets[Push.FrameIndex & 3u], fullMax)
        : tracePx;
}

float3 ReconstructWorldPos(int2 tracePx, float depth)
{
    int2 fullPx = TraceToFullPx(tracePx);
    float2 uv = (float2(fullPx) + 0.5) / float2(float(Push.FullWidth), float(Push.FullHeight));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 wp = mul(float4(ndc, depth, 1.0), Push.InvViewProj);
    return wp.xyz / max(wp.w, 1e-7);
}

// 3x3 Gaussian pre-filter of variance (SVGF) for stable edge-stopping phiL.
float ComputeFilteredVariance(int2 px, int2 maxPx)
{
    static const float gw[3] = { 0.25, 0.5, 0.25 };
    float sum = 0.0;
    float wSum = 0.0;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 q = clamp(px + int2(dx, dy), int2(0, 0), maxPx);
            float w = gw[dx + 1] * gw[dy + 1];
            sum += max(InIndirectTex.Load(int3(q, 0)).a, 0.0) * w;
            wSum += w;
        }
    }
    return sum * rcp(max(wSum, 1e-5));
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
    if (centerDepth <= 1e-6 || dot(centerDN.rgb, centerDN.rgb) < 0.25)
    {
        OutIndirect[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float3 centerN = centerDN.rgb;
    float3 centerPos = ReconstructWorldPos(px, centerDepth);
    float viewDist = length(centerPos - Push.CameraPosNear.xyz);

    float4 centerVal = InIndirectTex.Load(int3(px, 0));
    float3 centerRad = max(centerVal.rgb, float3(0.0));
    float centerVar = max(centerVal.a, 0.0);
    float centerLuma = Luma(centerRad);

    float filteredVar = ComputeFilteredVariance(px, maxPx);
    float hitT = MomentsTex.Load(int3(px, 0)).w;

    // Contact-shadow preservation: tighten spatial and luma weights when hitT is short (< 2.0 m).
    float hitScale = saturate(hitT / 2.0);
    float hitTighten = lerp(1.0, 0.0, hitScale);
    float phiL = max(3.2 * sqrt(max(filteredVar, 0.0)) * lerp(0.40, 1.0, hitScale), 0.03);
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
            if (qDN.w <= 1e-6 || dot(qDN.rgb, qDN.rgb) < 0.25) continue;

            float nDot = saturate(dot(centerN, qDN.rgb));
            if (nDot < 0.5) continue;
            float wNormal = pow(nDot, 64.0);

            float3 qPos = ReconstructWorldPos(q, qDN.w);
            float planeDist = abs(dot(qPos - centerPos, centerN));
            float wDepth = exp(-planeDist / depthSigma);

            float4 qVal = InIndirectTex.Load(int3(q, 0));
            float3 qRad = max(qVal.rgb, float3(0.0));
            float qLuma = Luma(qRad);
            float wLuma = exp(-abs(centerLuma - qLuma) / phiL);

            float offsetDistSq = float(dx * dx + dy * dy) * float(step * step);
            float wHit = exp(-offsetDistSq * hitTighten * 0.40);

            float wx = radius == 2 ? Kernel1D_5[abs(dx)] : Kernel1D_3[abs(dx)];
            float w = wx * wy * wNormal * wDepth * wLuma * wHit;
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
