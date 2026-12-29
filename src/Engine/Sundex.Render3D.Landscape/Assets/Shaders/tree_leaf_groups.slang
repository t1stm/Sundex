// Picks the leaf cards each mesh group draws, for the tree leaf passes, which include this file. A pass defines
// DrawsLeaf(place, perGroup, out idx): whether it draws the card at a place in the dispatch, and that card's record.
// The task stage packs the drawn cards together; with NO_TASK the mesh groups do it themselves.
[[vk::binding(11, 0)]] StructuredBuffer<LeafRecord> Leaves;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;

[[vk::binding(14, 0)]] StructuredBuffer<uint> Drawn;     // of tree_draw_lists
[[vk::binding(15, 0)]] StructuredBuffer<uint> DrawnArgs;

// The card at a place in the current view's list, for GPUs without mesh shaders.
bool DrawnLeaf(uint place, out uint idx)
{
    uint view = Push.Cascade == NoCascade ? 0u : Push.Cascade + 1u;
    bool drawn = place < DrawnArgs[DrawnCounts + view * 2u + 1u];
    idx = drawn ? Drawn[DrawnBase(view, 1u, TreeDraw.MaxSegments, TreeDraw.MaxLeaves) + place] : 0u;
    return drawn;
}

#ifdef NO_TASK
groupshared uint sLeafCount;
groupshared uint sLeafIndices[LeavesPerMeshGroup];

uint PackLeaves(uint group, uint lane)
{
    if (lane == 0u) sLeafCount = 0u;
    GroupMemoryBarrierWithGroupSync();
    uint idx;
    if (lane < LeavesPerMeshGroup && DrawsLeaf(group * LeavesPerMeshGroup + lane, LeavesPerMeshGroup, idx))
    {
        uint slot;
        InterlockedAdd(sLeafCount, 1u, slot);
        sLeafIndices[slot] = idx;
    }
    GroupMemoryBarrierWithGroupSync();
    return sLeafCount;
}

#define LEAF_PAYLOAD
#define GROUP_LEAF_COUNT PackLeaves(groupId.x + groupId.y * MaxGroupsPerDimension, lane)
#define GROUP_LEAF(n) sLeafIndices[n]
#else
struct LeafPayload
{
    uint Indices[LeafTaskGroupSize];
    uint Count;
};

groupshared LeafPayload sPayload;
groupshared uint sWaveCounts[LeafTaskGroupSize / 4u];

[shader("amplification")]
[numthreads(LeafTaskGroupSize, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint idx;
    bool visible = DrawsLeaf((groupId.x + groupId.y * MaxGroupsPerDimension) * LeafTaskGroupSize + lane, LeafTaskGroupSize, idx);
    uint slot = WavePrefixCountBits(visible);
    uint total = WaveActiveCountBits(visible);

    uint laneCount = WaveGetLaneCount();
    if (laneCount < LeafTaskGroupSize)
    {
        uint waveIdx = lane / laneCount;
        uint waveCount = (LeafTaskGroupSize + laneCount - 1u) / laneCount;
        if (WaveIsFirstLane()) sWaveCounts[waveIdx] = total;
        GroupMemoryBarrierWithGroupSync();
        uint baseOffset = 0u;
        total = 0u;
        for (uint w = 0u; w < waveCount; w++)
        {
            uint c = sWaveCounts[w];
            if (w < waveIdx) baseOffset += c;
            total += c;
        }
        slot += baseOffset;
    }

    if (visible) sPayload.Indices[slot] = idx;
    if (lane == 0u) sPayload.Count = total;
    DispatchMesh((total + LeavesPerMeshGroup - 1u) / LeavesPerMeshGroup, 1, 1, sPayload);
}

uint LeavesLeft(uint count, uint group)
{
    uint first = group * LeavesPerMeshGroup;
    count = min(count, LeafTaskGroupSize);
    return count > first ? min(count - first, LeavesPerMeshGroup) : 0u;
}

#define LEAF_PAYLOAD in payload LeafPayload payload,
#define GROUP_LEAF_COUNT LeavesLeft(payload.Count, groupId.x)
#define GROUP_LEAF(n) min(payload.Indices[groupId.x * LeavesPerMeshGroup + (n)], max(TreeDraw.MaxLeaves, 1u) - 1u)
#endif

uint3 LeafTriangle(uint n)
{
    uint v0 = (n >> 1u) * 4u;
    return (n & 1u) == 0u ? uint3(v0, v0 + 1u, v0 + 2u) : uint3(v0, v0 + 2u, v0 + 3u);
}
