// Turns the living blade counts of grass_vis_bake into indirect mesh dispatch arguments (32 blades per group).
import grass_common;

[[vk::binding(21, 0)]] RWStructuredBuffer<uint> Counters;

[shader("compute")]
[numthreads(GrassBuckets, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    uint count = min(Counters[GrassCount(id.x)], GrassVisBladeCapacity);
    uint groups = (count + 31u) / 32u;
    // At least one group, as an indirect mesh dispatch of none hangs the GPU on RADV.
    Counters[id.x * 4u] = max(groups, 1u);
    Counters[id.x * 4u + 1u] = 1u;
    Counters[id.x * 4u + 2u] = 1u;
    Counters[GrassCount(id.x)] = count;
}
