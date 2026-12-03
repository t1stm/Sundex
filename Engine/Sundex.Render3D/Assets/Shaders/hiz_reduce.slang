// One Hi-Z level from the level above it, keeping the farthest depth of each 2x2.
[[vk::binding(2, 0)]] RWTexture2D<float> Source;
[[vk::binding(3, 0)]] RWTexture2D<float> Destination;

struct HiZPush { uint2 DestinationSize; uint2 SourceSize; };
[[vk::push_constant]] ConstantBuffer<HiZPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.DestinationSize)) return;
    uint2 a = min(tid.xy * 2u, Push.SourceSize - 1u);
    uint2 b = min(tid.xy * 2u + 1u, Push.SourceSize - 1u);
    Destination[tid.xy] = min(min(Source[a], Source[uint2(b.x, a.y)]), min(Source[uint2(a.x, b.y)], Source[b]));
}
