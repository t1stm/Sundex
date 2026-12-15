// Back-to-front GPU bitonic sort and indirect draw emission for visible transparent instances.
// Mode 0: single-workgroup LDS bitonic sort + emit for <= 1024 instances (8 KiB groupshared).
// Modes 1..3: multi-dispatch global bitonic sort + emit for > 1024 instances.
struct TransparentSortPush
{
    uint Mode;
    uint MaxInstances;
    uint ParamK;
    uint ParamJ;
};
[[vk::push_constant]] ConstantBuffer<TransparentSortPush> Push;

[[vk::binding(2, 0)]] RWStructuredBuffer<uint2> VisibleEntries; // (SortKey, InstanceId)
[[vk::binding(3, 0)]] StructuredBuffer<uint> VisibleCount;
[[vk::binding(4, 0)]] StructuredBuffer<uint> InstanceBatch;
[[vk::binding(5, 0)]] StructuredBuffer<uint> VertexTemplate;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> SortedInstanceIds;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> SortedCommands;

groupshared uint2 sData[1024];

void EmitDraw(uint slot, uint inst)
{
    uint batch = InstanceBatch[inst];
    uint tmplBase = batch * 5u;
    uint cmdBase = slot * 5u;
    SortedInstanceIds[slot] = inst;
    SortedCommands[cmdBase + 0u] = VertexTemplate[tmplBase + 0u]; // indexCount
    SortedCommands[cmdBase + 1u] = 1u;                            // instanceCount
    SortedCommands[cmdBase + 2u] = VertexTemplate[tmplBase + 2u]; // firstIndex
    SortedCommands[cmdBase + 3u] = VertexTemplate[tmplBase + 3u]; // vertexOffset
    SortedCommands[cmdBase + 4u] = slot;                          // firstInstance
}

bool ShouldSwap(uint2 a, uint2 b, bool ascending)
{
    bool aGtB = (a.x > b.x) || (a.x == b.x && a.y > b.y);
    bool aLtB = (a.x < b.x) || (a.x == b.x && a.y < b.y);
    return ascending ? aGtB : aLtB;
}

[shader("compute")]
[numthreads(512, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint groupIndex : SV_GroupIndex)
{
    uint count = min(VisibleCount[0], Push.MaxInstances);

    if (Push.Mode == 0u)
    {
        if (count == 0u) return;

        uint n = 1u;
        while (n < count && n < 1024u) n <<= 1u;

        uint iA = groupIndex;
        uint iB = groupIndex + 512u;
        sData[iA] = iA < count ? VisibleEntries[iA] : uint2(0xFFFFFFFFu, 0xFFFFFFFFu);
        sData[iB] = iB < count ? VisibleEntries[iB] : uint2(0xFFFFFFFFu, 0xFFFFFFFFu);
        GroupMemoryBarrierWithGroupSync();

        uint halfN = n >> 1u;
        for (uint k = 2u; k <= n; k <<= 1u)
        {
            for (uint j = k >> 1u; j > 0u; j >>= 1u)
            {
                if (groupIndex < halfN)
                {
                    uint low = groupIndex & (j - 1u);
                    uint i0 = ((groupIndex - low) << 1u) | low;
                    uint i1 = i0 | j;
                    bool ascending = ((i0 & k) == 0u);
                    uint2 a = sData[i0];
                    uint2 b = sData[i1];
                    if (ShouldSwap(a, b, ascending))
                    {
                        sData[i0] = b;
                        sData[i1] = a;
                    }
                }
                GroupMemoryBarrierWithGroupSync();
            }
        }

        if (iA < count) EmitDraw(iA, sData[iA].y);
        if (iB < count) EmitDraw(iB, sData[iB].y);
        return;
    }

    if (Push.Mode == 1u)
    {
        uint idx = tid.x;
        if (idx >= count && idx < Push.ParamK)
            VisibleEntries[idx] = uint2(0xFFFFFFFFu, 0xFFFFFFFFu);
        return;
    }

    if (Push.Mode == 2u)
    {
        if (count <= 1u) return;
        uint t = tid.x;
        uint halfN = Push.MaxInstances >> 1u;
        if (t >= halfN) return;
        uint k = Push.ParamK;
        uint j = Push.ParamJ;
        uint low = t & (j - 1u);
        uint i0 = ((t - low) << 1u) | low;
        uint i1 = i0 | j;
        bool ascending = ((i0 & k) == 0u);
        uint2 a = VisibleEntries[i0];
        uint2 b = VisibleEntries[i1];
        if (ShouldSwap(a, b, ascending))
        {
            VisibleEntries[i0] = b;
            VisibleEntries[i1] = a;
        }
        return;
    }

    if (Push.Mode == 3u)
    {
        uint idx = tid.x;
        if (idx < count)
            EmitDraw(idx, VisibleEntries[idx].y);
    }
}
