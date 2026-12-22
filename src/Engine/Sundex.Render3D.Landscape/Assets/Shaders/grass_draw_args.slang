// Turns the patch counts of grass_cull into arguments for the indirect draws.
import grass_common;

[[vk::binding(21, 0)]] RWStructuredBuffer<uint> Counters;
[[vk::push_constant]] ConstantBuffer<uint4> PatchesPerGroup; // per bucket

[shader("compute")]
[numthreads(GrassBuckets, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    uint count = min(Counters[GrassCount(id.x)], GrassBucketCapacity);
    uint groups = (count + PatchesPerGroup[id.x] - 1u) / PatchesPerGroup[id.x];
    // At least one group, as an indirect mesh dispatch of none hangs the GPU on RADV. It finds no patch to draw.
    Counters[id.x * 4u] = max(groups, 1u);
    Counters[id.x * 4u + 1u] = 1u;
    Counters[id.x * 4u + 2u] = 1u;
    Counters[GrassCount(id.x)] = count;
}
