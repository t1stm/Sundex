// Lists the leaf cards each view draws, for GPUs without mesh shaders. tree_draw_lists_stems lists the stem segments.
import tree_common;

#ifndef LISTS_STEMS
#define LISTS_STEMS 0
#endif

struct ListPush
{
    float4 Camera;
    uint MaxSegments;
    uint MaxLeaves;
};
[[vk::push_constant]] ConstantBuffer<ListPush> Push;

[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(14, 0)]] RWStructuredBuffer<uint> Drawn;
[[vk::binding(15, 0)]] RWStructuredBuffer<uint> DrawnArgs;
#if LISTS_STEMS
[[vk::binding(11, 0)]] StructuredBuffer<StemSegmentRecord> Segments;
static const uint GroupSize = StemTaskGroupSize;
static const uint RecordsPerInstance = 1u;
#else
[[vk::binding(11, 0)]] StructuredBuffer<LeafRecord> Leaves;
static const uint GroupSize = LeafTaskGroupSize;
static const uint RecordsPerInstance = LeavesPerMeshGroup;
#endif

[shader("compute")]
[numthreads(GroupSize, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint place = (groupId.x + groupId.y * MaxGroupsPerDimension) * GroupSize + lane;
#if LISTS_STEMS
    if (place >= min(Counters[CntSegments], Push.MaxSegments)) return;
    StemSegmentRecord record = Segments[place];
#else
    if (place >= min(Counters[CntLeaves], Push.MaxLeaves)) return;
    LeafRecord record = Leaves[place];
#endif
    for (uint view = 0u; view < DrawnViews; view++)
    {
#if LISTS_STEMS
        bool drawn = view == 0u ? (UnpackVisMask(record.Meta) & 1u) != 0u : ShadowDrawsStem(record, view - 1u);
#else
        bool drawn = view == 0u ? (UnpackVisMask(record.Meta) & 1u) != 0u : ShadowDrawsLeaf(record, view - 1u, Push.Camera.xyz);
#endif
        if (!drawn) continue;
        uint list = view * 2u + (1u - LISTS_STEMS);
        uint slot;
        InterlockedAdd(DrawnArgs[DrawnCounts + list], 1u, slot);
        Drawn[DrawnBase(view, 1u - LISTS_STEMS, Push.MaxSegments, Push.MaxLeaves) + slot] = place;
        InterlockedMax(DrawnArgs[list * DrawnArgsWords + 1u], slot / RecordsPerInstance + 1u);
    }
}
