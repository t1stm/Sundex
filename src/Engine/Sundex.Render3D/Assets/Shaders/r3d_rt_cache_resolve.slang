// SHaRC Phase 1 Cache Resolve + Per-Cell MSME + Eviction + Tombstone Cleanup.
// Pass 1: Scans all 1M hash slots, evicts distant/stale entries, resolves fixed-point frame accumulators into
//         CellData / CellGuides with per-cell Multiscale Mean Estimator (MSME), variance-aware anti-firefly
//         clamping, LightChanges invalidation, and SHaRC fade acceleration, and zeroes Accum* in-place.
// Pass 2: Linear-probe-safe reclamation of dead TOMBSTONE slots back to EMPTY.
import r3d_rt_common;
import r3d_rt_cache_common;
import r3d_rt_light_changes;

[[vk::binding(0, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(1, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(2, 0)]] RWStructuredBuffer<float4> CellData;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint2> CellCoords;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> CellLastUsed;
[[vk::binding(5, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumBounce;
[[vk::binding(6, 0)]] RWStructuredBuffer<float4> MsmeState; // (shortMeanLuma, shortVarLuma, longMeanLuma, vbbr)
[[vk::binding(7, 0)]] ConstantBuffer<RtLightChanges> Changes;
[[vk::binding(8, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumDirect;
[[vk::binding(9, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGuides;
[[vk::binding(10, 0)]] RWStructuredBuffer<float4> CellGuides;
[[vk::binding(11, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGradients;

struct RtCacheResolvePush
{
    float4 CameraPosMaxDist; // xyz = camera world pos, w = global max eviction distance
    uint   FrameIndex;
    uint   EvictAge;
    uint   Flags;            // bit 0 = ForceClear, bit 1 = CleanupTombstonesPass, bit 2 = Shown, bit 3 = Guides, bit 4 = Gradients, bit 5 = CacheDirect, bit 6 = DiscreteToggle
    float  DeltaTime;
    float  AlphaFloor;
    float  DirectAlpha;
    float  LightingDelta;
    uint   Pass;
};
[[vk::push_constant]] ConstantBuffer<RtCacheResolvePush> Push;

void ZeroAccumUint4(RWStructuredBuffer<SharcAccumUint4> buf, uint slot)
{
    SharcAccumUint4 z;
    z.R = 0u; z.G = 0u; z.B = 0u; z.Count = 0u;
    buf[slot] = z;
}

void ZeroAccumInt4(RWStructuredBuffer<SharcAccumInt4> buf, uint slot)
{
    SharcAccumInt4 z;
    z.X = 0; z.Y = 0; z.Z = 0; z.W = 0;
    buf[slot] = z;
}

// Probes the parent lod + 1 cell (same normal face) to warm-start newly populated cold slots.
bool ProbeParentCell(
    int3 parentCell,
    uint faceId,
    uint parentLod,
    uint selfSlot,
    bool readDirect,
    out float4 parentBounce,
    out float3 parentGrad,
    out float4 parentDirect)
{
    parentBounce = float4(0.0);
    parentGrad = float3(0.0);
    parentDirect = float4(0.0);

    uint keyLo, keyHi, startSlot;
    RtCacheComputeKeys(parentCell, faceId, parentLod, keyLo, keyHi, startSlot);

    for (uint probe = 0u; probe < RT_CACHE_MAX_PROBES; probe++)
    {
        uint pSlot = (startSlot + probe) & RT_CACHE_TABLE_MASK;
        uint existingLo = HashKeyLo[pSlot];
        if (existingLo == RT_CACHE_EMPTY)
            break;
        if (existingLo == keyLo && HashKeyHi[pSlot] == keyHi)
        {
            if (pSlot == selfSlot)
                break;

            float4 d = CellData[RtCacheCell(pSlot)];
            if (!any(isnan(d)) && !any(isinf(d)) && d.w >= 4.0 && d.w <= RT_CACHE_MAX_SAMPLES)
            {
                parentBounce = float4(clamp(d.xyz, float3(0.0), float3(SHARC_MAX_DEPOSIT_RADIANCE)), d.w);
                float3 g = CellData[RtCacheCell(pSlot) + 1u].xyz;
                parentGrad = (any(isnan(g)) || any(isinf(g))) ? float3(0.0) : g;
                if (readDirect)
                {
                    float4 pd = CellData[pSlot + RT_CACHE_DIRECT];
                    if (!any(isnan(pd)) && !any(isinf(pd)) && pd.w >= 4.0 && pd.w <= RT_CACHE_MAX_SAMPLES)
                        parentDirect = float4(clamp(pd.xyz, float3(0.0), float3(SHARC_MAX_DEPOSIT_RADIANCE)), pd.w);
                }
                return true;
            }
            break;
        }
    }

    return false;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint slot = tid.x;
    if (slot >= RT_CACHE_TABLE_SIZE) return;

    // Pass 2: Reclaim any TOMBSTONE that no live entry's probe chain crosses.
    if ((Push.Flags & 2u) != 0u)
    {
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

    bool forceClear     = (Push.Flags & 1u) != 0u;
    bool shown          = (Push.Flags & 4u) != 0u;
    bool useGuides      = (Push.Flags & 8u) != 0u;
    bool useGradients   = (Push.Flags & 16u) != 0u;
    bool useDirect      = (Push.Flags & 32u) != 0u;
    bool discreteToggle = (Push.Flags & 64u) != 0u;

    uint keyLo = HashKeyLo[slot];

    // Full clear path: reset all slot storage and accumulators to EMPTY/0.
    if (forceClear)
    {
        if (AccumBounce[slot].Count != 0u)
            ZeroAccumUint4(AccumBounce, slot);
        if (useDirect && AccumDirect[slot].Count != 0u)
            ZeroAccumUint4(AccumDirect, slot);
        if (useGuides)
        {
            ZeroAccumInt4(AccumGuides, slot);
            CellGuides[slot] = float4(0.0);
        }
        if (useGradients)
            ZeroAccumInt4(AccumGradients, slot);

        if (keyLo != RT_CACHE_EMPTY)
        {
            HashKeyLo[slot] = RT_CACHE_EMPTY;
            HashKeyHi[slot] = 0u;
            CellData[RtCacheCell(slot)] = float4(0.0);
            CellData[RtCacheCell(slot) + 1u] = float4(0.0);
            CellData[slot + RT_CACHE_DIRECT] = float4(0.0);
            CellCoords[slot] = uint2(0u, 0u);
            CellLastUsed[slot] = 0u;
            MsmeState[slot] = float4(0.0);
        }
        return;
    }

    if (keyLo == RT_CACHE_EMPTY || keyLo == RT_CACHE_TOMBSTONE)
        return;

    // Read and clear per-frame accumulators unconditionally so stale frame sums never leak across frames.
    SharcAccumUint4 accBounce = AccumBounce[slot];
    if (accBounce.Count != 0u)
        ZeroAccumUint4(AccumBounce, slot);

    SharcAccumUint4 accDirect;
    accDirect.R = 0u; accDirect.G = 0u; accDirect.B = 0u; accDirect.Count = 0u;
    if (useDirect)
    {
        accDirect = AccumDirect[slot];
        if (accDirect.Count != 0u)
            ZeroAccumUint4(AccumDirect, slot);
    }

    SharcAccumInt4 accGuide;
    accGuide.X = 0; accGuide.Y = 0; accGuide.Z = 0; accGuide.W = 0;
    if (useGuides && accBounce.Count != 0u)
    {
        accGuide = AccumGuides[slot];
        ZeroAccumInt4(AccumGuides, slot);
    }

    SharcAccumInt4 accGrad;
    accGrad.X = 0; accGrad.Y = 0; accGrad.Z = 0; accGrad.W = 0;
    if (useGradients && accBounce.Count != 0u)
    {
        accGrad = AccumGradients[slot];
        ZeroAccumInt4(AccumGradients, slot);
    }

    int3 cell;
    uint lod, faceId, cellFlags;
    UnpackCellCoords(CellCoords[slot], cell, lod, faceId, cellFlags);
    float3 cellCenter = RtCacheCellCenter(cell, lod);

    uint lastUsed = CellLastUsed[slot];
    uint age = Push.FrameIndex >= lastUsed ? (Push.FrameIndex - lastUsed) : 0u;
    float3 delta = cellCenter - Push.CameraPosMaxDist.xyz;
    float distSq = dot(delta, delta);

    float maxDist = RtCacheLodEvictDist(lod, Push.CameraPosMaxDist.w);
    uint maxAge = Push.EvictAge;
    if (distSq > 64.0 * 64.0)
        maxAge = min(maxAge, 96u);
    else if (distSq > 32.0 * 32.0)
        maxAge = min(maxAge, 120u);

    float4 prevCell = CellData[RtCacheCell(slot)];
    float prevCount = (isnan(prevCell.w) || isinf(prevCell.w)) ? 0.0 : max(prevCell.w, 0.0);

    float dt = max(Push.DeltaTime, 1e-4);
    float changeFrames = RtLightChangeFrames(Changes, cellCenter, 8.0, dt);

    bool evict = (distSq > maxDist * maxDist)
              || (age > maxAge)
              || (age > 20u && prevCount <= 0.0 && accBounce.Count == 0u)
              || (accBounce.Count == 0u && changeFrames <= 1.05 && ((discreteToggle && age >= 2u) || age >= 16u));

    if (evict)
    {
        HashKeyLo[slot] = RT_CACHE_TOMBSTONE;
        HashKeyHi[slot] = 0u;
        CellData[RtCacheCell(slot)] = float4(0.0);
        CellData[RtCacheCell(slot) + 1u] = float4(0.0);
        CellData[slot + RT_CACHE_DIRECT] = float4(0.0);
        CellCoords[slot] = uint2(0u, 0u);
        CellLastUsed[slot] = 0u;
        MsmeState[slot] = float4(0.0);
        if (useGuides)
            CellGuides[slot] = float4(0.0);
        return;
    }

    float4 prevDirectCell = useDirect ? CellData[slot + RT_CACHE_DIRECT] : float4(0.0);
    float prevDirCount = (isnan(prevDirectCell.w) || isinf(prevDirectCell.w)) ? 0.0 : max(prevDirectCell.w, 0.0);

    // Phase 3: Hierarchical lod + 1 warm-start for newly populated cold slots (suppressed during discrete toggles
    // and active LightChanges regions so stale parent light never leaks into freshly changed zones).
    bool allowWarmStart = lod < RT_CACHE_MAX_LOD && !discreteToggle && changeFrames > 16.0;
    float3 warmRad = float3(0.0);
    float warmCount = 0.0;
    float3 warmGrad = float3(0.0);
    float4 warmDirect = float4(0.0);

    if (allowWarmStart && (prevCount <= 0.0 || (useDirect && prevDirCount <= 0.0 && accDirect.Count > 0u)))
    {
        float4 pBounce, pDirect;
        float3 pGrad;
        if (ProbeParentCell(cell >> 1, faceId, lod + 1u, slot, useDirect, pBounce, pGrad, pDirect))
        {
            if (prevCount <= 0.0 && pBounce.w >= 4.0)
            {
                warmRad = pBounce.xyz;
                warmCount = min(pBounce.w, 8.0);
                warmGrad = useGradients ? pGrad : float3(0.0);
            }
            if (useDirect && prevDirCount <= 0.0 && pDirect.w >= 4.0)
            {
                warmDirect = float4(pDirect.xyz, min(pDirect.w, 4.0));
            }
        }
    }

    float vbbrForDirect = 0.0;

    if (accBounce.Count > 0u)
    {
        bool hadBounceHistory = prevCount > 0.0;
        float frameSamples = float(accBounce.Count);
        float3 frameRad = float3(accBounce.R, accBounce.G, accBounce.B) / (frameSamples * SHARC_RADIANCE_SCALE);
        float3 prevRad = (any(isnan(prevCell.xyz)) || any(isinf(prevCell.xyz))) ? float3(0.0) : max(prevCell.xyz, float3(0.0));
        float3 prevGrad = CellData[RtCacheCell(slot) + 1u].xyz;
        if (any(isnan(prevGrad)) || any(isinf(prevGrad))) prevGrad = float3(0.0);

        float4 msme = MsmeState[slot];
        if (any(isnan(msme)) || any(isinf(msme))) msme = float4(0.0);
        float shortMean = msme.x;
        float shortVar  = max(msme.y, 0.0);
        float longMean  = msme.z;
        float vbbr      = saturate(msme.w);

        if (prevCount <= 0.0 && warmCount > 0.0)
        {
            float warmLuma = dot(warmRad, float3(0.2126, 0.7152, 0.0722));
            prevRad = warmRad;
            prevCount = warmCount;
            prevGrad = warmGrad;
            shortMean = warmLuma;
            shortVar = 0.0;
            longMean = warmLuma;
            vbbr = 0.0;
        }

        float x = dot(frameRad, float3(0.2126, 0.7152, 0.0722));
        float wFrame = min(frameSamples, 16.0);
        float keep = 1.0;
        float newCount;
        float alpha;

        // Pass 0 of a discrete lamp toggle/jump drops pre-change history immediately so frame 0 has zero stale light.
        if (changeFrames <= 1.05 && Push.Pass == 0u)
        {
            shortMean = x;
            shortVar = 0.0;
            longMean = x;
            vbbr = 1.0;
            newCount = wFrame;
            alpha = 1.0;
        }
        else if (prevCount <= 0.0)
        {
            shortMean = x;
            shortVar = 0.0;
            longMean = x;
            vbbr = 0.0;
            newCount = wFrame;
            alpha = 1.0;
        }
        else
        {
            // Short-term MSME moments (~5-frame EMA window).
            const float alphaShort = 0.20;
            float diff = x - shortMean;
            shortMean = lerp(shortMean, x, alphaShort);
            shortVar  = lerp(shortVar, diff * diff, alphaShort);

            float sigma = sqrt(max(shortVar, 0.0));
            float inconsistency = abs(shortMean - longMean) / max(sigma * 1.5 + 0.02 * max(longMean, shortMean), 1e-6);

            if (inconsistency >= 1.0)
            {
                vbbr = max(vbbr, saturate((inconsistency - 1.0) * 0.35));
            }
            else
            {
                vbbr *= 0.85;
                if (vbbr < 0.005) vbbr = 0.0;
            }

            // Variance-aware anti-firefly clamp for settled, steady cells (protects both CacheOnly and Gather/PT).
            if (prevCount >= 16.0 && vbbr < 0.2 && changeFrames > 16.0 && Push.LightingDelta < 0.1)
            {
                float clampCeil = shown
                    ? max(longMean + 3.5 * sigma, longMean * 3.0 + 0.25)
                    : max(longMean + 5.0 * sigma, longMean * 4.0 + 0.5);
                if (x > clampCeil)
                {
                    keep = clampCeil / max(x, 1e-6);
                    frameRad *= keep;
                    x = clampCeil;
                }
            }

            // Per-cell MSME blend boost + SHaRC darkening fade acceleration.
            float msmeAlpha = 0.25 * vbbr;
            if (shortMean < longMean * 0.5 && vbbr > 0.25)
                msmeAlpha = max(msmeAlpha, 0.40 * vbbr);

            float maxCount = min(RT_CACHE_MAX_SAMPLES, changeFrames);
            newCount = min(prevCount + wFrame, maxCount);
            float sampleAlpha = saturate(wFrame / max(newCount, wFrame));
            alpha = saturate(max(sampleAlpha, max(Push.AlphaFloor, msmeAlpha)));
            if (msmeAlpha > sampleAlpha)
                newCount = min(newCount, max(wFrame, rcp(max(alpha, 1e-4))));

            longMean = lerp(longMean, x, alpha);
        }

        vbbrForDirect = vbbr;
        float3 newRad = lerp(prevRad, frameRad, alpha);
        CellData[RtCacheCell(slot)] = float4(newRad, newCount);
        MsmeState[slot] = float4(shortMean, shortVar, longMean, vbbr);

        if (useGradients)
        {
            float3 frameGrad = (float3(accGrad.X, accGrad.Y, accGrad.Z) / (frameSamples * SHARC_GRADIENT_SCALE)) * keep;
            CellData[RtCacheCell(slot) + 1u] = float4(lerp(prevGrad, frameGrad, alpha), 0.0);
        }
        else if (any(prevGrad != 0.0))
        {
            CellData[RtCacheCell(slot) + 1u] = float4(lerp(prevGrad, float3(0.0), alpha), 0.0);
        }

        if (useGuides)
        {
            float4 frameGuide = float4(accGuide.X, accGuide.Y, accGuide.Z, accGuide.W) / (frameSamples * SHARC_GUIDE_SCALE);
            float4 prevGuide = hadBounceHistory ? CellGuides[slot] : float4(0.0);
            CellGuides[slot] = lerp(prevGuide, frameGuide, hadBounceHistory ? alpha : 1.0);
        }
    }
    else if (prevCount <= 0.0 && warmCount > 0.0)
    {
        float warmLuma = dot(warmRad, float3(0.2126, 0.7152, 0.0722));
        CellData[RtCacheCell(slot)] = float4(warmRad, warmCount);
        if (useGradients)
            CellData[RtCacheCell(slot) + 1u] = float4(warmGrad, 0.0);
        MsmeState[slot] = float4(warmLuma, 0.0, warmLuma, 0.0);
    }
    else if (changeFrames < prevCount)
    {
        // Lamp change covering an untouched active cell: shrink effective sample count and wake MSME
        // so the next arriving sample replaces stale radiance immediately without flashing black.
        float cappedCount = max(changeFrames, 0.5);
        CellData[RtCacheCell(slot)].w = min(prevCount, cappedCount);
        float4 msme = MsmeState[slot];
        MsmeState[slot] = float4(msme.xyz, max(saturate(msme.w), 0.5));
        if (useDirect && accDirect.Count == 0u)
        {
            if (prevDirCount > cappedCount)
                CellData[slot + RT_CACHE_DIRECT].w = cappedCount;
        }
    }

    // Resolve direct light accumulator independently of bounce accumulator.
    if (useDirect && accDirect.Count > 0u)
    {
        float directSamples = float(accDirect.Count);
        float3 frameDirect = float3(accDirect.R, accDirect.G, accDirect.B) / (directSamples * SHARC_RADIANCE_SCALE);
        float3 prevDirRad = (any(isnan(prevDirectCell.xyz)) || any(isinf(prevDirectCell.xyz))) ? float3(0.0) : max(prevDirectCell.xyz, float3(0.0));

        if (changeFrames <= 1.05 && Push.Pass == 0u)
        {
            prevDirCount = 0.0;
        }
        else if (prevDirCount <= 0.0 && warmDirect.w > 0.0)
        {
            prevDirRad = warmDirect.xyz;
            prevDirCount = warmDirect.w;
        }

        float wDir = min(directSamples, 16.0);
        float newDirCount = min(prevDirCount + wDir, min(RT_CACHE_MAX_SAMPLES, changeFrames));
        float dirAlpha = prevDirCount <= 0.0
            ? 1.0
            : max(max(wDir / max(newDirCount, wDir), Push.AlphaFloor), max(Push.DirectAlpha, vbbrForDirect * 0.5));
        CellData[slot + RT_CACHE_DIRECT] = float4(lerp(prevDirRad, frameDirect, dirAlpha), newDirCount);
    }
    else if (useDirect && prevDirCount <= 0.0 && warmDirect.w > 0.0)
    {
        CellData[slot + RT_CACHE_DIRECT] = warmDirect;
    }
}
