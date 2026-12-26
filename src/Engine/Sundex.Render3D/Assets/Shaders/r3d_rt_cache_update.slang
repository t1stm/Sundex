// Phase 5 RTGI Pass 3: Multi-bounce spatial-hash radiance cache updater (Compute RayQuery).
// Dispatched indirectly over ActiveCellList; traces stratified cosine-weighted hemisphere rays per cell,
// evaluates direct lighting (sun + thin-leaf transmission + point lights + emissives) via r3d_rt_hit,
// adds recursive multi-bounce radiance from the cache itself, and blends via firefly-clamped EMA.
import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;
import r3d_rt_cache_common;
import r3d_rt_light_changes;
import r3d_rt_guide;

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
[[vk::binding(16, 0)]] ConstantBuffer<RtLightChanges> Changes;
[[vk::binding(17, 0)]] RWStructuredBuffer<RtCacheBlock> Blocks;
[[vk::binding(18, 0)]] RWStructuredBuffer<float4> CellGuides; // by slot (r3d_rt_guide), another buffer without Push.Guides

// The sun's shadows at ray hits: from the shadow map, or traced.
[SpecializationConstant] const bool UseShadowMap = false;

// The brightest light, in scene units, that a ray takes from a lit surface. A flashlight or a lamp close by makes tens of
// these, and all of it counts for how bright the room is. Glowing things stay at the lower limit: small bright ones are found
// by few rays, and most are lamps, whose light the scene has anyway.
static const float MaxRayRadiance = 64.0;
static const float MaxGlow = 10.0;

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
    uint  Pass;      // from the second one in a frame on, only cells near a lamp that changed are updated
    float DeltaTime; // of a pass
    float DirectAlpha; // how much of its direct light a settled cell replaces
    uint  Gradients;  // whether cells also learn how their light changes with the normal
    uint  Shown;      // whether the picture shows cells directly, without a gather that averages many of them
    uint  Guides;     // whether cells also learn where their light comes from, for path_gather's rays to go there
    uint  FlushFlags; // bit 0 = 4x rays/cell on discrete toggle, bit 1 = drop stale bounce on pass 0 (when passes >= 3)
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
    uint cellStep, out float3 cellDirect, out float3 rayDir)
{
    cellDirect = float3(0.0);
    float3 origin = meta.Position + normal * clamp(RtCacheCellSize(lod) * 0.04, 0.022, 0.10);
    float3 camPos = Frame.CameraPosNear.xyz;
    bool atmoEnabled = Push.AtmosphereEnabled != 0u;
    float2 xi = SampleR2(slot, cellStep * raysPerCell + r);
    // Stratify elevation across rays within the same frame to cut single-frame variance.
    float u1 = (float(r) + xi.x) / float(raysPerCell);
    rayDir = SampleCosineHemisphere(normal, u1, xi.y);

    float3 rayRad = float3(0.0);
    RtHitSurface hit = (RtHitSurface)0;
    bool shadeHit = false;
    RtClosestHit hitInfo;
    if (Push.RecordCount > 0u && TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, rayDir, 0.005, 180.0, RT_MASK_ALL, hitInfo,
            RAY_FLAG_CULL_BACK_FACING_TRIANGLES, true))
    {
        RtGeometryRecord rec = RtRecords[hitInfo.RecordIndex];
        hit = FetchHitSurface(rec, hitInfo, Materials);
        hit.Emissive = min(hit.Emissive, float3(MaxGlow));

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
        bool staleBounce = Push.Pass == 0u && (Push.FlushFlags & 2u) != 0u
            && RtLightChangeFrames(Changes, hit.WorldPos, 8.0, Push.DeltaTime * float(RtCacheUpdateStride(lod))) <= 1.05;
        bool found = LookupCacheBounce(hit.WorldPos, N, camPos, cacheFront, hitSlot);
        bool cached = !staleBounce && CacheDirectLight && !RtLightChangeNear(Changes, hit.WorldPos, 0.5)
            && LookupCacheDirect(hitSlot, directFront);
        float3 direct = cached ? hit.Emissive + directFront * diffuseAlbedo : float3(0.0);
        if (found)
        {
            // Slightly dampen recursive leaf-to-leaf feedback to eliminate chromatic crown oscillation.
            if (hit.Kind == RT_KIND_TREE_LEAF)
                diffuseAlbedo *= 0.85;
            if (!staleBounce)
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
                if (!staleBounce)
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
        rayRad = (cached ? direct : float3(0.0)) + bounce;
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
        float3 direct = EvaluateDirectHitRadianceWithShadowMap<1>(
            s, cell ? -normal : rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
            Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
        if (cell) cellDirect = direct;
        else rayRad += direct;
    }

    if (any(isnan(rayRad)) || any(isinf(rayRad)))
        rayRad = float3(0.0);
    rayRad = max(rayRad, float3(0.0));
    float rayLuma = RtLuminance(rayRad);
    if (rayLuma > MaxRayRadiance)
        rayRad *= MaxRayRadiance * rcp(rayLuma);
    return rayRad;
}

// A cell's rays each have a thread of their own, next to each other in the group, as the pass takes as long as its slowest
// thread. The first of them then blends their light into the cell.
groupshared float3 gsRadiance[64];
groupshared float3 gsGradient[64];
groupshared float4 gsGuide[64];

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
    float3 prevGradient = float3(0.0);
    float prevCount = 0.0;
    gsRadiance[lane] = float3(0.0);
    gsGradient[lane] = float3(0.0);
    gsGuide[lane] = float4(0.0);
    float3 cellDirect = float3(0.0);
    float maxCount = RT_CACHE_MAX_SAMPLES;
    uint block = 0u;
    if (live)
    {
        RtCacheMeta meta = CellMeta[slot];
        float3 normal;
        uint lod, faceId, cellFlags;
        RtCacheUnpackMeta(meta.PackedNormalLodFlags, normal, lod, faceId, cellFlags);

        // By where the cell is, not by what its rays hit: rays that found the lamp would then count for more.
        maxCount = min(maxCount, RtLightChangeFrames(Changes, meta.Position, 8.0, Push.DeltaTime * float(RtCacheUpdateStride(lod))));
        live = Push.Pass == 0u || maxCount < RT_CACHE_MAX_SAMPLES;
        block = RtCacheBlockIndex(meta.Position, lod);

        if (live)
        {
            float4 prev = CellData[RtCacheCell(slot)];
            prevGradient = CellData[RtCacheCell(slot) + 1u].xyz;
            if (any(isnan(prevGradient)) || any(isinf(prevGradient))) prevGradient = float3(0.0);
            prevRad = (any(isnan(prev.xyz)) || any(isinf(prev.xyz))) ? float3(0.0) : max(prev.xyz, float3(0.0));
            prevCount = (isnan(prev.w) || isinf(prev.w)) ? 0.0 : max(prev.w, 0.0);
        }

        // Advance R2 consecutively through the cell's own sample count while warming up so striped updates never skip
        // low-discrepancy strata, then continue advancing with masked FrameIndex at steady state.
        uint cellStep = prevCount < (RT_CACHE_MAX_SAMPLES - 0.5) && maxCount >= RT_CACHE_MAX_SAMPLES
            ? uint(prevCount)
            : (uint(RT_CACHE_MAX_SAMPLES) + (Push.FrameIndex & 0xFFFFu) + Push.Pass * 7919u);
        // On a discrete lamp toggle/note (FlushFlags bit 0), changed cells trace 4x stratified rays per pass so frame 0
        // has zero 2-ray cache patches; continuous camera/flashlight movement stays at 1x for full framerate.
        uint subRays = (live && (Push.FlushFlags & 1u) != 0u && maxCount < 3.5) ? 4u : 1u;
        float3 sumLight = float3(0.0);
        float4 sumGuide = float4(0.0);
        float3 sumGrad = float3(0.0);
        if (live)
        {
            for (uint s = 0u; s < subRays; s++)
            {
                float3 rayDir = normal;
                float3 subDirect = float3(0.0);
                float3 light = TraceCellRay(slot, r * subRays + s, raysPerCell * subRays, meta, normal, lod, cellFlags,
                    cellStep, subDirect, rayDir);
                if (s == 0u) cellDirect = subDirect;
                sumLight += light;
                sumGuide += RtGuideSample(rayDir, RtLuminance(light));
                float up = dot(rayDir, normal);
                if (Push.Gradients != 0u)
                    sumGrad += (rayDir - normal * up) * (RtLuminance(light) / max(up, 0.2));
            }
            float invSub = rcp(float(subRays));
            gsRadiance[lane] = sumLight * invSub;
            gsGuide[lane] = sumGuide * invSub;
            gsGradient[lane] = sumGrad * invSub;
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (!live || r != 0u) return;

    float3 sumRadiance = float3(0.0);
    float3 sumGradient = float3(0.0);
    for (uint i = 0u; i < raysPerCell; i++)
    {
        sumRadiance += gsRadiance[lane + i];
        sumGradient += gsGradient[lane + i];
    }

    float3 avgRad = sumRadiance / float(raysPerCell);
    // Below the most samples a cell can have, each counts the same. On pass 3 of a fresh-jump flush, blend with pass 2
    // (which already holds clean 1st..3rd bounces with zero stale light) to double effective rays on frame 0.
    float newCount = min(prevCount + 1.0, maxCount);
    float alpha = newCount < RT_CACHE_MAX_SAMPLES ? max(rcp(newCount), Push.AlphaFloor) : Push.AlphaFloor;
    if (Push.Pass >= 3u && maxCount <= 1.05)
        alpha = 0.5;

    // Light isn't limited here: light from a small bright spot reaches few rays, and each has to count for the ones that
    // missed. Instead the average is long, and shorter only where many cells agree that something changed.
    float refresh = Blocks[block].Refresh;
    alpha = max(alpha, 0.5 * refresh);
    if (Push.Pass == 0u && prevCount >= 8.0)
    {
        float unit = 16.0 / RtCacheBlockScale(Blocks[block].Light);
        float held = RtLuminance(prevRad);
        float traced = RtLuminance(avgRad);
        InterlockedAdd(Blocks[block].ChangeSum, int(round(clamp((traced - held) * unit, -65536.0, 65536.0))));
        InterlockedAdd(Blocks[block].LightSum, uint(round(min(max(traced, held) * unit, 65536.0))));
        InterlockedAdd(Blocks[block].Cells, 1u);
    }
    // Shown directly, one cell that a rare bright ray lifted is a blotch, so there the light is limited at the cost of some of it.
    float keep = 1.0;
    if (Push.Shown != 0u)
    {
        float luma = RtLuminance(avgRad);
        float most = newCount < 5.0 ? 16.0
            : max(RtLuminance(prevRad) * lerp(3.0, 8.0, refresh) + lerp(0.35, 2.0, refresh), lerp(1.5, 6.0, refresh));
        keep = min(1.0, most / max(luma, 1e-6));
        avgRad *= keep;
    }

    float3 newRad = lerp(prevRad, avgRad, alpha);
    CellData[RtCacheCell(slot)] = float4(newRad, newCount);
    // What cells learnt before Gradients was turned off still has to fade.
    if (Push.Gradients != 0u || any(prevGradient != 0.0))
        CellData[RtCacheCell(slot) + 1u] = float4(lerp(prevGradient, sumGradient * (keep / float(raysPerCell)), alpha), 0.0);
    if (Push.Guides != 0u)
    {
        float4 guide = float4(0.0);
        for (uint i = 0u; i < raysPerCell; i++) guide += gsGuide[lane + i];
        // The first sample of a new cell replaces what the slot's last owner left.
        CellGuides[slot] = lerp(prevCount > 0.0 ? CellGuides[slot] : float4(0.0), guide / float(raysPerCell), alpha);
    }

    if (CacheDirectLight && !any(isnan(cellDirect)) && !any(isinf(cellDirect)))
    {
        float4 prevDirect = CellData[slot + RT_CACHE_DIRECT];
        float count = min(prevDirect.w + 1.0, maxCount);
        float blend = max(max(max(rcp(count), Push.AlphaFloor), Push.DirectAlpha), refresh);
        CellData[slot + RT_CACHE_DIRECT] = float4(lerp(prevDirect.xyz, cellDirect, blend), count);
    }
}
