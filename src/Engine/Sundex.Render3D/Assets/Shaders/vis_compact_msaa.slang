// vis_compact for 4 samples per pixel: lists the pixels to shade once, and the surfaces of edge pixels.
import vis_common;

[[vk::binding(3, 0)]] Sampler2DMS<uint2> VisBuffer;
[[vk::binding(4, 0)]] StructuredBuffer<VisDispatch> Dispatches;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> Cursors; // laid out as vis_classify's counters
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> Worklist;
[[vk::binding(7, 0)]] [[vk::image_format("r8ui")]] Texture2D<uint> PixelClasses;
[[vk::binding(11, 0)]] Texture2D<uint> EdgeTable;
[[vk::binding(12, 0)]] RWStructuredBuffer<uint2> EdgeWorklist; // the pixel and samples, the place in the pool | [31] whether it covers most

struct VisCompactPush
{
    uint2 Size;
};
[[vk::push_constant]] ConstantBuffer<VisCompactPush> Push;

// The first of count places in a list, from a counter that other waves take from too.
uint Take(uint cursor, uint count)
{
    uint total = WaveActiveSum(count);
    uint start = 0u;
    if (WaveIsFirstLane()) InterlockedAdd(Cursors[cursor], total, start);
    return WaveReadLaneFirst(start) + WavePrefixSum(count);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint2 pixel : SV_DispatchThreadID)
{
    if (any(pixel >= Push.Size)) return;
    uint pixelClass = PixelClasses.Load(int3(int2(pixel), 0));
    bool edge = (pixelClass & VisClassEdge) != 0u;
    uint kind = edge ? 0u : pixelClass & 0xFu;
    uint samples = 0xFu;
    if (kind != 0u && (pixelClass & VisClassSpecial) != 0u)
    {
        uint2 id = VisBuffer.Load(int2(pixel), int(VisClassSample(pixelClass)));
        samples = 0u;
        for (uint s = 0u; s < 4u; s++)
            if (all(VisBuffer.Load(int2(pixel), int(s)) == id)) samples |= 1u << s;
    }

    uint first = 0u;
    uint main = 4u; // the surface that covers most, if compute shades it
    uint masks[4] = { 0u, 0u, 0u, 0u };
    uint kinds[4] = { 0u, 0u, 0u, 0u };
    if (edge)
    {
        uint entry = EdgeTable.Load(int3(int2(pixel), 0));
        first = entry >> 8u;
        for (uint s = 0u; s < 4u; s++)
            if ((pixelClass & (1u << s)) != 0u) masks[VisEdgeSlot(entry, s)] |= 1u << s;
        for (uint i = 0u; i < 4u; i++)
            if (masks[i] != 0u) kinds[i] = VisBuffer.Load(int2(pixel), int(firstbitlow(masks[i]))).x >> 28u;
        if ((pixelClass & VisClassSpecial) == 0u) main = VisEdgeSlot(entry, VisClassSample(pixelClass));
    }

    uint present = WaveActiveBitOr(1u << kind | 1u << kinds[0] | 1u << kinds[1] | 1u << kinds[2] | 1u << kinds[3]);
    for (uint k = 1u; k < VisKinds; k++)
    {
        if ((present & (1u << k)) == 0u) continue;
        uint at = Dispatches[k].First + Take(k, kind == k ? 1u : 0u);
        if (kind == k) Worklist[at] = PackPixel(pixel, samples);

        uint count = 0u;
        for (uint i = 0u; i < 4u; i++) count += kinds[i] == k ? 1u : 0u;
        at = Dispatches[k].EdgeFirst + Take(VisEdgeCounts + k, count);
        for (uint i = 0u; i < 4u; i++)
            if (kinds[i] == k) EdgeWorklist[at++] = uint2(PackPixel(pixel, masks[i]), (first + i) | (i == main ? 1u << 31u : 0u));
    }
}
