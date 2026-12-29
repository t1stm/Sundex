// Counts the pixels of each kind in the visibility buffer, single-sampled.
import vis_common;

[[vk::binding(3, 0)]] Texture2D<uint2> VisBuffer;
[[vk::binding(4, 0)]] Texture2D<float> Depth;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> Counts; // vis_common; of kind 0 is the sky

struct VisClassifyPush
{
    uint2 Size;
};
[[vk::push_constant]] ConstantBuffer<VisClassifyPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint2 pixel : SV_DispatchThreadID)
{
    if (any(pixel >= Push.Size)) return;
    uint kind = VisBuffer.Load(int3(int2(pixel), 0)).x >> 28u;
    // Most custom geometry writes only depth.
    if (kind == 0u && Depth.Load(int3(int2(pixel), 0)) > 0.0) kind = VisForwardFallback;

    // Each turn counts the lanes that have the first one's kind.
    bool done = false;
    while (!done)
    {
        uint current = WaveReadLaneFirst(kind);
        done = kind == current;
        uint count = WaveActiveCountBits(done);
        if (WaveIsFirstLane()) InterlockedAdd(Counts[current], count);
    }
}
