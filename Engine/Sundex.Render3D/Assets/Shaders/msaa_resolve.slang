// Tone-weighted (Karis) sub-pixel MSAA HDR resolve.
// Hardware ResolveModeAverageBit averages linear HDR samples in a 1x1 box before tonemapping, so a single bright
// sub-sample on thin foliage or specular edges flashes brightly and jumps sharply across pixel boundaries.
// Weighting each sample by 1 / (1 + exposedLuma) suppresses HDR fireflies while remaining exact on flat color,
// and a tight Blackman-Harris filter over the 4x standard sample positions smooths pixel-boundary crossings.
[[vk::binding(2, 0)]] Sampler2DMS<float4> Hdr;
[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Resolved;

struct MsaaResolvePush
{
    uint2 Size;
    uint Samples;
    float Exposure;
};
[[vk::push_constant]] ConstantBuffer<MsaaResolvePush> Push;

float3 SanitizeHdr(float3 c)
{
    return any(isnan(c)) || any(isinf(c)) ? float3(0.0) : max(c, float3(0.0));
}

float KarisWeight(float3 c, float exposure)
{
    float luma = dot(c, float3(0.2126, 0.7152, 0.0722));
    return rcp(1.0 + luma * exposure);
}

void AccumulateSample(int2 coord, int sampleIdx, float filterWeight, float exposure, inout float3 sum, inout float sumW)
{
    float3 c = SanitizeHdr(Hdr.Load(coord, sampleIdx).rgb);
    float w = filterWeight * KarisWeight(c, exposure);
    sum += c * w;
    sumW += w;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;
    int2 p = int2(tid.xy);
    int2 maxP = int2(Push.Size) - 1;
    float exposure = max(Push.Exposure, 1e-4);

    float3 sum = float3(0.0);
    float sumW = 0.0;

    if (Push.Samples == 4u)
    {
        // Blackman-Harris fit exp(-2.29 * (d / 0.86)^2) over Vulkan's standard 4x sample locations:
        // center 4 samples sit at d = 0.395 px; the nearest sub-sample across each cardinal edge sits at d = 0.637 px.
        const float wCenter = 0.616;
        const float wEdge = 0.285;
        AccumulateSample(p, 0, wCenter, exposure, sum, sumW);
        AccumulateSample(p, 1, wCenter, exposure, sum, sumW);
        AccumulateSample(p, 2, wCenter, exposure, sum, sumW);
        AccumulateSample(p, 3, wCenter, exposure, sum, sumW);

        AccumulateSample(min(p + int2(1, 0), maxP), 2, wEdge, exposure, sum, sumW);
        AccumulateSample(max(p - int2(1, 0), 0), 1, wEdge, exposure, sum, sumW);
        AccumulateSample(min(p + int2(0, 1), maxP), 0, wEdge, exposure, sum, sumW);
        AccumulateSample(max(p - int2(0, 1), 0), 3, wEdge, exposure, sum, sumW);
    }
    else
    {
        for (uint s = 0u; s < Push.Samples; s++)
            AccumulateSample(p, int(s), 1.0, exposure, sum, sumW);
    }

    Resolved[tid.xy] = float4(sum / max(sumW, 1e-6), 1.0);
}
