// Camera-adaptive world-space spatial-hash radiance cache shared math, SHaRC fixed-point atomic accumulation,
// and BDA lookup helpers.
// Binding-free module imported by r3d_lighting.slang (forward BDA reads), gather/path shaders, and r3d_rt_cache_*.slang.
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
public static const float RT_CACHE_FADE_START     = 95.0;  // meters
public static const float RT_CACHE_FADE_END       = 125.0; // meters
public static const float RT_CACHE_MAX_SAMPLES    = 2048.0;
public static const uint  RT_CACHE_EVICT_AGE      = 160u;
public static const float RT_CACHE_EVICT_MAX_DIST = 145.0; // outside RT_CACHE_FADE_END + 8.0 (133 m)

// Portable 32-bit fixed-point atomic accumulation constants (no VK_EXT_shader_atomic_float required).
// Worst-case bounce/direct sum: 256 * (64 * 1024) = 16,777,216 << 4.29e9 (overflow-proof).
// Worst-case guide sum: 256 * (64 * 65536) = 1,073,741,824 < 2,147,483,647 (signed int32 overflow-proof).
// Worst-case gradient sum: 256 * (320 * 1024) = 83,886,080 < 2,147,483,647 (signed int32 overflow-proof).
public static const float SHARC_RADIANCE_SCALE        = 1024.0;
public static const float SHARC_MAX_DEPOSIT_RADIANCE  = 64.0;
public static const uint  SHARC_MAX_FRAME_SAMPLES     = 256u;
public static const float SHARC_GUIDE_SCALE           = 65536.0;
public static const float SHARC_GRADIENT_SCALE        = 1024.0;
public static const uint  SHARC_CELL_FLAG_TLAS        = 1u;

// CellData holds two float4 per slot for the light that has bounced: its colour for the normal it was gathered at, with the
// sample count, and how its luminance changes with the normal (RtCacheEvaluate). They lie side by side, as they are read
// together. After them, from here on, comes one float4 per slot for the light that comes straight from the sun and the
// lamps, in the same units and with its own sample count. Only the CacheDirectLight pipelines fill and read it.
public static const uint  RT_CACHE_DIRECT             = RT_CACHE_TABLE_SIZE * 2u;
public static const float RT_CACHE_DIRECT_MIN_SAMPLES = 4.0;  // before that a cell's direct light is too noisy to use

// 16-byte scalar-field structs for SPIR-V compliant 32-bit InterlockedAdd (avoids vector-component atomics).
public struct SharcAccumUint4
{
    public uint R;
    public uint G;
    public uint B;
    public uint Count;
};

public struct SharcAccumInt4
{
    public int X;
    public int Y;
    public int Z;
    public int W;
};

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

// Returns the top-2 axis faces of a unit normal along with their |component| magnitudes.
public void RtCacheTopTwoFaces(float3 n, out uint face0, out float a0, out uint face1, out float a1)
{
    float3 a = abs(n);
    if (a.x >= a.y && a.x >= a.z)
    {
        face0 = n.x >= 0.0 ? 0u : 1u;
        a0 = a.x;
        if (a.y >= a.z) { face1 = n.y >= 0.0 ? 2u : 3u; a1 = a.y; }
        else            { face1 = n.z >= 0.0 ? 4u : 5u; a1 = a.z; }
    }
    else if (a.y >= a.x && a.y >= a.z)
    {
        face0 = n.y >= 0.0 ? 2u : 3u;
        a0 = a.y;
        if (a.x >= a.z) { face1 = n.x >= 0.0 ? 0u : 1u; a1 = a.x; }
        else            { face1 = n.z >= 0.0 ? 4u : 5u; a1 = a.z; }
    }
    else
    {
        face0 = n.z >= 0.0 ? 4u : 5u;
        a0 = a.z;
        if (a.x >= a.y) { face1 = n.x >= 0.0 ? 0u : 1u; a1 = a.x; }
        else            { face1 = n.y >= 0.0 ? 2u : 3u; a1 = a.y; }
    }
}

// Smooth C1 blend weight in [0, 0.5] for the secondary normal face near 45-degree seams (a1 > 0.85 * a0).
public float RtCacheSecondFaceWeight(float a0, float a1)
{
    float ratio = a1 / max(a0, 1e-6);
    if (ratio <= 0.85) return 0.0;
    float r0 = a0 * a0; r0 *= r0;
    float r1 = a1 * a1; r1 *= r1;
    return (r1 / max(r0 + r1, 1e-6)) * smoothstep(0.85, 1.0, ratio);
}

// Shifts surface positions slightly along the outward normal so axis-aligned walls/floors sitting on exact
// voxel boundaries (e.g. 0.0, +/-2.0 m) consistently hash to one slice across raster and ray hits.
public float3 RtCacheBiasPos(float3 worldPos, float3 normal)
{
    return worldPos + normal * 1e-3;
}

public int3 RtCacheCellCoord(float3 worldPos, uint lod)
{
    float invSize = rcp(RtCacheCellSize(lod));
    return int3(floor(worldPos * invSize));
}

public float3 RtCacheCellCenter(int3 cell, uint lod)
{
    return (float3(cell) + 0.5) * RtCacheCellSize(lod);
}

// Packs (int3 cell, uint lod, uint faceId, uint flags) into 64 bits (uint2):
//   x[0..18]  = cell.x (19-bit signed: [-262144, +262143], +/-65.5 km at 0.25 m LOD 0)
//   x[19..31] = cell.y[0..12] (low 13 bits)
//   y[0..5]   = cell.y[13..18] (high 6 bits)
//   y[6..24]  = cell.z (19-bit signed)
//   y[25..27] = lod (3 bits, 0..7)
//   y[28..30] = faceId (3 bits, 0..5)
//   y[31]     = flags (1 bit, reserved / thin marker)
public uint2 PackCellCoords(int3 cell, uint lod, uint faceId, uint flags = 0u)
{
    uint ux = uint(clamp(cell.x, -262144, 262143)) & 0x7FFFFu;
    uint uy = uint(clamp(cell.y, -262144, 262143)) & 0x7FFFFu;
    uint uz = uint(clamp(cell.z, -262144, 262143)) & 0x7FFFFu;

    uint lo = ux | ((uy & 0x1FFFu) << 19u);
    uint hi = ((uy >> 13u) & 0x3Fu)
            | (uz << 6u)
            | ((lod & 7u) << 25u)
            | ((faceId & 7u) << 28u)
            | ((flags & 1u) << 31u);
    return uint2(lo, hi);
}

int RtCacheSignExtend19(uint v)
{
    return int(v << 13u) >> 13;
}

public void UnpackCellCoords(uint2 packed, out int3 cell, out uint lod, out uint faceId, out uint flags)
{
    uint ux = packed.x & 0x7FFFFu;
    uint uy = (packed.x >> 19u) | ((packed.y & 0x3Fu) << 13u);
    uint uz = (packed.y >> 6u) & 0x7FFFFu;

    cell = int3(RtCacheSignExtend19(ux), RtCacheSignExtend19(uy), RtCacheSignExtend19(uz));
    lod = (packed.y >> 25u) & 7u;
    faceId = (packed.y >> 28u) & 7u;
    flags = (packed.y >> 31u) & 1u;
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
    int3 cell = RtCacheCellCoord(RtCacheBiasPos(worldPos, normal), lod);
    return RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, cell, faceId, lod, normal, radiance, sampleCount, foundSlot);
}

// Probes a single LOD level, blending the top-2 normal faces near 45-degree seams when both exist.
bool RtCacheProbeLodBlendedBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    float3 worldPos,
    float3 normal,
    uint lod,
    uint face0,
    uint face1,
    float wSecond,
    out float3 radiance,
    out float sampleCount,
    out uint foundSlot)
{
    int3 cell = RtCacheCellCoord(RtCacheBiasPos(worldPos, normal), lod);
    bool found0 = RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, cell, face0, lod, normal, radiance, sampleCount, foundSlot);
    if (wSecond > 0.0)
    {
        float3 rad1;
        float sc1;
        uint slot1;
        if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, cell, face1, lod, normal, rad1, sc1, slot1))
        {
            if (found0)
            {
                radiance = lerp(radiance, rad1, wSecond);
                sampleCount = lerp(sampleCount, sc1, wSecond);
            }
            else
            {
                radiance = rad1;
                sampleCount = sc1;
                foundSlot = slot1;
                found0 = true;
            }
        }
    }
    return found0;
}

// Looks up cached radiance at (worldPos, normal) with confidence + LOD cross-fade to lod + 1 and 45-degree face blending.
// Converged interior cells (lodSamples >= 12 and RtCacheNextLodWeight == 0) pay zero extra lod + 1 probes.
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
    if (keyLoAddr == 0ull || keyHiAddr == 0ull || cellAddr == 0ull || dist > RT_CACHE_FADE_END + 8.0)
        return false;

    uint lod = RtCacheComputeLod(dist);
    uint face0, face1;
    float a0, a1;
    RtCacheTopTwoFaces(normal, face0, a0, face1, a1);
    float wSecond = RtCacheSecondFaceWeight(a0, a1);

    if (RtCacheProbeLodBlendedBda(keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, lod,
            face0, face1, wSecond, radiance, sampleCount, foundSlot))
    {
        if (lod < RT_CACHE_MAX_LOD)
        {
            float lodWeight = RtCacheNextLodWeight(dist, lod);
            float confWeight = 1.0 - saturate(sampleCount / 12.0);
            if (lodWeight > 0.0 || confWeight > 0.0)
            {
                float3 nextRad;
                float nextSamples;
                uint nextSlot;
                if (RtCacheProbeLodBlendedBda(keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, lod + 1u,
                        face0, face1, wSecond, nextRad, nextSamples, nextSlot))
                {
                    float wNext = max(lodWeight, confWeight * saturate(nextSamples / 12.0));
                    radiance = lerp(radiance, nextRad, wNext);
                    sampleCount = lerp(sampleCount, nextSamples, wNext);
                }
            }
        }
        return true;
    }

    if (lod < RT_CACHE_MAX_LOD &&
        RtCacheProbeLodBlendedBda(keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, lod + 1u,
            face0, face1, wSecond, radiance, sampleCount, foundSlot))
        return true;

    if (lod > 0u &&
        RtCacheProbeLodBlendedBda(keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, lod - 1u,
            face0, face1, wSecond, radiance, sampleCount, foundSlot))
        return true;

    return false;
}

bool RtCacheSampleSingleSliceBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    int3 baseCell,
    int3 du,
    int3 dv,
    float fu,
    float fv,
    uint faceId,
    uint lod,
    float3 normal,
    out float3 radiance,
    out float avgSamples)
{
    float w00 = (1.0 - fu) * (1.0 - fv);
    float w10 = fu * (1.0 - fv);
    float w01 = (1.0 - fu) * fv;
    float w11 = fu * fv;

    float3 sumRad = float3(0.0);
    float sumSamples = 0.0;
    float sumW = 0.0;
    float3 r;
    float sc;

    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell, faceId, lod, normal, r, sc))
    {
        sumRad += r * w00;
        sumSamples += sc * w00;
        sumW += w00;
    }
    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell + du, faceId, lod, normal, r, sc))
    {
        sumRad += r * w10;
        sumSamples += sc * w10;
        sumW += w10;
    }
    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell + dv, faceId, lod, normal, r, sc))
    {
        sumRad += r * w01;
        sumSamples += sc * w01;
        sumW += w01;
    }
    if (RtCacheProbeCellBda(keyLoAddr, keyHiAddr, cellAddr, baseCell + du + dv, faceId, lod, normal, r, sc))
    {
        sumRad += r * w11;
        sumSamples += sc * w11;
        sumW += w11;
    }

    if (sumW > 1e-4)
    {
        float invW = rcp(sumW);
        radiance = sumRad * invW;
        avgSamples = sumSamples * invW;
        return true;
    }

    radiance = float3(0.0);
    avgSamples = 0.0;
    return false;
}

bool RtCacheSampleFaceTangentBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    float3 worldPos,
    float3 normal,
    uint faceId,
    uint lod,
    out float3 radiance,
    out float avgSamples)
{
    float invSize = rcp(RtCacheCellSize(lod));
    float3 scaled = RtCacheBiasPos(worldPos, normal) * invSize;
    float3 g = scaled - 0.5;

    // On flat walls/floors (nAlign >= 0.92), stay on the exact 2D tangent slice (zero normal-axis bleed).
    // On slopes/curved surfaces (nAlign < 0.92), smoothly blend with the closer normal-axis neighbor slice
    // deterministically (trilinear) instead of frame-varying stochastic dithering.
    float nAlign = faceId <= 1u ? abs(normal.x) : (faceId <= 3u ? abs(normal.y) : abs(normal.z));
    float slopeT = 1.0 - smoothstep(0.85, 0.92, nAlign);

    int3 baseCell;
    int3 du, dv, dn;
    float fu, fv, fracN;

    if (faceId <= 1u)
    {
        // ±X face: normal axis = X, tangent plane = (Y, Z)
        int nx = int(floor(scaled.x));
        fracN = scaled.x - float(nx);
        int by = int(floor(g.y));
        int bz = int(floor(g.z));
        fu = g.y - float(by);
        fv = g.z - float(bz);
        baseCell = int3(nx, by, bz);
        du = int3(0, 1, 0);
        dv = int3(0, 0, 1);
        dn = int3(fracN < 0.5 ? -1 : 1, 0, 0);
    }
    else if (faceId <= 3u)
    {
        // ±Y face: normal axis = Y, tangent plane = (X, Z)
        int ny = int(floor(scaled.y));
        fracN = scaled.y - float(ny);
        int bx = int(floor(g.x));
        int bz = int(floor(g.z));
        fu = g.x - float(bx);
        fv = g.z - float(bz);
        baseCell = int3(bx, ny, bz);
        du = int3(1, 0, 0);
        dv = int3(0, 0, 1);
        dn = int3(0, fracN < 0.5 ? -1 : 1, 0);
    }
    else
    {
        // ±Z face: normal axis = Z, tangent plane = (X, Y)
        int nz = int(floor(scaled.z));
        fracN = scaled.z - float(nz);
        int bx = int(floor(g.x));
        int by = int(floor(g.y));
        fu = g.x - float(bx);
        fv = g.y - float(by);
        baseCell = int3(bx, by, nz);
        du = int3(1, 0, 0);
        dv = int3(0, 1, 0);
        dn = int3(0, 0, fracN < 0.5 ? -1 : 1);
    }

    bool found0 = RtCacheSampleSingleSliceBda(
        keyLoAddr, keyHiAddr, cellAddr, baseCell, du, dv, fu, fv, faceId, lod, normal, radiance, avgSamples);

    float wNeighbor = abs(fracN - 0.5) * slopeT;
    if (wNeighbor > 0.01 || (!found0 && abs(fracN - 0.5) > 0.45))
    {
        float3 rad1;
        float sc1;
        if (RtCacheSampleSingleSliceBda(
                keyLoAddr, keyHiAddr, cellAddr, baseCell + dn, du, dv, fu, fv, faceId, lod, normal, rad1, sc1))
        {
            if (found0)
            {
                radiance = lerp(radiance, rad1, wNeighbor);
                avgSamples = lerp(avgSamples, sc1, wNeighbor);
            }
            else
            {
                radiance = rad1;
                avgSamples = sc1;
                found0 = true;
            }
        }
    }

    return found0;
}

// Smooth tangent-plane bilinear lookup with deterministic dual-slice slope interpolation and
// 45-degree normal-face seam blending (returns average sample count for LOD confidence cross-fade).
public bool RtCacheSampleTangentBilinearBda(
    uint64_t keyLoAddr,
    uint64_t keyHiAddr,
    uint64_t cellAddr,
    float3 worldPos,
    float3 normal,
    uint lod,
    float2 ign,
    out float3 radiance,
    out float avgSamples)
{
    uint face0, face1;
    float a0, a1;
    RtCacheTopTwoFaces(normal, face0, a0, face1, a1);

    bool found0 = RtCacheSampleFaceTangentBda(
        keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, face0, lod, radiance, avgSamples);

    float wSecond = RtCacheSecondFaceWeight(a0, a1);
    if (wSecond > 0.0)
    {
        float3 rad1;
        float sc1;
        if (RtCacheSampleFaceTangentBda(
                keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, face1, lod, rad1, sc1))
        {
            if (found0)
            {
                radiance = lerp(radiance, rad1, wSecond);
                avgSamples = lerp(avgSamples, sc1, wSecond);
            }
            else
            {
                radiance = rad1;
                avgSamples = sc1;
                found0 = true;
            }
        }
    }

    return found0;
}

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
    float avgSamples;
    return RtCacheSampleTangentBilinearBda(keyLoAddr, keyHiAddr, cellAddr, worldPos, normal, lod, ign, radiance, avgSamples);
}

// Read-only probe against immutable CellData during SHaRC accumulation passes.
public bool RtCacheProbeBuffers(
    RWStructuredBuffer<uint> keyLoBuf,
    RWStructuredBuffer<uint> keyHiBuf,
    StructuredBuffer<float4> cellBuf,
    float3 worldPos,
    float3 normal,
    uint lod,
    out float3 radiance,
    out uint outSlot)
{
    uint faceId = RtCacheNormalFace(normal);
    int3 cell = RtCacheCellCoord(RtCacheBiasPos(worldPos, normal), lod);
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
// CellData is never touched here (stays immutable during accumulation); evicted/empty slots are guaranteed
// pre-zeroed by RT_CacheResolve before reclamation.
public uint SharcInsertOrTouch(
    RWStructuredBuffer<uint> keyLoBuf,
    RWStructuredBuffer<uint> keyHiBuf,
    RWStructuredBuffer<uint2> cellCoordsBuf,
    RWStructuredBuffer<uint> lastUsedBuf,
    float3 worldPos,
    float3 normal,
    float3 camPos,
    uint frameIndex,
    uint flags = 0u,
    uint lodStep = 0u)
{
    float dist = length(worldPos - camPos);
    if (dist > RT_CACHE_FADE_END + 8.0)
        return 0xFFFFFFFFu;

    uint lod = min(RtCacheComputeLod(dist) + lodStep, RT_CACHE_MAX_LOD);
    uint faceId = RtCacheNormalFace(normal);
    int3 cell = RtCacheCellCoord(RtCacheBiasPos(worldPos, normal), lod);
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
                if ((flags & SHARC_CELL_FLAG_TLAS) != 0u)
                {
                    uint2 c = cellCoordsBuf[slot];
                    if ((c.y & 0x80000000u) == 0u)
                        cellCoordsBuf[slot] = uint2(c.x, c.y | 0x80000000u);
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
    // Slot transitions during accumulation are strictly monotonic ({EMPTY, TOMBSTONE} -> LIVE).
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
                cellCoordsBuf[slot] = PackCellCoords(cell, lod, faceId, flags);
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
                if ((flags & SHARC_CELL_FLAG_TLAS) != 0u)
                {
                    uint2 c = cellCoordsBuf[slot];
                    if ((c.y & 0x80000000u) == 0u)
                        cellCoordsBuf[slot] = uint2(c.x, c.y | 0x80000000u);
                }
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

// Atomically deposits one fixed-point radiance sample into a SHaRC frame accumulator.
// Returns true if the deposit was accepted (within SHARC_MAX_FRAME_SAMPLES cap), false if saturated or invalid.
public bool SharcDepositRadiance(RWStructuredBuffer<SharcAccumUint4> accumBuf, uint slot, float3 radiance)
{
    if (slot >= RT_CACHE_TABLE_SIZE) return false;
    if (any(isnan(radiance)) || any(isinf(radiance))) return false;

    // Read-only cap guard avoids atomic contention on hot voxels and prevents uint32 overflow.
    if (accumBuf[slot].Count >= SHARC_MAX_FRAME_SAMPLES) return false;

    uint prevCount;
    InterlockedAdd(accumBuf[slot].Count, 1u, prevCount);
    if (prevCount >= SHARC_MAX_FRAME_SAMPLES)
    {
        InterlockedAdd(accumBuf[slot].Count, 0xFFFFFFFFu);
        return false;
    }

    float3 clamped = clamp(radiance, float3(0.0), float3(SHARC_MAX_DEPOSIT_RADIANCE));
    uint3 q = uint3(round(clamped * SHARC_RADIANCE_SCALE));
    if (q.x != 0u) InterlockedAdd(accumBuf[slot].R, q.x);
    if (q.y != 0u) InterlockedAdd(accumBuf[slot].G, q.y);
    if (q.z != 0u) InterlockedAdd(accumBuf[slot].B, q.z);
    return true;
}

public bool SharcDepositBounce(RWStructuredBuffer<SharcAccumUint4> accumBounce, uint slot, float3 radiance)
{
    return SharcDepositRadiance(accumBounce, slot, radiance);
}

public bool SharcDepositDirect(RWStructuredBuffer<SharcAccumUint4> accumDirect, uint slot, float3 directRadiance)
{
    return SharcDepositRadiance(accumDirect, slot, directRadiance);
}

// Must only be called when SharcDepositBounce returned true for the same slot so sample count stays <= SHARC_MAX_FRAME_SAMPLES.
public void SharcDepositGuide(RWStructuredBuffer<SharcAccumInt4> accumGuides, uint slot, float3 direction, float luma)
{
    if (slot >= RT_CACHE_TABLE_SIZE) return;
    float w = clamp(luma, 0.0, SHARC_MAX_DEPOSIT_RADIANCE);
    if (w <= 0.0 || any(isnan(direction)) || any(isinf(direction))) return;

    int4 q = int4(round(float4(direction * w, w) * SHARC_GUIDE_SCALE));
    if (q.x != 0) InterlockedAdd(accumGuides[slot].X, q.x);
    if (q.y != 0) InterlockedAdd(accumGuides[slot].Y, q.y);
    if (q.z != 0) InterlockedAdd(accumGuides[slot].Z, q.z);
    if (q.w != 0) InterlockedAdd(accumGuides[slot].W, q.w);
}

// Must only be called when SharcDepositBounce returned true for the same slot so sample count stays <= SHARC_MAX_FRAME_SAMPLES.
public void SharcDepositGradient(RWStructuredBuffer<SharcAccumInt4> accumGradients, uint slot, float3 rayDir, float3 normal, float luma)
{
    if (slot >= RT_CACHE_TABLE_SIZE) return;
    float w = clamp(luma, 0.0, SHARC_MAX_DEPOSIT_RADIANCE);
    if (w <= 0.0 || any(isnan(rayDir)) || any(isinf(rayDir))) return;

    float up = dot(rayDir, normal);
    float3 grad = (rayDir - normal * up) * (w / max(up, 0.2));
    int3 q = int3(round(grad * SHARC_GRADIENT_SCALE));
    if (q.x != 0) InterlockedAdd(accumGradients[slot].X, q.x);
    if (q.y != 0) InterlockedAdd(accumGradients[slot].Y, q.y);
    if (q.z != 0) InterlockedAdd(accumGradients[slot].Z, q.z);
}

// Jittered screen-tile stride selector for path-driven SHaRC deposits.
// strideMode: 0 = 4x4 (1-in-16), 1 = 2x2 (1-in-4), 2 = 1x1 (every pixel, used for half-res tightened stride).
public bool SharcIsUpdatePixel(uint2 px, uint frameIndex, uint strideMode)
{
    if (strideMode >= 2u) return true;
    if (strideMode == 1u)
    {
        uint2 tile = px >> 1u;
        uint2 local = px & 1u;
        uint idx = (frameIndex + tile.x * 3u + tile.y * 5u) & 3u;
        uint2 target = uint2((idx >> 1u) ^ (idx & 1u), idx & 1u);
        return all(local == target);
    }

    static const uint2 kOffsets16[16] = {
        uint2(0, 0), uint2(2, 2), uint2(2, 0), uint2(0, 2),
        uint2(1, 1), uint2(3, 3), uint2(3, 1), uint2(1, 3),
        uint2(1, 0), uint2(3, 2), uint2(3, 0), uint2(1, 2),
        uint2(0, 1), uint2(2, 3), uint2(2, 1), uint2(0, 3)
    };
    uint2 tile = px >> 2u;
    uint2 local = px & 3u;
    uint idx = (frameIndex + tile.x * 7u + tile.y * 13u) & 15u;
    return all(local == kOffsets16[idx]);
}

// Inserts/touches a voxel (and optionally lod + 1 when transitioning or on discrete toggles) and deposits
// bounce radiance, optional guiding lobe, optional normal gradient, and optional unmodulated direct irradiance.
public void SharcDepositVertex(
    RWStructuredBuffer<uint> keyLoBuf,
    RWStructuredBuffer<uint> keyHiBuf,
    RWStructuredBuffer<uint2> cellCoordsBuf,
    RWStructuredBuffer<uint> lastUsedBuf,
    RWStructuredBuffer<SharcAccumUint4> accumBounce,
    RWStructuredBuffer<SharcAccumUint4> accumDirect,
    RWStructuredBuffer<SharcAccumInt4> accumGuides,
    RWStructuredBuffer<SharcAccumInt4> accumGradients,
    float3 worldPos,
    float3 normal,
    float3 camPos,
    uint frameIndex,
    float3 incomingBounce,
    bool hasBounce,
    float3 outDir,
    float3 directIrrad,
    bool hasDirect,
    uint cellFlags,
    bool doGuides,
    bool doGradients,
    bool doDirect,
    bool forceCoarse,
    bool skipIfTlasOwned = false)
{
    float dist = length(worldPos - camPos);
    if (dist > RT_CACHE_FADE_END + 4.0) return;

    uint lod = RtCacheComputeLod(dist);
    uint lodSteps = (lod < RT_CACHE_MAX_LOD && (forceCoarse || RtCacheNextLodWeight(dist, lod) > 0.0)) ? 2u : 1u;
    float3 clampedBounce = min(max(incomingBounce, float3(0.0)), float3(SHARC_MAX_DEPOSIT_RADIANCE));
    float luma = dot(clampedBounce, float3(0.2126, 0.7152, 0.0722));

    for (uint step = 0u; step < lodSteps; step++)
    {
        uint slot = SharcInsertOrTouch(
            keyLoBuf, keyHiBuf, cellCoordsBuf, lastUsedBuf,
            worldPos, normal, camPos, frameIndex, cellFlags, step);
        if (slot == 0xFFFFFFFFu) continue;
        if (skipIfTlasOwned && (cellCoordsBuf[slot].y & 0x80000000u) != 0u) continue;

        if (hasBounce && SharcDepositBounce(accumBounce, slot, clampedBounce))
        {
            if (doGuides)
                SharcDepositGuide(accumGuides, slot, outDir, luma);
            if (doGradients)
                SharcDepositGradient(accumGradients, slot, outDir, normal, luma);
        }
        if (doDirect && hasDirect)
            SharcDepositDirect(accumDirect, slot, directIrrad);
    }
}
