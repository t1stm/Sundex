// Turns the visible-instance counts of a draw list's batches into task dispatches, or into indexed draws without mesh
// shaders, one for each batch that has any, so that the passes don't pay for the rest. They stay in batch order, or
// coplanar surfaces would flicker. The dispatches of a bucket start at its first batch. After the counts, Counters gets
// the batch of each dispatch, and then how many each bucket has.
// One dimension holds at most 65535 groups, so the groups wrap into rows of 65535 and the task shader drops the
// tail of the last row.
static const uint MaxGroupsPerDimension = 65535u;
static const uint GroupSize = 256u;
static const uint MaxWaves = GroupSize / 4u;

[[vk::binding(4, 0)]] StructuredBuffer<uint4> Batches;
[[vk::binding(5, 0)]] StructuredBuffer<uint> VertexTemplate; // per batch, its indexed draw of no instances
[[vk::binding(6, 0)]] RWStructuredBuffer<uint2> BlockTotals; // per-block visible batch counts / exclusive prefix sums per bucket
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Commands;
[[vk::binding(10, 0)]] RWStructuredBuffer<uint> Counters;

struct FinalizePush
{
    uint BatchCount;
    uint PairsPerGroup; // (instance, meshlet) pairs: 32 for a task group, 1 for a mesh group without a task stage; 0 for indexed draws
    uint SecondBucket;  // its first batch
    uint Mode;          // 0 = single-block finalize, 1 = block counts, 2 = block prefix scan + totals, 3 = scatter
};
[[vk::push_constant]] ConstantBuffer<FinalizePush> Push;

groupshared uint2 sWaveSums[MaxWaves];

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

void FinishBucket(uint bucket, uint count)
{
    uint first = bucket == 1u ? Push.SecondBucket : 0u;
    uint end = bucket == 1u ? Push.BatchCount : Push.SecondBucket;
    // An empty bucket's draw is skipped, but one with nothing visible keeps one dispatch, whose spare group draws nothing.
    if (count == 0u && first < end && Push.PairsPerGroup != 0u)
    {
        Write(first, first);
        count = 1u;
    }
    Counters[Push.BatchCount * 2u + bucket] = count;
}

uint2 LocalPrefixCount(uint lane, bool vis0, bool vis1, out uint2 groupTotal)
{
    uint2 wavePrefix = uint2(WavePrefixCountBits(vis0), WavePrefixCountBits(vis1));
    uint2 waveTotal = uint2(WaveActiveCountBits(vis0), WaveActiveCountBits(vis1));
    uint laneCount = WaveGetLaneCount();
    uint waveIdx = lane / laneCount;
    uint waveCount = (GroupSize + laneCount - 1u) / laneCount;

    if (WaveIsFirstLane()) sWaveSums[waveIdx] = waveTotal;
    GroupMemoryBarrierWithGroupSync();

    uint2 base = uint2(0u, 0u);
    uint2 total = uint2(0u, 0u);
    for (uint w = 0u; w < waveCount; w++)
    {
        uint2 wt = sWaveSums[w];
        if (w < waveIdx) base += wt;
        total += wt;
    }
    groupTotal = total;
    return base + wavePrefix;
}

[shader("compute")]
[numthreads(GroupSize, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (Push.Mode == 0u)
    {
        uint batch = lane;
        bool visible = batch < Push.BatchCount && Counters[batch] > 0u;
        bool vis0 = visible && batch < Push.SecondBucket;
        bool vis1 = visible && batch >= Push.SecondBucket;
        uint2 total;
        uint2 localPrefix = LocalPrefixCount(lane, vis0, vis1, total);
        if (visible)
        {
            uint bucket = BucketOf(batch);
            uint slot = (bucket == 1u ? Push.SecondBucket : 0u) + (bucket == 1u ? localPrefix.y : localPrefix.x);
            Write(slot, batch);
        }
        if (lane < 2u)
            FinishBucket(lane, lane == 1u ? total.y : total.x);
        return;
    }

    if (Push.Mode == 1u)
    {
        uint batch = groupId.x * GroupSize + lane;
        bool visible = batch < Push.BatchCount && Counters[batch] > 0u;
        bool vis0 = visible && batch < Push.SecondBucket;
        bool vis1 = visible && batch >= Push.SecondBucket;
        uint2 waveTotal = uint2(WaveActiveCountBits(vis0), WaveActiveCountBits(vis1));
        uint laneCount = WaveGetLaneCount();
        uint waveIdx = lane / laneCount;
        uint waveCount = (GroupSize + laneCount - 1u) / laneCount;

        if (WaveIsFirstLane()) sWaveSums[waveIdx] = waveTotal;
        GroupMemoryBarrierWithGroupSync();

        if (lane == 0u)
        {
            uint2 total = uint2(0u, 0u);
            for (uint w = 0u; w < waveCount; w++) total += sWaveSums[w];
            BlockTotals[groupId.x] = total;
        }
        return;
    }

    if (Push.Mode == 2u)
    {
        uint numBlocks = (Push.BatchCount + GroupSize - 1u) / GroupSize;
        uint laneCount = WaveGetLaneCount();
        uint waveIdx = lane / laneCount;
        uint waveCount = (GroupSize + laneCount - 1u) / laneCount;
        uint2 running = uint2(0u, 0u);

        for (uint base = 0u; base < numBlocks; base += GroupSize)
        {
            uint idx = base + lane;
            uint2 val = idx < numBlocks ? BlockTotals[idx] : uint2(0u, 0u);
            uint2 wavePrefix = uint2(WavePrefixSum(val.x), WavePrefixSum(val.y));
            uint2 waveTotal = uint2(WaveActiveSum(val.x), WaveActiveSum(val.y));

            if (WaveIsFirstLane()) sWaveSums[waveIdx] = waveTotal;
            GroupMemoryBarrierWithGroupSync();

            uint2 waveBase = uint2(0u, 0u);
            uint2 chunkTotal = uint2(0u, 0u);
            for (uint w = 0u; w < waveCount; w++)
            {
                uint2 wt = sWaveSums[w];
                if (w < waveIdx) waveBase += wt;
                chunkTotal += wt;
            }

            if (idx < numBlocks)
                BlockTotals[idx] = running + waveBase + wavePrefix;
            running += chunkTotal;
            GroupMemoryBarrierWithGroupSync();
        }

        if (lane < 2u)
            FinishBucket(lane, lane == 1u ? running.y : running.x);
        return;
    }

    // Mode 3: scatter visible batches using BlockTotals exclusive prefix sums.
    uint batch = groupId.x * GroupSize + lane;
    bool visible = batch < Push.BatchCount && Counters[batch] > 0u;
    bool vis0 = visible && batch < Push.SecondBucket;
    bool vis1 = visible && batch >= Push.SecondBucket;
    uint2 total;
    uint2 localPrefix = LocalPrefixCount(lane, vis0, vis1, total);
    if (visible)
    {
        uint2 blockBase = BlockTotals[groupId.x];
        uint bucket = BucketOf(batch);
        uint slot = (bucket == 1u ? Push.SecondBucket : 0u)
                  + (bucket == 1u ? blockBase.y + localPrefix.y : blockBase.x + localPrefix.x);
        Write(slot, batch);
    }
}
