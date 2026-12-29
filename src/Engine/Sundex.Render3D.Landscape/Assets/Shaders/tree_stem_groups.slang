// Picks the stem segment each mesh group draws, for the tree stem passes, which include this file. A pass defines
// DrawsStem(place, perGroup, out idx): whether it draws the segment at a place in the dispatch, and that segment's record,
// and StemPatches(idx): how many mesh groups draw it. The task stage packs the drawn segments together; with NO_TASK each
// mesh group tests its own and draws it whole. GROUP_STEM(patch) gives the segment a group draws and which patch of it.
[[vk::binding(11, 0)]] StructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;

[[vk::binding(14, 0)]] StructuredBuffer<uint> Drawn;     // of tree_draw_lists
[[vk::binding(15, 0)]] StructuredBuffer<uint> DrawnArgs;

// The segment at a place in the current view's list, for GPUs without mesh shaders.
uint DrawnStem(uint place)
{
    return Drawn[DrawnBase(Push.Cascade == NoCascade ? 0u : Push.Cascade + 1u, 0u, TreeDraw.MaxSegments, TreeDraw.MaxLeaves) + place];
}

static const uint NoStem = 0xFFFFFFFFu;
#ifdef NO_TASK
static const bool StemsHavePatches = false;
#else
static const bool StemsHavePatches = true;
#endif

#ifdef NO_TASK
groupshared uint sStem;

// One lane tests the segment, so a hidden one goes on the late list once.
uint TestStem(uint group, uint lane, out uint patch)
{
    patch = 0u;
    if (lane == 0u)
    {
        uint idx;
        sStem = DrawsStem(group, 1u, idx) ? idx : NoStem;
    }
    GroupMemoryBarrierWithGroupSync();
    return sStem;
}

#define STEM_PAYLOAD
#define GROUP_STEM(patch) TestStem(groupId.x + groupId.y * MaxGroupsPerDimension, lane, patch)
#else
struct StemPayload
{
    uint Count;
    uint Indices[StemTaskGroupSize];
    uint FirstGroup[StemTaskGroupSize]; // the first mesh group of each segment, ascending
};

groupshared StemPayload sPayload;
groupshared uint2 sWaveTotals[StemTaskGroupSize / 4u]; // .x = segments, .y = mesh groups

[shader("amplification")]
[numthreads(StemTaskGroupSize, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint idx;
    bool visible = DrawsStem((groupId.x + groupId.y * MaxGroupsPerDimension) * StemTaskGroupSize + lane, StemTaskGroupSize, idx);
    uint patches = visible ? StemPatches(idx) : 0u;

    uint slot = WavePrefixCountBits(visible);
    uint firstGroup = WavePrefixSum(patches);
    uint2 waveTotal = uint2(WaveActiveCountBits(visible), WaveActiveSum(patches));

    uint laneCount = WaveGetLaneCount();
    uint2 total = waveTotal;
    if (laneCount < StemTaskGroupSize)
    {
        uint waveIdx = lane / laneCount;
        uint waveCount = (StemTaskGroupSize + laneCount - 1u) / laneCount;
        if (WaveIsFirstLane()) sWaveTotals[waveIdx] = waveTotal;
        GroupMemoryBarrierWithGroupSync();
        uint2 base = uint2(0u, 0u);
        total = uint2(0u, 0u);
        for (uint w = 0u; w < waveCount; w++)
        {
            uint2 wt = sWaveTotals[w];
            if (w < waveIdx) base += wt;
            total += wt;
        }
        slot += base.x;
        firstGroup += base.y;
    }

    if (visible)
    {
        sPayload.FirstGroup[slot] = firstGroup;
        sPayload.Indices[slot] = idx;
    }
    if (lane == 0u) sPayload.Count = total.x;
    DispatchMesh(total.y, 1, 1, sPayload);
}

uint PayloadStem(in StemPayload payload, uint group, out uint patch)
{
    uint slot = 0u;
    for (uint step = StemTaskGroupSize / 2u; step > 0u; step /= 2u)
        if (slot + step < payload.Count && payload.FirstGroup[slot + step] <= group) slot += step;
    patch = group - payload.FirstGroup[slot];
    return min(payload.Indices[slot], max(TreeDraw.MaxSegments, 1u) - 1u);
}

#define STEM_PAYLOAD in payload StemPayload payload,
#define GROUP_STEM(patch) PayloadStem(payload, groupId.x, patch)
#endif
