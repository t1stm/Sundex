// Phase 5 RTGI Pass 3: Multi-bounce spatial-hash radiance cache updater (Compute RayQuery).
// Dispatched indirectly over ActiveCellList; traces stratified cosine-weighted hemisphere rays per cell,
// evaluates direct lighting (sun + thin-leaf transmission + point lights + emissives) via r3d_rt_hit,
// adds recursive multi-bounce radiance from the cache itself, and blends via firefly-clamped EMA.
import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;
import r3d_rt_cache_common;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] StructuredBuffer<RtLightShade> LightShades;
[[vk::binding(5, 0)]] Sampler2D SkyLut;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] RWStructuredBuffer<float4> CellData;
[[vk::binding(10, 0)]] RWStructuredBuffer<RtCacheMeta> CellMeta;
[[vk::binding(11, 0)]] RWStructuredBuffer<uint> CellLastUsed;
[[vk::binding(12, 0)]] StructuredBuffer<uint> ActiveCellList;
[[vk::binding(13, 0)]] StructuredBuffer<uint> DispatchArgs;
[[vk::binding(14, 0)]] Sampler2DArrayShadow ShadowMap;
[[vk::binding(15, 0)]] StructuredBuffer<uint> LightGrid;

// The sun's shadows at ray hits: from the shadow map, or traced.
[SpecializationConstant] const bool UseShadowMap = false;

// Whether cells also hold the direct light at them, for the final gather and the rays here to use at their hits.
[SpecializationConstant] const bool CacheDirectLight = false;

struct RtCacheUpdatePush
{
    uint  FrameIndex;
    uint  RecordCount;
    uint  AtmosphereEnabled;
    uint  RaysPerCell;
    uint  MaxUpdates;
    float AlphaFloor;
    uint  Pad1;
    uint  Pad2;
};
[[vk::push_constant]] ConstantBuffer<RtCacheUpdatePush> Push;

// R2 low-discrepancy sequence + per-slot Cranley-Patterson rotation for fast variance reduction.
float2 SampleR2(uint slot, uint sampleIndex)
{
    uint h0 = RtCacheHashMix(slot * 747796405u + 2891336453u);
    uint h1 = RtCacheHashMix(slot * 277803737u + 1664525u);
    float2 shift = float2(float(h0 >> 8u), float(h1 >> 8u)) * (1.0 / 16777216.0);
    float n = float(sampleIndex);
    return frac(shift + float2(0.7548776662 * n, 0.5698402910 * n));
}

float3 SampleCosineHemisphere(float3 n, float u1, float u2)
{
    float r = sqrt(saturate(u1));
    float phi = 2.0 * RtPi * u2;
    float x = r * cos(phi);
    float y = r * sin(phi);
    float z = sqrt(max(0.0, 1.0 - u1));
    float3 t, b;
    RtCacheBuildOrthonormalBasis(n, t, b);
    return normalize(t * x + b * y + n * z);
}

bool LookupCacheBounce(float3 worldPos, float3 normal, float3 camPos, out float3 radiance, out uint foundSlot)
{
    float dist = length(worldPos - camPos);
    if (dist > RT_CACHE_FADE_END + 8.0)
    {
        radiance = float3(0.0);
        foundSlot = 0xFFFFFFFFu;
        return false;
    }

    uint lod = RtCacheComputeLod(dist);
    if (RtCacheProbeBuffers(HashKeyLo, HashKeyHi, CellData, worldPos, normal, lod, radiance, foundSlot))
        return true;

    if (lod < RT_CACHE_MAX_LOD)
    {
        if (RtCacheProbeBuffers(HashKeyLo, HashKeyHi, CellData, worldPos, normal, lod + 1u, radiance, foundSlot))
            return true;
    }

    radiance = float3(0.0);
    return false;
}

bool LookupCacheDirect(uint slot, out float3 radiance)
{
    float4 data = slot < RT_CACHE_TABLE_SIZE ? CellData[slot + RT_CACHE_DIRECT] : float4(0.0);
    radiance = data.xyz;
    return data.w >= RT_CACHE_DIRECT_MIN_SAMPLES;
}

// The light that ray r of a cell's raysPerCell brings in, and through the first one the direct light at the cell itself.
float3 TraceCellRay(uint slot, uint r, uint raysPerCell, RtCacheMeta meta, float3 normal, uint lod, uint cellFlags,
    uint cellStep, out float3 cellDirect)
{
    cellDirect = float3(0.0);
    float3 origin = meta.Position + normal * clamp(RtCacheCellSize(lod) * 0.04, 0.022, 0.10);
    float3 camPos = Frame.CameraPosNear.xyz;
    bool atmoEnabled = Push.AtmosphereEnabled != 0u;
    float2 xi = SampleR2(slot, cellStep * raysPerCell + r);
    // Stratify elevation across rays within the same frame to cut single-frame variance.
    float u1 = (float(r) + xi.x) / float(raysPerCell);
    float3 rayDir = SampleCosineHemisphere(normal, u1, xi.y);

    float3 rayRad = float3(0.0);
    RtHitSurface hit = (RtHitSurface)0;
    bool shadeHit = false;
    RtClosestHit hitInfo;
    if (Push.RecordCount > 0u && TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, rayDir, 0.005, 180.0, RT_MASK_ALL, hitInfo,
            RAY_FLAG_CULL_BACK_FACING_TRIANGLES))
    {
        RtGeometryRecord rec = RtRecords[hitInfo.RecordIndex];
        hit = FetchHitSurface(rec, hitInfo, Materials);

        float3 V = -rayDir;
        float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
        float3 N = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;

        // Recursive multi-bounce: CellData stores cosine-weighted incoming radiance (Irradiance / Pi),
        // so Lambertian exitance is simply cacheRadiance * diffuseAlbedo (no extra / Pi!).
        float3 bounce = float3(0.0);
        float3 cacheFront, directFront;
        uint hitSlot;
        uint hitFlags = RtCacheFlags((hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u, RtIsTree(hit.Kind));
        float3 diffuseAlbedo = hit.Albedo * (1.0 - hit.Metallic);
        bool found = LookupCacheBounce(hit.WorldPos, N, camPos, cacheFront, hitSlot);
        bool cached = CacheDirectLight && LookupCacheDirect(hitSlot, directFront);
        float3 direct = cached ? hit.Emissive + directFront * diffuseAlbedo : float3(0.0);
        if (found)
        {
            // Slightly dampen recursive leaf-to-leaf feedback to eliminate chromatic crown oscillation.
            if (hit.Kind == RT_KIND_TREE_LEAF)
                diffuseAlbedo *= 0.85;
            bounce += cacheFront * diffuseAlbedo;
            if (hitSlot < RT_CACHE_TABLE_SIZE)
                CellLastUsed[hitSlot] = Push.FrameIndex;
        }
        else if (r == 0u && length(hit.WorldPos - camPos) < 96.0)
        {
            // Opportunistically seed out-of-frustum / backface bounce surfaces so multi-bounce converges globally.
            RtCacheInsertOrTouch(
                HashKeyLo, HashKeyHi, CellData, CellMeta, CellLastUsed,
                hit.WorldPos, N, camPos, Push.FrameIndex, hitFlags);
        }

        if ((hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0))
        {
            float3 cacheBack, directBack;
            uint backSlot;
            found = LookupCacheBounce(hit.WorldPos, -N, camPos, cacheBack, backSlot);
            cached = cached && LookupCacheDirect(backSlot, directBack);
            if (cached) direct += directBack * hit.TransmissionAlbedo;
            if (found)
            {
                bounce += cacheBack * (hit.TransmissionAlbedo * 0.72);
                if (backSlot < RT_CACHE_TABLE_SIZE)
                    CellLastUsed[backSlot] = Push.FrameIndex;
            }
            else if (r == 0u && length(hit.WorldPos - camPos) < 72.0)
            {
                RtCacheInsertOrTouch(
                    HashKeyLo, HashKeyHi, CellData, CellMeta, CellLastUsed,
                    hit.WorldPos, -N, camPos, Push.FrameIndex, hitFlags);
            }
        }

        shadeHit = !cached;
        rayRad = min(cached ? direct : float3(0.0), float3(10.0)) + bounce;
    }
    else
    {
        rayRad = EvaluateRtSkyMiss(rayDir, Frame, SkyLut, atmoEnabled, false);
    }

    // Both points go through one call, as every inlined copy of it makes the shader larger and slower.
    [loop]
    for (uint i = 0u; i < (CacheDirectLight ? 2u : 1u); i++)
    {
        bool cell = i == 1u;
        if (cell ? r != 0u || Push.RecordCount == 0u : !shadeHit) continue;
        RtHitSurface s = hit;
        if (cell) s = MakeRtCellSurface(meta.Position, normal, (cellFlags & RT_CACHE_FLAG_TREE) != 0u);
        float3 direct = min(EvaluateDirectHitRadianceWithShadowMap(
            s, cell ? -normal : rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
            Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap), float3(10.0));
        if (cell) cellDirect = direct;
        else rayRad += direct;
    }

    if (any(isnan(rayRad)) || any(isinf(rayRad)))
        rayRad = float3(0.0);
    rayRad = max(rayRad, float3(0.0));
    float rayLuma = RtLuminance(rayRad);
    if (rayLuma > 16.0)
        rayRad *= 16.0 * rcp(rayLuma);
    return rayRad;
}

// A cell's rays each have a thread of their own, next to each other in the group, as the pass takes as long as its slowest
// thread. The first of them then blends their light into the cell.
groupshared float3 gsRadiance[64];

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    uint raysPerCell = Push.RaysPerCell; // a power of two up to 8
    uint cell = tid.x / raysPerCell;
    uint r = tid.x % raysPerCell;
    uint slot = cell < min(DispatchArgs[3], Push.MaxUpdates) ? ActiveCellList[cell] : 0xFFFFFFFFu;
    bool live = slot < RT_CACHE_TABLE_SIZE && HashKeyLo[slot] != RT_CACHE_EMPTY && HashKeyLo[slot] != RT_CACHE_TOMBSTONE;

    float3 prevRad = float3(0.0);
    float prevCount = 0.0;
    gsRadiance[lane] = float3(0.0);
    float3 cellDirect = float3(0.0);
    if (live)
    {
        RtCacheMeta meta = CellMeta[slot];
        float3 normal;
        uint lod, faceId, cellFlags;
        RtCacheUnpackMeta(meta.PackedNormalLodFlags, normal, lod, faceId, cellFlags);

        float4 prev = CellData[slot];
        prevRad = (any(isnan(prev.xyz)) || any(isinf(prev.xyz))) ? float3(0.0) : max(prev.xyz, float3(0.0));
        prevCount = (isnan(prev.w) || isinf(prev.w)) ? 0.0 : max(prev.w, 0.0);

        // Advance R2 consecutively through the cell's own sample count while warming up so striped updates never skip
        // low-discrepancy strata, then continue advancing with masked FrameIndex at steady state.
        uint cellStep = prevCount < (RT_CACHE_MAX_SAMPLES - 0.5)
            ? uint(prevCount)
            : (uint(RT_CACHE_MAX_SAMPLES) + (Push.FrameIndex & 0xFFFFu));
        gsRadiance[lane] = TraceCellRay(slot, r, raysPerCell, meta, normal, lod, cellFlags, cellStep, cellDirect);
    }
    GroupMemoryBarrierWithGroupSync();
    if (!live || r != 0u) return;

    float3 sumRadiance = float3(0.0);
    for (uint i = 0u; i < raysPerCell; i++) sumRadiance += gsRadiance[lane + i];

    float3 avgRad = sumRadiance / float(raysPerCell);
    float alphaFloor = clamp(Push.AlphaFloor > 0.0 ? Push.AlphaFloor : 0.015, 0.01, 0.25);

    // Hue-preserving luminance firefly clamp once the cell mean is established (relaxed during lighting changes).
    if (prevCount >= 4.0)
    {
        float prevLuma = RtLuminance(prevRad);
        float curLuma = RtLuminance(avgRad);
        float changeBoost = saturate((alphaFloor - 0.015) / (0.15 - 0.015));
        float maxLuma = max(
            prevLuma * lerp(3.0, 8.0, changeBoost) + lerp(0.35, 2.0, changeBoost),
            lerp(1.5, 6.0, changeBoost));
        if (curLuma > maxLuma && curLuma > 1e-5)
            avgRad *= maxLuma * rcp(curLuma);
    }
    else
    {
        float curLuma = RtLuminance(avgRad);
        if (curLuma > 16.0)
            avgRad *= 16.0 * rcp(curLuma);
    }

    float newCount = min(prevCount + 1.0, RT_CACHE_MAX_SAMPLES);
    float alpha = prevCount < 0.5 ? 1.0 : max(rcp(newCount), alphaFloor);
    float3 newRad = lerp(prevRad, avgRad, alpha);
    CellData[slot] = float4(newRad, newCount);

    if (CacheDirectLight && !any(isnan(cellDirect)) && !any(isinf(cellDirect)))
    {
        float4 prevDirect = CellData[slot + RT_CACHE_DIRECT];
        float count = min(prevDirect.w + 1.0, RT_CACHE_MAX_SAMPLES);
        float blend = max(max(rcp(count), alphaFloor), RT_CACHE_DIRECT_ALPHA);
        CellData[slot + RT_CACHE_DIRECT] = float4(lerp(prevDirect.xyz, cellDirect, blend), count);
    }
}
