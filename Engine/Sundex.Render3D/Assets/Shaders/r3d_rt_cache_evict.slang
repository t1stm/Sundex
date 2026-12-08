// Phase 5 RTGI Pass 2: Evict stale/out-of-range cells (to TOMBSTONE), compact active cells into
// ActiveCellList + indirect dispatch args, and (in pass 2) reclaim dead TOMBSTONE slots back to EMPTY
// without ever breaking an active linear probe chain.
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
    float4 CameraPosMaxDist; // xyz = camera world pos, w = global max eviction distance
    uint   FrameIndex;
    uint   MaxUpdates;
    uint   EvictAge;
    uint   Flags;            // bit 0 = ForceClear, bit 1 = CleanupTombstonesPass
};
[[vk::push_constant]] ConstantBuffer<RtCacheEvictPush> Push;

groupshared uint gsCount;
groupshared uint gsBase;
groupshared uint gsSlots[256];

[shader("compute")]
[numthreads(256, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    // Pass 2 (uniform across entire dispatch): reclaim any TOMBSTONE that no live entry's probe chain crosses.
    // Soundness: any live entry L at s = (slot + d) & mask whose probe chain crosses `slot` has
    // probeDist(L) >= d (with 1 <= d < RT_CACHE_MAX_PROBES). By induction from s-1 down to slot+1,
    // no intermediate tombstone needed by L is ever cleared, so thread `slot` always observes L and keeps TOMBSTONE.
    if ((Push.Flags & 2u) != 0u)
    {
        uint slot = tid.x;
        if (slot >= RT_CACHE_TABLE_SIZE) return;
        if (HashKeyLo[slot] != RT_CACHE_TOMBSTONE) return;

        bool needed = false;
        for (uint d = 1u; d < RT_CACHE_MAX_PROBES; d++)
        {
            uint s = (slot + d) & RT_CACHE_TABLE_MASK;
            uint k = HashKeyLo[s];
            if (k == RT_CACHE_EMPTY)
                break;
            if (k == RT_CACHE_TOMBSTONE)
                continue;

            // keyLo == 1u may have been remapped from h0 == 0u or 0xFFFFFFFFu; keep tombstone conservatively.
            if (k == 1u)
            {
                needed = true;
                break;
            }

            uint probeDist = (s - (k & RT_CACHE_TABLE_MASK)) & RT_CACHE_TABLE_MASK;
            if (probeDist >= d)
            {
                needed = true;
                break;
            }
        }

        if (!needed)
            HashKeyLo[slot] = RT_CACHE_EMPTY;
        return;
    }

    // Pass 1: Evict stale/distant cells and compact active cells into ActiveCellList.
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

    bool forceClear = (Push.Flags & 1u) != 0u;

    if (tid.x < RT_CACHE_TABLE_SIZE)
    {
        // Rotate table scan origin by an odd prime per frame so no slot range monopolizes MaxUpdates.
        uint slot = (tid.x + Push.FrameIndex * 131071u) & RT_CACHE_TABLE_MASK;

        uint keyLo = HashKeyLo[slot];
        if (forceClear)
        {
            if (keyLo != RT_CACHE_EMPTY)
            {
                HashKeyLo[slot] = RT_CACHE_EMPTY;
                HashKeyHi[slot] = 0u;
                CellData[slot] = float4(0.0, 0.0, 0.0, 0.0);
                CellLastUsed[slot] = 0u;
            }
        }
        else if (keyLo != RT_CACHE_EMPTY && keyLo != RT_CACHE_TOMBSTONE)
        {
            uint lastUsed = CellLastUsed[slot];
            uint age = Push.FrameIndex >= lastUsed ? (Push.FrameIndex - lastUsed) : 0u;

            RtCacheMeta meta = CellMeta[slot];
            uint lod = (meta.PackedNormalLodFlags >> 24u) & 7u;
            float3 delta = meta.Position - Push.CameraPosMaxDist.xyz;
            float distSq = dot(delta, delta);

            float maxDist = RtCacheLodEvictDist(lod, Push.CameraPosMaxDist.w);
            uint maxAge = Push.EvictAge;
            if (distSq > 64.0 * 64.0)
                maxAge = min(maxAge, 28u);
            else if (distSq > 32.0 * 32.0)
                maxAge = min(maxAge, 36u);

            bool evict = (distSq > maxDist * maxDist) || (age > maxAge);
            float sampleCount = 0.0;
            if (!evict && (age <= 4u || age > 8u))
            {
                sampleCount = CellData[slot].w;
                // Dead unpopulated placeholders (sampleCount == 0, age > 8) always miss lookups
                // and are ineligible for ActiveCellList (age > 4); evict immediately.
                if (age > 8u && sampleCount <= 0.0)
                    evict = true;
            }

            if (evict)
            {
                HashKeyLo[slot] = RT_CACHE_TOMBSTONE;
                HashKeyHi[slot] = 0u;
                CellData[slot] = float4(0.0, 0.0, 0.0, 0.0);
                CellLastUsed[slot] = 0u;
            }
            else if (age <= 4u)
            {
                // Prioritize newly seeded low-sample cells (update every frame); stripe converged distant LOD cells.
                uint stride = 1u;
                if (sampleCount >= 4.0)
                {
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
