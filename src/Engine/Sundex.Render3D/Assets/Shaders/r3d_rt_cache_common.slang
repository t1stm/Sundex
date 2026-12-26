// Camera-adaptive world-space spatial-hash radiance cache shared math and BDA lookup helpers (Phase 5).
// Binding-free module imported by r3d_lighting.slang (forward BDA reads) and r3d_rt_cache_*.slang compute passes.
module r3d_rt_cache_common;

public static const uint  RT_CACHE_TABLE_BITS     = 20u;
public static const uint  RT_CACHE_TABLE_SIZE     = 1u << RT_CACHE_TABLE_BITS; // 1,048,576 slots
public static const uint  RT_CACHE_TABLE_MASK     = RT_CACHE_TABLE_SIZE - 1u;
public static const uint  RT_CACHE_EMPTY          = 0u;
public static const uint  RT_CACHE_TOMBSTONE      = 0xFFFFFFFFu;
public static const uint  RT_CACHE_MAX_PROBES     = 16u;
public static const uint  RT_CACHE_MAX_LOD        = 5u;
public static const float RT_CACHE_BASE_CELL      = 0.25;  // meters at LOD 0 (< 8 m)
public static const float RT_CACHE_NEXT_LOD_START = 0.8;   // how far through a LOD the next one starts to blend in
public static const uint  RT_CACHE_ANCHOR_CHANCE  = 64u;   // one in this many camera rays moves the point its cell is lit at
public static const float RT_CACHE_FADE_START     = 95.0;  // meters
public static const float RT_CACHE_FADE_END       = 125.0; // meters
public static const float RT_CACHE_MAX_SAMPLES    = 132.0;
public static const uint  RT_CACHE_EVICT_AGE      = 160u;
public static const float RT_CACHE_EVICT_MAX_DIST = 145.0; // outside RT_CACHE_FADE_END + 8.0 (133 m)

// CellData holds two float4 per slot for the light that has bounced: its colour for the normal it was gathered at, with the
// sample count, and how its luminance changes with the normal (RtCacheEvaluate). They lie side by side, as they are read
// together. After them, from here on, comes one float4 per slot for the light that comes straight from the sun and the
// lamps, in the same units and with its own sample count. Only the CacheDirectLight pipelines fill and read it.
public static const uint  RT_CACHE_DIRECT             = RT_CACHE_TABLE_SIZE * 2u;
public static const float RT_CACHE_DIRECT_MIN_SAMPLES = 4.0;  // before that a cell's direct light is too noisy to use

// Cell flags.
public static const uint  RT_CACHE_FLAG_THIN = 1u;
public static const uint  RT_CACHE_FLAG_TREE = 2u;

public uint RtCacheFlags(bool thin, bool tree)
{
    return (thin ? RT_CACHE_FLAG_THIN : 0u) | (tree ? RT_CACHE_FLAG_TREE : 0u);
}

// Settled cells are updated once in this many frames, by LOD.
public uint RtCacheUpdateStride(uint lod)
{
    return lod <= 1u ? 1u : (lod <= 3u ? 2u : 4u);
}

// Metadata per hash table slot (exact 16 bytes, std430 stride 16).
// Kept separate from CellData so forward shaders only touch HashKeyLo (4 MB) + HashKeyHi (4 MB) + the bounced light in
// CellData (32 MB).
public struct RtCacheMeta
{
    public float PosX;
    public float PosY;
    public float PosZ;
    public uint  PackedNormalLodFlags; // 0..11 octX, 12..23 octY, 24..26 lod, 27..29 faceId, 30..31 flags

    public property float3 Position
    {
        get { return float3(PosX, PosY, PosZ); }
        set { PosX = newValue.x; PosY = newValue.y; PosZ = newValue.z; }
    }
};

// 16 x 16 x 16 cells of a LOD, whose light is compared together (r3d_rt_cache_blocks.slang). Blocks that share a slot count
// as one.
public static const uint RT_CACHE_BLOCKS = 4096u;

public struct RtCacheBlock
{
    public int   ChangeSum; // of this frame's cells, in sixteenths of RtCacheBlockScale: new minus held light
    public uint  LightSum;  // the larger of the two
    public uint  Cells;
    public float Change, Light, Noise; // averages per cell over some frames, and of the square of a frame's change
    public float Refresh; // 0 to 1, how fast the cells should take in new light
    public uint  Pad;
};

// Before a block has any light the scale only has to hold a ray's brightest, 64: a sum takes up to 4096 times the scale.
public float RtCacheBlockScale(float light) { return light > 0.0 ? max(light, 1e-6) : 0.02; }

public uint RtCacheHashMix(uint x)
{
    x ^= x >> 16u;
    x *= 0x7FEB352Du;
    x ^= x >> 15u;
    x *= 0x846CA68Bu;
    x ^= x >> 16u;
    return x;
}

public uint RtCacheComputeLod(float distToCam)
{
    float scaled = max(distToCam, 1.0) * 0.25;
    return clamp(uint(floor(log2(max(scaled, 1.0)))), 0u, RT_CACHE_MAX_LOD);
}

// How far a point is into the change from its cells to the next ones, twice as large: 0 up to four fifths of the way
// through its LOD, 1 at the end.
public float RtCacheNextLodWeight(float distToCam, uint lod)
{
    float through = log2(max(distToCam, 1.0) * 0.25) - float(lod);
    return lod < RT_CACHE_MAX_LOD ? smoothstep(RT_CACHE_NEXT_LOD_START, 1.0, through) : 0.0;
}

public float RtCacheCellSize(uint lod)
{
    return RT_CACHE_BASE_CELL * exp2(float(lod));
}

// Quantizes a unit normal into 6 axis faces (±X, ±Y, ±Z) to prevent light leaking across thin surfaces.
public uint RtCacheNormalFace(float3 n)
{
    float3 a = abs(n);
    if (a.x >= a.y && a.x >= a.z) return n.x >= 0.0 ? 0u : 1u;
    if (a.y >= a.x && a.y >= a.z) return n.y >= 0.0 ? 2u : 3u;
    return n.z >= 0.0 ? 4u : 5u;
}

public int3 RtCacheCellCoord(float3 worldPos, uint lod)
{
    float invSize = rcp(RtCacheCellSize(lod));
    return int3(floor(worldPos * invSize));
}

public uint RtCacheBlockIndex(float3 worldPos, uint lod)
{
    int3 b = RtCacheCellCoord(worldPos, lod) >> 4;
    uint h = RtCacheHashMix(uint(b.x) * 73856093u ^ uint(b.y) * 19349663u ^ uint(b.z) * 83492791u ^ lod * 2654435761u);
    return h & (RT_CACHE_BLOCKS - 1u);
}

// Maximum distance from the camera at which a cached cell of `lod` can still be queried
// (including lod +/- 1 fallback rings), plus a hysteresis margin to prevent boundary thrashing.
public float RtCacheLodEvictDist(uint lod, float globalMaxDist)
{
    // Lookup fallback reaches lod+1 (half radius) and lod-1 (double radius):
    // LOD 0: active < 8 m,  fallback < 16 m  -> evict > 20 m
    // LOD 1: active < 16 m, fallback < 32 m  -> evict > 36 m
    // LOD 2: active < 32 m, fallback < 64 m  -> evict > 70 m
    // LOD 3: active < 64 m, fallback < 128 m -> evict > 136 m
    // LOD 4..5: queried out to 133 m         -> evict > globalMaxDist (145 m)
    float lodMax = lod == 0u ? 20.0
                 : (lod == 1u ? 36.0
                 : (lod == 2u ? 70.0
                 : (lod == 3u ? 136.0 : globalMaxDist)));
    return min(lodMax, globalMaxDist);
}

// Computes split 32-bit keys (no 64-bit atomics required).
// keyLo avoids both RT_CACHE_EMPTY (0u) and RT_CACHE_TOMBSTONE (0xFFFFFFFFu).
// keyHi is guaranteed non-zero so 0u unambiguously marks an empty/evicted/uninitialized slot.
public void RtCacheComputeKeys(int3 cell, uint faceId, uint lod, out uint keyLo, out uint keyHi, out uint startSlot)
{
    uint ux = asuint(cell.x);
    uint uy = asuint(cell.y);
    uint uz = asuint(cell.z);
    uint meta = (faceId & 7u) | ((lod & 7u) << 3u);

    uint h0 = RtCacheHashMix(ux ^ RtCacheHashMix(uy ^ RtCacheHashMix(uz ^ RtCacheHashMix(meta + 0x9E3779B9u))));
    uint h1 = RtCacheHashMix((ux * 0x85EBCA6Bu) ^ (uy * 0xC2B2AE35u) ^ (uz * 0x27D4EB2Fu) ^ (meta * 0x165667B1u) ^ 0x517CC1B7u);

    startSlot = h0 & RT_CACHE_TABLE_MASK;
    keyLo = (h0 == RT_CACHE_EMPTY || h0 == RT_CACHE_TOMBSTONE) ? 1u : h0;
    keyHi = (h1 == 0u) ? 1u : h1;
}

public uint RtCachePackMeta(float3 normal, uint lod, uint faceId, uint flags)
{
    float len = length(normal);
    float3 v = len > 1e-8 ? normal / len : float3(0.0, 1.0, 0.0);
    float invSum = 1.0 / (abs(v.x) + abs(v.y) + abs(v.z));
    float2 oct = v.xy * invSum;
    if (v.z < 0.0)
        oct = (1.0 - abs(oct.yx)) * select(oct >= 0.0, float2(1.0), float2(-1.0));
    int ix = clamp(int(round(oct.x * 2047.0)), -2047, 2047);
    int iy = clamp(int(round(oct.y * 2047.0)), -2047, 2047);
    return (uint(ix) & 0xFFFu)
         | ((uint(iy) & 0xFFFu) << 12u)
         | ((lod & 7u) << 24u)
         | ((faceId & 7u) << 27u)
         | ((flags & 3u) << 30u);
}

public void RtCacheUnpackMeta(uint packed, out float3 normal, out uint lod, out uint faceId, out uint flags)
{
    int ix = int(packed << 20u) >> 20;
    int iy = int(packed << 8u) >> 20;
    float2 e = max(float2(float(ix), float(iy)) * (1.0 / 2047.0), float2(-1.0));
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * select(n.xy >= 0.0, float2(1.0), float2(-1.0));
    normal = normalize(n);
    lod = (packed >> 24u) & 7u;
    faceId = (packed >> 27u) & 7u;
    flags = (packed >> 30u) & 3u;
}

// Branchless orthonormal basis (Duff et al. 2017) for tangent-plane jitter and hemisphere sampling.
public void RtCacheBuildOrthonormalBasis(float3 n, out float3 b1, out float3 b2)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float b = n.x * n.y * a;
    b1 = float3(1.0 + s * n.x * n.x * a, s * b, -s * n.x);
    b2 = float3(b, s + n.y * n.y * a, -n.y);
}

// Where a slot's bounced light starts in CellData.
public uint RtCacheCell(uint slot) { return slot * 2u; }

// A cell's light on a surface that is tilted away from the normal it was gathered at. cell and gradient are its two values.
public float3 RtCacheEvaluate(float4 cell, float3 gradient, float3 normal)
{
    float3 radiance = max(cell.xyz, float3(0.0));
    float luma = dot(radiance, float3(0.2126, 0.7152, 0.0722));
    float change = dot(gradient, normal);
    float steepest = length(gradient);
    // No more than all of its light, so that no normal gets less than none.
    if (steepest > luma) change *= luma / steepest;
    return radiance * (1.0 + change / max(luma, 1e-6));
}

// Read-only BDA probe for an explicit integer (cell, faceId, lod) key.
// Returns true if a valid populated cell (sampleCount > 0) was found.
public bool RtCacheProbeCellBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    int3 cell,
    uint faceId,
    uint lod,
    float3 normal,
    out float3 radiance,
    out float sampleCount)
{
    uint slot;
    return RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, cell, faceId, lod, normal, radiance, sampleCount, slot);
}

public bool RtCacheProbeCellBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    int3 cell,
    uint faceId,
    uint lod,
    float3 normal,
    out float3 radiance,
    out float sampleCount,
    out uint foundSlot)
{
    uint keyLo, keyHi, startSlot;
    RtCacheComputeKeys(cell, faceId, lod, keyLo, keyHi, startSlot);

    uint* keyLoPtr = (uint*)keyLoAddr;
    uint* keyHiPtr = (uint*)keyHiAddr;
    float4* cellPtr = (float4*)cellAddr;

    for (uint probe = 0u; probe < RT_CACHE_MAX_PROBES; probe++)
    {
        uint slot = (startSlot + probe) & RT_CACHE_TABLE_MASK;
        uint existingLo = keyLoPtr[slot];
        if (existingLo == RT_CACHE_EMPTY)
            break;
        // Continues past RT_CACHE_TOMBSTONE since keyLo can never equal RT_CACHE_TOMBSTONE.
        if (existingLo == keyLo && keyHiPtr[slot] == keyHi)
        {
            float4 data = cellPtr[RtCacheCell(slot)];
            if (data.w > 0.0 && !any(isnan(data.xyz)) && !any(isinf(data.xyz)))
            {
                radiance = RtCacheEvaluate(data, cellPtr[RtCacheCell(slot) + 1u].xyz, normal);
                sampleCount = data.w;
                foundSlot = slot;
                return true;
            }
            break;
        }
    }

    radiance = float3(0.0);
    sampleCount = 0.0;
    foundSlot = 0xFFFFFFFFu;
    return false;
}

// Read-only BDA probe for a specific (worldPos, normal, lod) cell.
public bool RtCacheProbeBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    float3 worldPos,
    float3 normal,
    uint lod,
    out float3 radiance,
    out uint foundSlot)
{
    float sampleCount;
    uint faceId = RtCacheNormalFace(normal);
    int3 cell = RtCacheCellCoord(worldPos, lod);
    return RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, cell, faceId, lod, normal, radiance, sampleCount, foundSlot);
}

// The cell that holds the light at a point on a surface, or the next larger or smaller one where that is missing.
public bool RtCacheLookupBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    float3 worldPos,
    float3 normal,
    float3 camPos,
    out float3 radiance,
    out float sampleCount,
    out uint foundSlot)
{
    radiance = float3(0.0);
    sampleCount = 0.0;
    foundSlot = 0xFFFFFFFFu;
    float dist = length(worldPos - camPos);
    if (cellAddr == 0ull || dist > RT_CACHE_FADE_END + 8.0) return false;

    int lod = int(RtCacheComputeLod(dist));
    for (uint i = 0u; i < 3u; i++)
    {
        int l = i == 0u ? lod : (i == 1u ? lod + 1 : lod - 1);
        if (l < 0 || l > int(RT_CACHE_MAX_LOD)) continue;
        if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, RtCacheCellCoord(worldPos, uint(l)),
                RtCacheNormalFace(normal), uint(l), normal, radiance, sampleCount, foundSlot))
            return true;
    }
    return false;
}

// Smooth 4-tap bilinear lookup in the 2D tangent plane of the quantized normal face.
// Drops empty/out-of-bounds corners and renormalizes weights automatically so flat walls,
// pillar bases, and thin foliage edges stay completely free of stipple noise and light leaking.
public bool RtCacheSampleTangentBilinearBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    float3 worldPos,
    float3 normal,
    uint lod,
    float2 ign,
    out float3 radiance)
{
    uint faceId = RtCacheNormalFace(normal);
    float invSize = rcp(RtCacheCellSize(lod));
    float3 scaled = worldPos * invSize;
    float3 g = scaled - 0.5;

    // On curved/sloped surfaces (not axis-aligned), gently dither the normal-axis coordinate so
    // diagonal normal-axis voxel transitions stay seamless while flat walls/floors stay exact.
    float nAlign = faceId <= 1u ? abs(normal.x) : (faceId <= 3u ? abs(normal.y) : abs(normal.z));
    float nDither = nAlign < 0.92 ? (ign.x - 0.5) * 0.45 : 0.0;

    int3 baseCell;
    int3 du, dv;
    float fu, fv;

    if (faceId <= 1u)
    {
        // ±X face: normal axis = X, tangent plane = (Y, Z)
        int nx = int(floor(scaled.x + nDither));
        int by = int(floor(g.y));
        int bz = int(floor(g.z));
        fu = g.y - float(by);
        fv = g.z - float(bz);
        baseCell = int3(nx, by, bz);
        du = int3(0, 1, 0);
        dv = int3(0, 0, 1);
    }
    else if (faceId <= 3u)
    {
        // ±Y face: normal axis = Y, tangent plane = (X, Z)
        int ny = int(floor(scaled.y + nDither));
        int bx = int(floor(g.x));
        int bz = int(floor(g.z));
        fu = g.x - float(bx);
        fv = g.z - float(bz);
        baseCell = int3(bx, ny, bz);
        du = int3(1, 0, 0);
        dv = int3(0, 0, 1);
    }
    else
    {
        // ±Z face: normal axis = Z, tangent plane = (X, Y)
        int nz = int(floor(scaled.z + nDither));
        int bx = int(floor(g.x));
        int by = int(floor(g.y));
        fu = g.x - float(bx);
        fv = g.y - float(by);
        baseCell = int3(bx, by, nz);
        du = int3(1, 0, 0);
        dv = int3(0, 1, 0);
    }

    float w00 = (1.0 - fu) * (1.0 - fv);
    float w10 = fu * (1.0 - fv);
    float w01 = (1.0 - fu) * fv;
    float w11 = fu * fv;

    float3 sumRad = float3(0.0);
    float sumW = 0.0;
    float3 r;
    float sc;

    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell, faceId, lod, normal, r, sc))
    {
        sumRad += r * w00;
        sumW += w00;
    }
    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell + du, faceId, lod, normal, r, sc))
    {
        sumRad += r * w10;
        sumW += w10;
    }
    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell + dv, faceId, lod, normal, r, sc))
    {
        sumRad += r * w01;
        sumW += w01;
    }
    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell + du + dv, faceId, lod, normal, r, sc))
    {
        sumRad += r * w11;
        sumW += w11;
    }

    if (sumW > 1e-4)
    {
        radiance = sumRad * rcp(sumW);
        return true;
    }

    radiance = float3(0.0);
    return false;
}

// Read-only RWStructuredBuffer probe used inside RT_CacheUpdate for recursive multi-bounce lookup.
public bool RtCacheProbeBuffers(
    RWStructuredBuffer<uint> keyLoBuf,
    RWStructuredBuffer<uint> keyHiBuf,
    RWStructuredBuffer<float4> cellBuf,
    float3 worldPos,
    float3 normal,
    uint lod,
    out float3 radiance,
    out uint outSlot)
{
    uint faceId = RtCacheNormalFace(normal);
    int3 cell = RtCacheCellCoord(worldPos, lod);
    uint keyLo, keyHi, startSlot;
    RtCacheComputeKeys(cell, faceId, lod, keyLo, keyHi, startSlot);

    for (uint probe = 0u; probe < RT_CACHE_MAX_PROBES; probe++)
    {
        uint slot = (startSlot + probe) & RT_CACHE_TABLE_MASK;
        uint existingLo = keyLoBuf[slot];
        if (existingLo == RT_CACHE_EMPTY)
            break;
        // Continues past RT_CACHE_TOMBSTONE since keyLo can never equal RT_CACHE_TOMBSTONE.
        if (existingLo == keyLo && keyHiBuf[slot] == keyHi)
        {
            outSlot = slot;
            float4 data = cellBuf[RtCacheCell(slot)];
            if (data.w > 0.0 && !any(isnan(data.xyz)) && !any(isinf(data.xyz)))
            {
                radiance = RtCacheEvaluate(data, cellBuf[RtCacheCell(slot) + 1u].xyz, normal);
                return true;
            }
            radiance = float3(0.0);
            return false;
        }
    }

    radiance = float3(0.0);
    outSlot = 0xFFFFFFFFu;
    return false;
}

// Lock-free two-pass open-addressing insert/touch with tombstone support and duplicate-key prevention.
// Pass 1 scans read-only to EMPTY or MAX_PROBES (zero atomics on the common hit path) and records the
// earliest reusable TOMBSTONE or EMPTY slot. Pass 2 claims via 32-bit atomic CAS on HashKeyLo, retrying
// forward if another thread concurrently claims a slot.
// CellMeta, the point a cell is lit at, only changes afterwards with moveAnchor. lodStep picks larger cells.
public uint RtCacheInsertOrTouch(
    RWStructuredBuffer<uint> keyLoBuf,
    RWStructuredBuffer<uint> keyHiBuf,
    RWStructuredBuffer<float4> cellBuf,
    RWStructuredBuffer<RtCacheMeta> metaBuf,
    RWStructuredBuffer<uint> lastUsedBuf,
    float3 worldPos,
    float3 normal,
    float3 camPos,
    uint frameIndex,
    uint flags,
    uint lodStep = 0u,
    bool moveAnchor = false)
{
    float dist = length(worldPos - camPos);
    if (dist > RT_CACHE_FADE_END + 8.0)
        return 0xFFFFFFFFu;

    uint lod = min(RtCacheComputeLod(dist) + lodStep, RT_CACHE_MAX_LOD);
    uint faceId = RtCacheNormalFace(normal);
    int3 cell = RtCacheCellCoord(worldPos, lod);
    uint keyLo, keyHi, startSlot;
    RtCacheComputeKeys(cell, faceId, lod, keyLo, keyHi, startSlot);

    // Pass 1: Read-only probe for existing live entry and earliest candidate insertion slot.
    uint firstCandidateProbe = RT_CACHE_MAX_PROBES;
    for (uint probe = 0u; probe < RT_CACHE_MAX_PROBES; probe++)
    {
        uint slot = (startSlot + probe) & RT_CACHE_TABLE_MASK;
        uint existingLo = keyLoBuf[slot];
        if (existingLo == RT_CACHE_EMPTY)
        {
            if (firstCandidateProbe == RT_CACHE_MAX_PROBES)
                firstCandidateProbe = probe;
            break;
        }
        if (existingLo == RT_CACHE_TOMBSTONE)
        {
            if (firstCandidateProbe == RT_CACHE_MAX_PROBES)
                firstCandidateProbe = probe;
            continue;
        }
        if (existingLo == keyLo)
        {
            uint existingHi = keyHiBuf[slot];
            if (existingHi == keyHi)
            {
                lastUsedBuf[slot] = frameIndex;
                if (moveAnchor)
                {
                    RtCacheMeta moved;
                    moved.Position = worldPos;
                    moved.PackedNormalLodFlags = RtCachePackMeta(normal, lod, faceId, flags);
                    metaBuf[slot] = moved;
                }
                return slot;
            }
            if (existingHi == 0u)
            {
                // Concurrent winner in this dispatch with identical 32-bit keyLo is initializing this slot.
                return slot;
            }
        }
    }

    if (firstCandidateProbe >= RT_CACHE_MAX_PROBES)
        return 0xFFFFFFFFu;

    // Pass 2: Claim the earliest TOMBSTONE or EMPTY slot via atomic CAS.
    // Slot transitions during Seed/Update are strictly monotonic ({EMPTY, TOMBSTONE} -> LIVE),
    // guaranteeing no duplicate live entries for the same key.
    for (uint probe = firstCandidateProbe; probe < RT_CACHE_MAX_PROBES; probe++)
    {
        uint slot = (startSlot + probe) & RT_CACHE_TABLE_MASK;
        uint curLo = keyLoBuf[slot];

        if (curLo == RT_CACHE_TOMBSTONE || curLo == RT_CACHE_EMPTY)
        {
            uint prev;
            InterlockedCompareExchange(keyLoBuf[slot], curLo, keyLo, prev);
            if (prev == curLo)
            {
                cellBuf[RtCacheCell(slot)] = float4(0.0, 0.0, 0.0, 0.0);
                cellBuf[RtCacheCell(slot) + 1u] = float4(0.0, 0.0, 0.0, 0.0);
                cellBuf[slot + RT_CACHE_DIRECT] = float4(0.0, 0.0, 0.0, 0.0);
                RtCacheMeta m;
                m.Position = worldPos;
                m.PackedNormalLodFlags = RtCachePackMeta(normal, lod, faceId, flags);
                metaBuf[slot] = m;
                lastUsedBuf[slot] = frameIndex;
                keyHiBuf[slot] = keyHi;
                return slot;
            }
            curLo = prev;
        }

        if (curLo == keyLo)
        {
            uint existingHi = keyHiBuf[slot];
            if (existingHi == keyHi)
            {
                lastUsedBuf[slot] = frameIndex;
                return slot;
            }
            if (existingHi == 0u)
            {
                return slot;
            }
        }
    }

    return 0xFFFFFFFFu;
}
