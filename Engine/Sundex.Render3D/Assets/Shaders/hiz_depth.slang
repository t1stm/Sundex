// Hi-Z level 0 from the depth buffer: each texel keeps the farthest (smallest, reversed-Z) depth it covers.
[[vk::binding(2, 0)]] Sampler2D Depth;
[[vk::binding(3, 0)]] RWTexture2D<float> Destination;

struct HiZPush { uint2 DestinationSize; uint2 SourceSize; };
[[vk::push_constant]] ConstantBuffer<HiZPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.DestinationSize)) return;
    float2 scale = float2(Push.SourceSize) / float2(Push.DestinationSize);
    uint2 lo = uint2(float2(tid.xy) * scale);
    uint2 hi = min(uint2(ceil(float2(tid.xy + 1u) * scale)), Push.SourceSize) - 1u;
    float farthest = 1.0;
    for (uint y = lo.y; y <= hi.y; y++)
        for (uint x = lo.x; x <= hi.x; x++)
            farthest = min(farthest, Depth.Load(int3(int(x), int(y), 0)).r);
    Destination[tid.xy] = farthest;
}
