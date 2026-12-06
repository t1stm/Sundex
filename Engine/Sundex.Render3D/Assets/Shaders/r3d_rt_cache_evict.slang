// Phase 5 RTGI Pass 2: Evict stale cells and compact active cells into ActiveCellList + indirect dispatch args.
// Uses workgroup-shared compaction so global atomics execute at most once per 256-thread workgroup.
import r3d_rt_cache_common;

[[vk::binding(0, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(1, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(2, 0)]] RWStructuredBuffer<float4> CellData;
[[vk::binding(3, 0)]] StructuredBuffer<RtCacheMeta> CellMeta;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> CellLastUsed;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> ActiveCellList;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> DispatchArgs; // [0]=groupsX, [1]=groupsY(1), [2]=groupsZ(1), [3]=activeCount

struct RtCacheEvictPush
{
    uint FrameIndex;
    uint MaxUpdates;
    uint EvictAge;
    uint ForceClear;
};
[[vk::push_constant]] ConstantBuffer<RtCacheEvictPush> Push;

groupshared uint gsCount;
groupshared uint gsBase;
groupshared uint gsSlots[256];

[shader("compute")]
[numthreads(256, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    if (tid.x == 0u)
    {
        DispatchArgs[1] = 1u;
        DispatchArgs[2] = 1u;
    }

    if (lane == 0u)
    {
        gsCount = 0u;
        gsBase = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    if (tid.x < RT_CACHE_TABLE_SIZE)
    {
        // Rotate table scan origin by an odd prime per frame so no slot range monopolizes MaxUpdates.
        uint slot = (tid.x + Push.FrameIndex * 131071u) & RT_CACHE_TABLE_MASK;

        uint keyLo = HashKeyLo[slot];
        if (keyLo != 0u)
        {
            uint lastUsed = CellLastUsed[slot];
            uint age = Push.FrameIndex >= lastUsed ? (Push.FrameIndex - lastUsed) : 0u;

            if (Push.ForceClear != 0u || age > Push.EvictAge)
            {
                HashKeyLo[slot] = 0u;
                HashKeyHi[slot] = 0u;
                CellData[slot] = float4(0.0, 0.0, 0.0, 0.0);
                CellLastUsed[slot] = 0u;
            }
            else if (age <= 4u)
            {
                float sampleCount = CellData[slot].w;

                // Prioritize newly seeded low-sample cells (update every frame); stripe converged distant LOD cells.
                uint stride = 1u;
                if (sampleCount >= 4.0)
                {
                    uint packed = CellMeta[slot].PackedNormalLodFlags;
                    uint lod = (packed >> 24u) & 7u;
                    stride = lod <= 1u ? 1u : (lod <= 3u ? 2u : 4u);
                    if (age > 1u) stride *= 2u;
                }

                if (((slot + Push.FrameIndex) % stride) == 0u)
                {
                    uint localIdx;
                    InterlockedAdd(gsCount, 1u, localIdx);
                    gsSlots[localIdx] = slot;
                }
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    uint count = gsCount;
    if (count == 0u) return;

    if (lane == 0u)
    {
        InterlockedAdd(DispatchArgs[3], count, gsBase);
        uint endIdx = min(gsBase + count, Push.MaxUpdates);
        if (endIdx > 0u)
        {
            uint neededGroups = (endIdx + 63u) >> 6u;
            InterlockedMax(DispatchArgs[0], neededGroups);
        }
    }

    GroupMemoryBarrierWithGroupSync();

    if (lane < count)
    {
        uint dstIdx = gsBase + lane;
        if (dstIdx < Push.MaxUpdates)
            ActiveCellList[dstIdx] = gsSlots[lane];
    }
}
