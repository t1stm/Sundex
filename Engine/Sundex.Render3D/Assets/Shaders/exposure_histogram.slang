// A centre-weighted histogram of the frame's log2 luminance, for auto exposure. The CPU reads the bins back.
[[vk::binding(2, 0)]] Sampler2D Hdr;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint> Histogram;

struct HistogramPush { uint Width; uint Height; float MinEv; float RangeEv; };
[[vk::push_constant]] ConstantBuffer<HistogramPush> Push;

static const uint Bins = 256;
groupshared uint LocalBins[Bins];

[shader("compute")]
[numthreads(16, 16, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint gi : SV_GroupIndex)
{
    LocalBins[gi] = 0;
    GroupMemoryBarrierWithGroupSync();

    if (tid.x < Push.Width && tid.y < Push.Height)
    {
        float2 uv = (float2(tid.xy) + 0.5) / float2(Push.Width, Push.Height);
        float luminance = dot(Hdr.SampleLevel(uv, 0.0).rgb, float3(0.2126, 0.7152, 0.0722));
        float t = (log2(max(luminance, 1e-9)) - Push.MinEv) / Push.RangeEv;
        uint bin = uint(clamp(t * float(Bins - 1) + 0.5, 0.0, float(Bins - 1)));
        // The centre counts four times as much as the corners.
        float2 offset = (uv - 0.5) * 2.0;
        uint weight = 1u + uint(3.0 * saturate(1.0 - dot(offset, offset)) + 0.5);
        InterlockedAdd(LocalBins[bin], weight);
    }
    GroupMemoryBarrierWithGroupSync();

    if (LocalBins[gi] > 0) InterlockedAdd(Histogram[gi], LocalBins[gi]);
}
