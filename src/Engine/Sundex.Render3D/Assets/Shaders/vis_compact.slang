// Lists the pixels to shade in compute, those of each kind together (vis_build_args) and close ones close by.
import vis_common;

[[vk::binding(3, 0)]] Texture2D<uint2> VisBuffer;
[[vk::binding(4, 0)]] StructuredBuffer<VisDispatch> Dispatches;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> Cursors; // per kind, how many are listed so far
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> Worklist;

struct VisCompactPush
{
    uint2 Size;
};
[[vk::push_constant]] ConstantBuffer<VisCompactPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint2 pixel : SV_DispatchThreadID)
{
    if (any(pixel >= Push.Size)) return;
    uint kind = VisBuffer.Load(int3(int2(pixel), 0)).x >> 28u;
    if (kind == 0u || kind >= VisKinds) return;

    // Each turn lists the lanes that have the first one's kind.
    bool done = false;
    while (!done)
    {
        uint current = WaveReadLaneFirst(kind);
        done = kind == current;
        uint count = WaveActiveCountBits(done);
        uint before = WavePrefixCountBits(done);
        uint start = 0u;
        if (WaveIsFirstLane()) InterlockedAdd(Cursors[current], count, start);
        start = WaveReadLaneFirst(start);
        if (done) Worklist[Dispatches[current].First + start + before] = PackPixel(pixel, 0xFu);
    }
}
