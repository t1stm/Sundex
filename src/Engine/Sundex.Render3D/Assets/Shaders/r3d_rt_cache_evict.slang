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
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> DispatchArgs; // [0]=groupsX (a thread per ray), [1]=groupsY(1), [2]=groupsZ(1), [3]=activeCount

struct RtCacheEvictPush
{
    float4 CameraPosMaxDist; // xyz = camera world pos, w = global max eviction distance
    uint   FrameIndex;
    uint   MaxUpdates;
    uint   EvictAge;
    uint   Flags;            // bit 0 = ForceClear, bit 1 = CleanupTombstonesPass
    uint   RaysPerCell;
};
[[vk::push_constant]] ConstantBuffer<RtCacheEvictPush> Push;

groupshared uint gsColdCount;
groupshared uint gsColdBase;
groupshared uint gsWarmCount;
groupshared uint gsWarmBase;
groupshared uint gsWarmTake;
groupshared uint gsColdSlots[256];
groupshared uint gsWarmSlots[256];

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
        gsColdCount = 0u;
        gsColdBase = Push.MaxUpdates;
        gsWarmCount = 0u;
        gsWarmBase = Push.MaxUpdates;
        gsWarmTake = 0u;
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
                CellData[RtCacheCell(slot)] = float4(0.0, 0.0, 0.0, 0.0);
                CellData[RtCacheCell(slot) + 1u] = float4(0.0, 0.0, 0.0, 0.0);
                CellData[slot + RT_CACHE_DIRECT] = float4(0.0, 0.0, 0.0, 0.0);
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
                maxAge = min(maxAge, 96u);
            else if (distSq > 32.0 * 32.0)
                maxAge = min(maxAge, 120u);

            bool evict = (distSq > maxDist * maxDist) || (age > maxAge);
            float sampleCount = 0.0;
            if (!evict)
            {
                sampleCount = CellData[RtCacheCell(slot)].w;
                // Give newly seeded cells 16+ grace frames before reclaiming dead unpopulated placeholders.
                if (age > 20u && sampleCount <= 0.0)
                    evict = true;
            }

            if (evict)
            {
                HashKeyLo[slot] = RT_CACHE_TOMBSTONE;
                HashKeyHi[slot] = 0u;
                CellData[RtCacheCell(slot)] = float4(0.0, 0.0, 0.0, 0.0);
                CellData[RtCacheCell(slot) + 1u] = float4(0.0, 0.0, 0.0, 0.0);
                CellData[slot + RT_CACHE_DIRECT] = float4(0.0, 0.0, 0.0, 0.0);
                CellLastUsed[slot] = 0u;
            }
            else if (sampleCount < 4.0)
            {
                // Cold cells (especially newly seeded sampleCount < 1.0) get extended grace and priority budget.
                uint coldGrace = sampleCount < 1.0 ? 16u : 8u;
                if (age <= coldGrace)
                {
                    uint localIdx;
                    InterlockedAdd(gsColdCount, 1u, localIdx);
                    gsColdSlots[localIdx] = slot;
                }
            }
            else
            {
                bool flushAll = (Push.Flags & 4u) != 0u;
                uint warmGrace = flushAll ? 32u : (sampleCount < 8.0 ? 8u : 4u);
                if (age <= warmGrace)
                {
                    // Skip striping for warming cells (sampleCount < 8.0) or on a fresh lamp jump so 100% of active
                    // cells (including off-screen bounce walls) flush on frame 0 instead of leaving stale cache patches.
                    uint stride = 1u;
                    if (!flushAll && sampleCount >= 8.0)
                    {
                        stride = RtCacheUpdateStride(lod);
                        if (age > 1u) stride *= 2u;
                    }

                    if (((slot + Push.FrameIndex) % stride) == 0u)
                    {
                        uint localIdx;
                        InterlockedAdd(gsWarmCount, 1u, localIdx);
                        gsWarmSlots[localIdx] = slot;
                    }
                }
            }
        }
    }

    GroupMemoryBarrierWithGroupSync();

    uint coldCount = gsColdCount;
    uint warmCount = gsWarmCount;
    if (coldCount == 0u && warmCount == 0u) return;

    if (lane == 0u)
    {
        uint maxEndIdx = 0u;

        // Cold cells always reserve from the full Push.MaxUpdates budget.
        if (coldCount > 0u)
        {
            uint coldBase;
            InterlockedAdd(DispatchArgs[3], coldCount, coldBase);
            gsColdBase = coldBase;
            maxEndIdx = max(maxEndIdx, min(coldBase + coldCount, Push.MaxUpdates));
        }

        // Cap warm/converged cells at 80% of Push.MaxUpdates so cold cells always have reserved slots.
        if (warmCount > 0u)
        {
            uint warmCap = (Push.MaxUpdates * 4u) / 5u;
            uint curActive = DispatchArgs[3];
            if (curActive < warmCap)
            {
                uint take = min(warmCount, warmCap - curActive);
                uint warmBase;
                InterlockedAdd(DispatchArgs[3], take, warmBase);
                gsWarmBase = warmBase;
                gsWarmTake = take;
                maxEndIdx = max(maxEndIdx, min(warmBase + take, Push.MaxUpdates));
            }
        }

        if (maxEndIdx > 0u)
        {
            uint neededGroups = (maxEndIdx * Push.RaysPerCell + 63u) >> 6u;
            InterlockedMax(DispatchArgs[0], neededGroups);
        }
    }

    GroupMemoryBarrierWithGroupSync();

    if (lane < coldCount)
    {
        uint dstIdx = gsColdBase + lane;
        if (dstIdx < Push.MaxUpdates)
            ActiveCellList[dstIdx] = gsColdSlots[lane];
    }

    uint warmTake = gsWarmTake;
    if (lane < warmTake)
    {
        uint dstIdx = gsWarmBase + lane;
        if (dstIdx < Push.MaxUpdates)
            ActiveCellList[dstIdx] = gsWarmSlots[lane];
    }
}
