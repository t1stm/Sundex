// Turns the visible-instance counts of a draw list's batches into task dispatches, or into indexed draws without mesh
// shaders, one for each batch that has any, so that the passes don't pay for the rest. They stay in batch order, or
// coplanar surfaces would flicker. The dispatches of a bucket start at its first batch. After the counts, Counters gets
// the batch of each dispatch, and then how many each bucket has.
// One dimension holds at most 65535 groups, so the groups wrap into rows of 65535 and the task shader drops the
// tail of the last row.
static const uint MaxGroupsPerDimension = 65535u;
static const uint GroupSize = 64u;

[[vk::binding(4, 0)]] StructuredBuffer<uint4> Batches;
[[vk::binding(5, 0)]] StructuredBuffer<uint> VertexTemplate; // per batch, its indexed draw of no instances
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Commands;
[[vk::binding(10, 0)]] RWStructuredBuffer<uint> Counters;

struct FinalizePush
{
    uint BatchCount;
    uint PairsPerGroup; // (instance, meshlet) pairs: 32 for a task group, 1 for a mesh group without a task stage; 0 for indexed draws
    uint SecondBucket;  // its first batch
};
[[vk::push_constant]] ConstantBuffer<FinalizePush> Push;

groupshared uint sBefore[2];          // visible batches before this group's, per bucket
groupshared uint sVisible[GroupSize]; // 1 for the group's visible batches

uint BucketOf(uint batch) { return batch >= Push.SecondBucket ? 1u : 0u; }

void Write(uint slot, uint batch)
{
    if (Push.PairsPerGroup == 0u)
    {
        for (uint w = 0u; w < 5u; w++) Commands[slot * 5u + w] = w == 1u ? Counters[batch] : VertexTemplate[batch * 5u + w];
        return;
    }
    uint groups = (Counters[batch] * Batches[batch].w + Push.PairsPerGroup - 1u) / Push.PairsPerGroup;
    // At least one group: an indirect task dispatch of zero groups hangs the GPU on RADV. CullMeshlet checks each
    // lane against the batch's visible pairs, so the spare group draws nothing.
    Commands[slot * 3u] = clamp(groups, 1u, MaxGroupsPerDimension);
    Commands[slot * 3u + 1u] = max((groups + MaxGroupsPerDimension - 1u) / MaxGroupsPerDimension, 1u);
    Commands[slot * 3u + 2u] = 1u;
    Counters[Push.BatchCount + slot] = batch;
}

[shader("compute")]
[numthreads(GroupSize, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    uint batch = tid.x;
    uint groupStart = batch - lane;
    if (lane < 2u) sBefore[lane] = 0u;
    GroupMemoryBarrierWithGroupSync();

    // ponytail: every group counts all batches before it, 1/128 of the batches squared. Past about 100k batches, sum
    // blocks in a pass of their own.
    uint before[2] = { 0u, 0u };
    for (uint b = lane; b < groupStart; b += GroupSize)
        if (Counters[b] > 0u) before[BucketOf(b)]++;
    if (before[0] > 0u) InterlockedAdd(sBefore[0], before[0]);
    if (before[1] > 0u) InterlockedAdd(sBefore[1], before[1]);
    bool visible = batch < Push.BatchCount && Counters[batch] > 0u;
    sVisible[lane] = visible ? 1u : 0u;
    GroupMemoryBarrierWithGroupSync();

    uint bucket = BucketOf(batch);
    if (visible)
    {
        uint slot = (bucket == 1u ? Push.SecondBucket : 0u) + sBefore[bucket];
        for (uint l = 0u; l < lane; l++)
            if (BucketOf(groupStart + l) == bucket) slot += sVisible[l];
        Write(slot, batch);
    }

    // The last group knows the totals.
    if (lane < 2u && groupStart + GroupSize >= Push.BatchCount)
    {
        uint count = sBefore[lane];
        for (uint l = 0u; l < GroupSize; l++)
            if (BucketOf(groupStart + l) == lane) count += sVisible[l];
        uint first = lane == 1u ? Push.SecondBucket : 0u;
        uint end = lane == 1u ? Push.BatchCount : Push.SecondBucket;
        // An empty bucket's draw is skipped, but one with nothing visible keeps one dispatch, whose spare group draws nothing.
        if (count == 0u && first < end && Push.PairsPerGroup != 0u)
        {
            Write(first, first);
            count = 1u;
        }
        Counters[Push.BatchCount * 2u + lane] = count;
    }
}
