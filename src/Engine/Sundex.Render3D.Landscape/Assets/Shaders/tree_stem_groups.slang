// Picks the stem segment each mesh group draws, for the tree stem passes, which include this file. A pass defines
// DrawsStem(place, perGroup, out idx): whether it draws the segment at a place in the dispatch, and that segment's record.
// The task stage packs the drawn segments together; with NO_TASK each mesh group tests its own.
[[vk::binding(11, 0)]] StructuredBuffer<StemSegmentRecord> Segments;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;

static const uint NoStem = 0xFFFFFFFFu;

#ifdef NO_TASK
groupshared uint sStem;

// One lane tests the segment, so a hidden one goes on the late list once.
uint TestStem(uint group, uint lane)
{
    if (lane == 0u)
    {
        uint idx;
        sStem = DrawsStem(group, 1u, idx) ? idx : NoStem;
    }
    GroupMemoryBarrierWithGroupSync();
    return sStem;
}

#define STEM_PAYLOAD
#define GROUP_STEM TestStem(groupId.x + groupId.y * MaxGroupsPerDimension, lane)
#else
struct StemPayload
{
    uint Indices[StemTaskGroupSize];
};

groupshared StemPayload sPayload;
groupshared uint sStemCount;

[shader("amplification")]
[numthreads(StemTaskGroupSize, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane == 0u) sStemCount = 0u;
    GroupMemoryBarrierWithGroupSync();
    uint idx;
    if (DrawsStem((groupId.x + groupId.y * MaxGroupsPerDimension) * StemTaskGroupSize + lane, StemTaskGroupSize, idx))
    {
        uint slot;
        InterlockedAdd(sStemCount, 1u, slot);
        sPayload.Indices[slot] = idx;
    }
    GroupMemoryBarrierWithGroupSync();
    DispatchMesh(sStemCount, 1, 1, sPayload);
}

#define STEM_PAYLOAD in payload StemPayload payload,
#define GROUP_STEM (groupId.x < StemTaskGroupSize ? min(payload.Indices[groupId.x], max(TreeDraw.MaxSegments, 1u) - 1u) : NoStem)
#endif
