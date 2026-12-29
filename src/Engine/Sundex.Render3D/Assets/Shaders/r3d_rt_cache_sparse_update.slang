// SHaRC Phase 1 sparse cache updater: runs over 4x4 jittered screen tiles, traces a short 2-bounce diffuse path
// from the primary surface (plus thin-transmissive back-face and depth-divergent grass fallback), reads immutable
// resolved CellData at bounce termination, and back-propagates fixed-point deposits into AccumBounce / AccumDirect /
// AccumGuides / AccumGradients for RT_CacheResolve.
import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;
import r3d_rt_cache_common;
import r3d_rt_light_changes;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] StructuredBuffer<RtLightShade> LightShades;
[[vk::binding(5, 0)]] Sampler2D SkyLut;
[[vk::binding(6, 0)]] Sampler2D DepthTex;
[[vk::binding(7, 0)]] Sampler2DArrayShadow ShadowMap;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] StructuredBuffer<uint> LightGrid;
[[vk::binding(10, 0)]] ConstantBuffer<RtLightChanges> Changes;
[[vk::binding(11, 0)]] StructuredBuffer<float4> CellData; // immutable resolved cache from previous frame / pass
[[vk::binding(12, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(13, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(14, 0)]] RWStructuredBuffer<uint2> CellCoords;
[[vk::binding(15, 0)]] RWStructuredBuffer<uint> CellLastUsed;
[[vk::binding(16, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumBounce;
[[vk::binding(17, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumDirect;
[[vk::binding(18, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGuides;
[[vk::binding(19, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGradients;

// The sun's shadows at ray hits: from the shadow map, or traced.
[SpecializationConstant] const bool UseShadowMap = false;

// Whether cells also hold the direct light at them, for the final gather and the rays here to use at their hits.
[SpecializationConstant] const bool CacheDirectLight = false;

static const float MaxRayRadiance = 64.0;
static const float MaxGlow = 10.0;

struct SparseUpdatePush
{
    float4x4 InvViewProj;
    uint     Width;
    uint     Height;
    uint     FrameIndex;
    uint     RecordCount;
    uint     AtmosphereEnabled;
    uint     Flags;     // bit 0 = Guides, bit 1 = Gradients, bit 2 = DropStaleBounce, bit 3 = ForceCoarseDeposit, bit 4 = SmallTile2x2
    uint     Pass;
    float    DeltaTime;
};
[[vk::push_constant]] ConstantBuffer<SparseUpdatePush> Push;

static const uint2 TileOffsets[16] = {
    uint2(0, 0), uint2(2, 2), uint2(2, 0), uint2(0, 2),
    uint2(1, 1), uint2(3, 3), uint2(3, 1), uint2(1, 3),
    uint2(1, 0), uint2(3, 2), uint2(3, 0), uint2(1, 2),
    uint2(0, 1), uint2(2, 3), uint2(2, 1), uint2(0, 3)
};

static const uint2 TileOffsets2[4] = {
    uint2(0, 0), uint2(1, 1), uint2(1, 0), uint2(0, 1)
};

float Rand01(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return float(((word >> 22u) ^ word) >> 8u) * (1.0 / 16777216.0);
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

float3 ClampRadiance(float3 rad)
{
    if (any(isnan(rad)) || any(isinf(rad)))
        return float3(0.0);
    rad = max(rad, float3(0.0));
    float luma = RtLuminance(rad);
    if (luma > MaxRayRadiance)
        rad *= MaxRayRadiance * rcp(luma);
    return rad;
}

float3 ReconstructWorldPos(uint2 px, float depth)
{
    float2 uv = (float2(px) + 0.5) / float2(float(Push.Width), float(Push.Height));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 wp = mul(float4(ndc, depth, 1.0), Push.InvViewProj);
    return wp.xyz / max(wp.w, 1e-7);
}

float3 EstimateDepthNormal(uint2 px, float3 centerPos, float3 rayDir)
{
    uint2 pxR = uint2(min(px.x + 1u, Push.Width - 1u), px.y);
    uint2 pxD = uint2(px.x, min(px.y + 1u, Push.Height - 1u));
    float dR = DepthTex.Load(int3(int(pxR.x), int(pxR.y), 0)).r;
    float dD = DepthTex.Load(int3(int(pxD.x), int(pxD.y), 0)).r;

    if (dR > 0.0 && dD > 0.0)
    {
        float3 pR = ReconstructWorldPos(pxR, dR);
        float3 pD = ReconstructWorldPos(pxD, dD);
        float3 e1 = pR - centerPos;
        float3 e2 = pD - centerPos;
        if (dot(e1, e1) < 1.0 && dot(e2, e2) < 1.0)
        {
            float3 n = cross(e2, e1);
            float lenSq = dot(n, n);
            if (lenSq > 1e-10)
            {
                n *= rsqrt(lenSq);
                return dot(n, -rayDir) < 0.0 ? -n : n;
            }
        }
    }
    return float3(0.0, 1.0, 0.0);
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

float3 EvalDirect(RtHitSurface s, float3 rayDir)
{
    if (Push.RecordCount == 0u) return s.Emissive;
    return EvaluateDirectHitRadianceWithShadowMap<1>(
        s, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
        Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
}

void DepositVertex(
    float3 worldPos,
    float3 normal,
    float3 camPos,
    float3 incomingBounce,
    float3 outDir,
    float3 directIrrad,
    bool hasDirect,
    uint cellFlags,
    bool forceCoarse,
    bool skipIfTlasOwned = false)
{
    float dist = length(worldPos - camPos);
    if (dist > RT_CACHE_FADE_END + 4.0) return;

    uint lod = RtCacheComputeLod(dist);
    uint lodSteps = (lod < RT_CACHE_MAX_LOD && (forceCoarse || RtCacheNextLodWeight(dist, lod) > 0.0)) ? 2u : 1u;
    float luma = RtLuminance(min(max(incomingBounce, float3(0.0)), float3(SHARC_MAX_DEPOSIT_RADIANCE)));
    bool doGuides = (Push.Flags & 1u) != 0u;
    bool doGradients = (Push.Flags & 2u) != 0u;

    for (uint step = 0u; step < lodSteps; step++)
    {
        uint slot = SharcInsertOrTouch(
            HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
            worldPos, normal, camPos, Push.FrameIndex, cellFlags, step);
        if (slot == 0xFFFFFFFFu) continue;
        if (skipIfTlasOwned && (CellCoords[slot].y & 0x80000000u) != 0u) continue;

        if (SharcDepositBounce(AccumBounce, slot, incomingBounce))
        {
            if (doGuides)
                SharcDepositGuide(AccumGuides, slot, outDir, luma);
            if (doGradients)
                SharcDepositGradient(AccumGradients, slot, outDir, normal, luma);
        }
        if (CacheDirectLight && hasDirect)
            SharcDepositDirect(AccumDirect, slot, directIrrad);
    }
}

// Traces a single cosine-weighted bounce ray and evaluates direct + immutable tail cache radiance.
float3 TraceTerminalBounce(
    float3 origin,
    float3 normal,
    float3 camPos,
    float coneStart,
    uint rayFlags,
    float tMin,
    bool dropStale,
    bool atmoEnabled,
    inout uint rng,
    out float3 outDir)
{
    outDir = SampleCosineHemisphere(normal, Rand01(rng), Rand01(rng));
    RtClosestHit hitInfo;
    if (Push.RecordCount == 0u || !TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, outDir, tMin, 180.0, RT_MASK_ALL, hitInfo, rayFlags, true))
    {
        return ClampRadiance(EvaluateRtSkyMiss(outDir, Frame, SkyLut, atmoEnabled, false));
    }

    RtHitSurface hit = FetchHitSurface(RtRecords[hitInfo.RecordIndex], hitInfo, Materials, coneStart + hitInfo.T * 0.25, false);
    hit.Emissive = min(hit.Emissive, float3(MaxGlow));

    float3 V = -outDir;
    float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
    float3 N = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;
    bool thin = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);
    float3 diffuseAlbedo = hit.Albedo * (1.0 - hit.Metallic);

    bool stale = dropStale && RtLightChangeFrames(Changes, hit.WorldPos, 8.0, max(Push.DeltaTime, 1e-4)) <= 1.05;

    float3 bounce = float3(0.0);
    float3 cacheFront, directFront;
    uint hitSlot;
    bool found = LookupCacheBounce(hit.WorldPos, N, camPos, cacheFront, hitSlot);
    bool cached = !stale && CacheDirectLight && hit.Metallic <= 0.25
        && !RtLightChangeNear(Changes, hit.WorldPos, 0.5) && LookupCacheDirect(hitSlot, directFront);
    float3 direct = cached ? hit.Emissive + directFront * diffuseAlbedo : float3(0.0);

    if (found && !stale)
    {
        float3 dampAlbedo = hit.Kind == RT_KIND_TREE_LEAF ? diffuseAlbedo * 0.85 : diffuseAlbedo;
        bounce += cacheFront * dampAlbedo;
    }

    if (thin)
    {
        float3 cacheBack, directBack;
        uint backSlot;
        bool foundBack = LookupCacheBounce(hit.WorldPos, -N, camPos, cacheBack, backSlot);
        cached = cached && LookupCacheDirect(backSlot, directBack);
        if (cached) direct += directBack * hit.TransmissionAlbedo;
        if (foundBack && !stale) bounce += cacheBack * (hit.TransmissionAlbedo * 0.72);
    }

    if (!cached)
        direct = EvalDirect(hit, outDir);

    return ClampRadiance(direct + bounce);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    bool tile2x2 = (Push.Flags & 16u) != 0u;
    uint tileShift = tile2x2 ? 1u : 2u;
    uint tileCountX = (Push.Width + ((1u << tileShift) - 1u)) >> tileShift;
    uint tileCountY = (Push.Height + ((1u << tileShift) - 1u)) >> tileShift;
    if (tid.x >= tileCountX || tid.y >= tileCountY) return;

    uint2 jitter = tile2x2
        ? TileOffsets2[(Push.FrameIndex + Push.Pass * 3u + (tid.x * 3u + tid.y * 5u)) & 3u]
        : TileOffsets[(Push.FrameIndex + Push.Pass * 5u + (tid.x * 7u + tid.y * 13u)) & 15u];
    uint2 px = (tid.xy << tileShift) + jitter;
    if (px.x >= Push.Width || px.y >= Push.Height) return;

    float2 uv = (float2(px) + 0.5) / float2(float(Push.Width), float(Push.Height));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 nearP = mul(float4(ndc, 1.0, 1.0), Push.InvViewProj);
    float4 farP  = mul(float4(ndc, 0.5, 1.0), Push.InvViewProj);
    float3 camPos = Frame.CameraPosNear.xyz;
    float3 rayDir = normalize(farP.xyz / farP.w - nearP.xyz / nearP.w);

    uint rng = RtCacheHashMix(tid.x ^ RtCacheHashMix(tid.y ^ RtCacheHashMix(Push.FrameIndex * 7919u + Push.Pass * 104729u + 1u)));
    bool atmoEnabled = Push.AtmosphereEnabled != 0u;
    bool dropStale = (Push.Flags & 4u) != 0u;
    bool forceCoarse = (Push.Flags & 8u) != 0u;

    float depth = DepthTex.Load(int3(int(px.x), int(px.y), 0)).r;
    bool hasDepth = depth > 0.0;
    float3 depthPos = float3(0.0);
    float depthDist = 1e6;
    if (hasDepth)
    {
        depthPos = ReconstructWorldPos(px, depth);
        depthDist = length(depthPos - camPos);
    }

    // 1. Primary TLAS surface: trace a 2-bounce path and back-propagate radiance into v1 and v0.
    bool tlasHit = false;
    float tlasT = 1e6;
    if (Push.RecordCount > 0u)
    {
        RtClosestHit hit0;
        if (TraceRtClosestHit(
                SceneTlas, RtRecords, Push.RecordCount, Materials,
                camPos, rayDir, max(Frame.CameraPosNear.w, 0.001), RT_CACHE_FADE_END + 4.0,
                RT_MASK_ALL, hit0, RAY_FLAG_NONE, true))
        {
            tlasHit = true;
            tlasT = hit0.T;
            RtGeometryRecord rec0 = RtRecords[hit0.RecordIndex];
            float3 pos0;
            float3 smoothN0 = RtInterpolateHitNormal(rec0, hit0.PrimitiveIndex, hit0.Barycentrics, hit0.ObjectToWorld, pos0);
            float3 frontN0 = dot(smoothN0, -rayDir) < 0.0 ? -smoothN0 : smoothN0;
            bool thin0 = RtRecordHasFlag(rec0, RT_FLAG_THIN_TRANSMISSIVE);
            bool tree0 = RtIsTree(RtRecordKind(rec0));
            uint flags0 = SHARC_CELL_FLAG_TLAS;
            float cellSize0 = RtCacheCellSize(RtCacheComputeLod(hit0.T));

            float3 directIrrad0 = float3(0.0);
            if (CacheDirectLight)
                directIrrad0 = ClampRadiance(EvalDirect(MakeRtCellSurface(pos0, frontN0, tree0), -frontN0));

            // Bounce 1: v0 -> v1
            float3 d0 = SampleCosineHemisphere(frontN0, Rand01(rng), Rand01(rng));
            float3 origin0 = pos0 + frontN0 * clamp(cellSize0 * 0.04, 0.02, 0.08);
            RtClosestHit hit1;
            if (TraceRtClosestHit(
                    SceneTlas, RtRecords, Push.RecordCount, Materials,
                    origin0, d0, 0.005, 180.0, RT_MASK_ALL, hit1,
                    RAY_FLAG_CULL_BACK_FACING_TRIANGLES, true))
            {
                float cone1 = cellSize0 * 0.5 + hit1.T * 0.25;
                RtHitSurface s1 = FetchHitSurface(RtRecords[hit1.RecordIndex], hit1, Materials, cone1, false);
                s1.Emissive = min(s1.Emissive, float3(MaxGlow));

                float3 geoN1 = dot(s1.GeoNormal, -d0) < 0.0 ? -s1.GeoNormal : s1.GeoNormal;
                float3 N1 = dot(s1.Normal, geoN1) < 0.0 ? -s1.Normal : s1.Normal;
                bool thin1 = (s1.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(s1.TransmissionAlbedo > 0.0);
                bool tree1 = RtIsTree(s1.Kind);
                float3 diffuseAlbedo1 = s1.Albedo * (1.0 - s1.Metallic);

                // Direct lighting at v1: when CacheDirectLight is active and v1 is diffuse opaque, evaluate unmodulated
                // irradiance once to both populate v1's direct cache and compute v1's outgoing direct light.
                float3 directIrrad1 = float3(0.0);
                float3 directOut1;
                bool hasDirect1 = false;
                if (CacheDirectLight && !thin1 && s1.Metallic <= 0.25)
                {
                    directIrrad1 = ClampRadiance(EvalDirect(MakeRtCellSurface(s1.WorldPos, N1, tree1), -N1));
                    directOut1 = s1.Emissive + directIrrad1 * diffuseAlbedo1;
                    hasDirect1 = true;
                }
                else
                {
                    directOut1 = EvalDirect(s1, d0);
                }

                // Bounce 2: v1 -> v2 (terminates into immutable CellData)
                float3 d1;
                float3 origin1 = s1.WorldPos + geoN1 * 0.02;
                float3 L2 = TraceTerminalBounce(
                    origin1, N1, camPos, cone1, RAY_FLAG_NONE, 0.001, dropStale, atmoEnabled, rng, d1);

                // Back-propagate to v1
                DepositVertex(s1.WorldPos, N1, camPos, L2, d1, directIrrad1, hasDirect1, SHARC_CELL_FLAG_TLAS, forceCoarse);

                // Outgoing radiance from v1 toward v0
                float3 dampAlbedo1 = s1.Kind == RT_KIND_TREE_LEAF ? diffuseAlbedo1 * 0.85 : diffuseAlbedo1;
                float3 bounce1 = L2 * dampAlbedo1;
                if (thin1)
                {
                    bool stale1 = dropStale && RtLightChangeFrames(Changes, s1.WorldPos, 8.0, max(Push.DeltaTime, 1e-4)) <= 1.05;
                    float3 cacheBack1;
                    uint backSlot1;
                    if (!stale1 && LookupCacheBounce(s1.WorldPos, -N1, camPos, cacheBack1, backSlot1))
                        bounce1 += cacheBack1 * (s1.TransmissionAlbedo * 0.72);
                }
                float3 L1 = ClampRadiance(directOut1 + bounce1);

                // Back-propagate to v0
                DepositVertex(pos0, frontN0, camPos, L1, d0, directIrrad0, CacheDirectLight, flags0, forceCoarse);
            }
            else
            {
                float3 L1 = ClampRadiance(EvaluateRtSkyMiss(d0, Frame, SkyLut, atmoEnabled, false));
                DepositVertex(pos0, frontN0, camPos, L1, d0, directIrrad0, CacheDirectLight, flags0, forceCoarse);
            }

            // Thin-transmissive primary foliage: also deposit on -frontN0 so backlit leaf undersides converge.
            if (thin0)
            {
                float3 dBack;
                float3 originBack = pos0 - frontN0 * clamp(cellSize0 * 0.04, 0.02, 0.08);
                float3 LBack = TraceTerminalBounce(
                    originBack, -frontN0, camPos, cellSize0 * 0.5, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0.005,
                    dropStale, atmoEnabled, rng, dBack);
                float3 directBack0 = float3(0.0);
                if (CacheDirectLight)
                    directBack0 = ClampRadiance(EvalDirect(MakeRtCellSurface(pos0, -frontN0, tree0), frontN0));
                DepositVertex(pos0, -frontN0, camPos, LBack, dBack, directBack0, CacheDirectLight, flags0, false);
            }
        }
    }

    // 2. Depth-divergent non-TLAS surfaces in front of TLAS geometry (GpuGrass, shrubs, wind-swayed stems).
    if (hasDepth && depthDist <= RT_CACHE_FADE_END + 4.0 && (!tlasHit || depthDist < tlasT - 0.12))
    {
        float3 depthN = EstimateDepthNormal(px, depthPos, rayDir);
        float cellSizeG = RtCacheCellSize(RtCacheComputeLod(depthDist));
        float3 dGrass;
        float3 LGrass = TraceTerminalBounce(
            depthPos + depthN * 0.04, depthN, camPos, cellSizeG * 0.5,
            RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0.005, dropStale, atmoEnabled, rng, dGrass);
        float3 directGrass = float3(0.0);
        if (CacheDirectLight)
            directGrass = ClampRadiance(EvalDirect(MakeRtCellSurface(depthPos, depthN, false), -depthN));
        DepositVertex(depthPos, depthN, camPos, LGrass, dGrass, directGrass, CacheDirectLight, 0u, false, true);

        // Also populate upward normal cell for foreground grass so upward-tilted blades never miss.
        if (depthN.y < 0.7071)
        {
            float3 upN = float3(0.0, 1.0, 0.0);
            float3 dUp;
            float3 LUp = TraceTerminalBounce(
                depthPos + upN * 0.04, upN, camPos, cellSizeG * 0.5,
                RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0.005, dropStale, atmoEnabled, rng, dUp);
            DepositVertex(depthPos, upN, camPos, LUp, dUp, directGrass, CacheDirectLight, 0u, false, true);
        }
    }
}
