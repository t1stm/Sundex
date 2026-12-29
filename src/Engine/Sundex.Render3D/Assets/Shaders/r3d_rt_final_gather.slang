// Phase 6 RTGI Pass 1: Per-pixel (half-res or full-res) cosine-weighted final gather (Compute RayQuery).
// Reconstructs world position from resolved depth (_hHiZDepth) and world normal from resolved depth-prepass
// NormalRoughness target, traces cosine-weighted hemisphere rays per trace pixel, evaluates direct hit
// radiance + thin-leaf transmission + recursive multi-bounce from the Phase 5 world-space radiance cache,
// and outputs raw indirect irradiance (E/Pi) in .rgb and hit distance (hitT) in .a.
import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;
import r3d_rt_cache_common;
import r3d_rt_gather_common;
import r3d_rt_light_changes;
import r3d_rt_restir_common;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] StructuredBuffer<RtLightShade> LightShades;
[[vk::binding(5, 0)]] Sampler2D SkyLut;
[[vk::binding(6, 0)]] Sampler2D DepthTex;
[[vk::binding(7, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] RWTexture2D<float4> OutRawGather;
[[vk::binding(10, 0)]] Sampler2DArrayShadow ShadowMap;
[[vk::binding(11, 0)]] StructuredBuffer<uint> LightGrid;
[[vk::binding(12, 0)]] ConstantBuffer<RtLightChanges> Changes;

// Whether the pixels keep what they found and share it (r3d_rt_restir_gi), with one ray each. Only then are 13 to 16 read.
[SpecializationConstant] const bool KeepSamples = false;

struct RtRestirInfo
{
    float4x4 PrevViewProj;
    float4x4 PrevInvViewProj;
    float4 PrevCameraPos;
    uint  PrevFrameIndex;
    uint  HistoryValid;
    float MaxCount;     // how many samples what was found before may count for
    float DeltaTime;
};
[[vk::binding(13, 0)]] ConstantBuffer<RtRestirInfo> Restir;
[[vk::binding(14, 0)]] StructuredBuffer<RtGiReservoir> PrevReservoirs;
[[vk::binding(15, 0)]] RWStructuredBuffer<RtGiReservoir> OutReservoirs;
[[vk::binding(16, 0)]] Texture2D<uint2> PrevDepthNormalTex; // the denoiser's

// SHaRC Phase 2 path-driven deposit buffers (CellData stays strictly read-only via Frame.RtCacheCellAddr).
[SpecializationConstant] const bool SharcDeposit = false;
[[vk::binding(17, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(18, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(19, 0)]] RWStructuredBuffer<uint2> CellCoords;
[[vk::binding(20, 0)]] RWStructuredBuffer<uint> CellLastUsed;
[[vk::binding(21, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumBounce;
[[vk::binding(22, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumDirect;
[[vk::binding(23, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGuides;
[[vk::binding(24, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGradients;

// The sun's shadows at ray hits: from the shadow map, or traced.
[SpecializationConstant] const bool UseShadowMap = false;

// As in r3d_rt_cache_sparse_update. The denoiser limits what a single ray does to the picture.
static const float MaxRayRadiance = 64.0;
static const float MaxGlow = 10.0;

// Whether direct light at ray hits comes from the radiance cache where it has any, instead of from shadow rays.
[SpecializationConstant] const bool CacheDirectLight = false;

struct RtFinalGatherPush
{
    float4x4 InvViewProj;
    uint     FullWidth;
    uint     FullHeight;
    uint     TraceWidth;
    uint     TraceHeight;
    uint     FrameIndex;
    uint     RecordCount;
    uint     AtmosphereEnabled;
    uint     HalfRes;
    float    RayTMax;
    uint     RayCount;
    uint     SharcFlags; // bit 0: Guides, bit 1: Gradients, bit 2: DiscreteToggle, bit 3: TightStride, bit 4: DropStale
    float    DeltaTime;
};
[[vk::push_constant]] ConstantBuffer<RtFinalGatherPush> Push;

float3 ClampGatherRadiance(float3 rad)
{
    if (any(isnan(rad)) || any(isinf(rad)))
        return float3(0.0);
    rad = max(rad, float3(0.0));
    float luma = RtLuminance(rad);
    return luma > MaxRayRadiance ? rad * (MaxRayRadiance * rcp(luma)) : rad;
}

float GatherRand01(inout uint state)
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

bool LookupCacheDirectBda(uint slot, out float3 radiance)
{
    float4 data = slot < RT_CACHE_TABLE_SIZE ? ((float4*)Frame.RtCacheCellAddr)[slot + RT_CACHE_DIRECT] : float4(0.0);
    radiance = data.xyz;
    return data.w >= RT_CACHE_DIRECT_MIN_SAMPLES;
}

bool LookupCacheBounceBda(float3 worldPos, float3 normal, float3 camPos, out float3 radiance, out uint slot)
{
    float sampleCount;
    return RtCacheLookupBda(Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
        worldPos, normal, camPos, radiance, sampleCount, slot);
}

// Traces one cosine-weighted secondary bounce from v1 -> v2 (only on 1-in-16 update pixels) so off-screen walls
// and multi-bounce corners keep receiving fresh bounce deposits without needing RT_CacheSparseUpdate.
float3 TraceTerminalBounce(
    float3 origin,
    float3 normal,
    float3 camPos,
    float coneStart,
    bool dropStale,
    inout uint rng,
    out float3 outDir)
{
    outDir = SampleCosineHemisphere(normal, GatherRand01(rng), GatherRand01(rng));
    RtClosestHit hitInfo;
    if (Push.RecordCount == 0u || !TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, outDir, 0.001, Push.RayTMax > 0.0 ? Push.RayTMax : 180.0,
            RT_MASK_ALL, hitInfo, RAY_FLAG_NONE, true))
    {
        return ClampGatherRadiance(EvaluateRtSkyMiss(outDir, Frame, SkyLut, Push.AtmosphereEnabled != 0u, false));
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
    bool found = LookupCacheBounceBda(hit.WorldPos, N, camPos, cacheFront, hitSlot);
    bool cached = !stale && CacheDirectLight && hit.Metallic <= 0.25
        && !RtLightChangeNear(Changes, hit.WorldPos, 0.5) && LookupCacheDirectBda(hitSlot, directFront);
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
        bool foundBack = LookupCacheBounceBda(hit.WorldPos, -N, camPos, cacheBack, backSlot);
        if (cached)
        {
            cached = LookupCacheDirectBda(backSlot, directBack);
            if (cached) direct += directBack * hit.TransmissionAlbedo;
        }
        if (foundBack && !stale)
            bounce += cacheBack * (hit.TransmissionAlbedo * 0.72);
    }

    if (!cached)
    {
        direct = EvaluateDirectHitRadianceWithShadowMap<1>(
            hit, outDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
            Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
    }

    return ClampGatherRadiance(direct + bounce);
}

// The light that one ray brings back, and how far it got.
// When SharcDeposit && doDeposit, traces a 2nd bounce from hit 1 and back-propagates into v1 and v0.
float3 TraceGatherRay(
    float3 primaryPos, float3 primaryN, bool primaryFoliage, bool doDeposit, inout uint sharcRng,
    float3 origin, float3 rayDir, float rayTMax, float3 camPos, float viewDist, out float hitT, out float3 hitNormal)
{
    float3 rayRad = float3(0.0);
    hitT = rayTMax;
    hitNormal = -rayDir;

    bool deposit = SharcDeposit && doDeposit;
    bool dropStale = (Push.SharcFlags & 16u) != 0u && Changes.Count.x > 0u;
    bool doGuides = (Push.SharcFlags & 1u) != 0u;
    bool doGradients = (Push.SharcFlags & 2u) != 0u;
    bool forceCoarse = (Push.SharcFlags & 4u) != 0u;

    RtClosestHit hitInfo;
    if (Push.RecordCount > 0u && TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, rayDir, 0.005, rayTMax, RT_MASK_ALL, hitInfo,
            RAY_FLAG_CULL_BACK_FACING_TRIANGLES, true))
    {
        hitT = hitInfo.T;
        RtGeometryRecord rec = RtRecords[hitInfo.RecordIndex];
        float pixelAngle = (Push.HalfRes != 0u ? 4.0 : 2.0) / max(Frame.ScreenProj.y * Frame.ScreenProj.w, 1.0);
        float coneWidth = pixelAngle * (viewDist + hitInfo.T) + 0.25 * hitInfo.T;
        RtHitSurface hit = FetchHitSurface(rec, hitInfo, Materials, coneWidth);
        hit.Emissive = min(hit.Emissive, float3(MaxGlow));

        float3 V = -rayDir;
        float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
        float3 hitN = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;
        hitNormal = geoN;

        float3 diffuseAlbedo = hit.Albedo * (1.0 - hit.Metallic);
        bool thin = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);
        bool stale = dropStale && RtLightChangeFrames(Changes, hit.WorldPos, 8.0, max(Push.DeltaTime, 1e-4)) <= 1.05;

        if (deposit)
        {
            float3 directIrrad1 = float3(0.0);
            bool hasDirect1 = false;
            float3 direct1;
            if (CacheDirectLight && !thin && hit.Metallic <= 0.25)
            {
                directIrrad1 = ClampGatherRadiance(EvaluateDirectHitRadianceWithShadowMap<1>(
                    MakeRtCellSurface(hit.WorldPos, hitN, RtIsTree(hit.Kind)), -hitN,
                    Frame, SceneTlas, RtRecords, Push.RecordCount,
                    Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap));
                direct1 = hit.Emissive + directIrrad1 * diffuseAlbedo;
                hasDirect1 = true;
            }
            else
            {
                direct1 = EvaluateDirectHitRadianceWithShadowMap<1>(
                    hit, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
                    Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
            }

            float3 d1;
            float3 L2 = TraceTerminalBounce(hit.WorldPos + geoN * 0.02, hitN, camPos, coneWidth, dropStale, sharcRng, d1);
            SharcDepositVertex(
                HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
                AccumBounce, AccumDirect, AccumGuides, AccumGradients,
                hit.WorldPos, hitN, camPos, Push.FrameIndex,
                L2, true, d1, directIrrad1, hasDirect1,
                SHARC_CELL_FLAG_TLAS, doGuides, doGradients, CacheDirectLight, forceCoarse, false);

            float3 dampAlbedo = hit.Kind == RT_KIND_TREE_LEAF ? diffuseAlbedo * 0.85 : diffuseAlbedo;
            float3 bounce1 = L2 * dampAlbedo;
            if (thin)
            {
                float3 cacheBack;
                uint backSlot;
                if (!stale && LookupCacheBounceBda(hit.WorldPos, -hitN, camPos, cacheBack, backSlot))
                    bounce1 += cacheBack * (hit.TransmissionAlbedo * 0.72);
            }
            rayRad = ClampGatherRadiance(direct1 + bounce1);
        }
        else
        {
            // Multi-bounce termination into the world-space radiance cache (stored in E/Pi units).
            float3 bounce = float3(0.0);
            float3 cacheFront, directFront;
            uint slot;
            if (LookupCacheBounceBda(hit.WorldPos, hitN, camPos, cacheFront, slot) && !stale)
                bounce += cacheFront * diffuseAlbedo;
            bool cached = !stale && CacheDirectLight && !RtLightChangeNear(Changes, hit.WorldPos, 0.5)
                && LookupCacheDirectBda(slot, directFront);
            float3 direct = cached ? hit.Emissive + directFront * diffuseAlbedo : float3(0.0);

            if (thin)
            {
                float3 cacheBack, directBack;
                if (LookupCacheBounceBda(hit.WorldPos, -hitN, camPos, cacheBack, slot) && !stale)
                    bounce += cacheBack * hit.TransmissionAlbedo;
                if (cached)
                {
                    cached = LookupCacheDirectBda(slot, directBack);
                    if (cached) direct += directBack * hit.TransmissionAlbedo;
                }
            }

            if (!cached)
            {
                direct = EvaluateDirectHitRadianceWithShadowMap<1>(
                    hit, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
                    Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
            }

            rayRad = ClampGatherRadiance(direct + bounce);
        }
    }
    else
    {
        rayRad = ClampGatherRadiance(EvaluateRtSkyMiss(rayDir, Frame, SkyLut, Push.AtmosphereEnabled != 0u, false));
    }

    if (deposit)
    {
        float3 directIrrad0 = float3(0.0);
        if (CacheDirectLight && Push.RecordCount > 0u)
        {
            directIrrad0 = ClampGatherRadiance(EvaluateDirectHitRadianceWithShadowMap<1>(
                MakeRtCellSurface(primaryPos, primaryN, primaryFoliage), -primaryN,
                Frame, SceneTlas, RtRecords, Push.RecordCount,
                Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap));
        }
        SharcDepositVertex(
            HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
            AccumBounce, AccumDirect, AccumGuides, AccumGradients,
            primaryPos, primaryN, camPos, Push.FrameIndex,
            rayRad, true, rayDir, directIrrad0, CacheDirectLight,
            !primaryFoliage ? SHARC_CELL_FLAG_TLAS : 0u, doGuides, doGradients, CacheDirectLight,
            forceCoarse, primaryFoliage);
    }

    return rayRad;
}

// Picks between the sample that a ray just found from origin and what this place, p, kept from the last frames. What it
// returns is visible from origin.
RtGiSample WithHistory(uint2 px, float3 p, float3 origin, float3 n, bool foliage, float viewDist, RtGiSample found)
{
    float3 oldOrigin = origin, oldNormal = n;
    float count = 0.0;
    bool old = false;
    RtGiPick pick;
    pick.Sample = found;
    pick.Sum = Target(origin, n, found) * found.Weight;
    uint random = RandomSeed(px, Push.FrameIndex * 2u);
    float4 clip = mul(float4(p, 1.0), Restir.PrevViewProj);
    float2 uv = float2(clip.x, -clip.y) / max(clip.w, 1e-5) * 0.5 + 0.5;
    uint2 fullSize = uint2(Push.FullWidth, Push.FullHeight);
    float2 prevPx = uv * float2(fullSize) - 0.5;
    if (Push.HalfRes != 0u)
    {
        // The nearest pixel that the last frame traced. Of two that are as near, the one of the same 2x2 block: else what a
        // still picture kept would move across it.
        float2 offset = float2(RtGatherOffset(Restir.PrevFrameIndex));
        prevPx = (prevPx - offset) * 0.5 + 0.02 * (offset - float2(RtGatherOffset(Push.FrameIndex)));
    }
    int2 q = int2(floor(prevPx + 0.5));
    if (Restir.HistoryValid != 0u && clip.w > 1e-5 && all(q >= 0) && all(q < int2(Push.TraceWidth, Push.TraceHeight)))
    {
        uint2 dn = PrevDepthNormalTex.Load(int3(q, 0));
        float prevDepth = asfloat(dn.y);
        if (prevDepth > 1e-6)
        {
            float3 prevN = UnpackRtNormal(dn.x);
            float3 before = RtGatherWorldPos(RtGatherFullPixel(q, Restir.PrevFrameIndex, Push.HalfRes != 0u, fullSize), prevDepth,
                fullSize, Restir.PrevInvViewProj);
            float3 moved = before - p;
            if (dot(prevN, n) > 0.9 && abs(dot(moved, n)) < max(0.08, 0.02 * viewDist)
                && length(moved) < max(0.45, 0.08 * viewDist))
            {
                RtGiReservoir stored = PrevReservoirs[uint(q.y) * Push.TraceWidth + uint(q.x)];
                RtGiSample s = UnpackReservoir(stored);
                float changeCap = RtLightChangeFrames(Changes, p, 8.0, Restir.DeltaTime);
                count = changeCap <= 1.05 ? 0.0 : min(s.Count, min(foliage ? 4.0 : Restir.MaxCount, changeCap - 1.0));
                // Exactly where that ray started. With a mere guess, light that is centimeters away grows from frame to frame.
                oldOrigin = RtGatherOrigin(before, prevN, Restir.PrevCameraPos.xyz, stored.Foliage != 0u);
                oldNormal = prevN;
                if (count > 0.0)
                    old = pick.Add(s, Target(origin, n, s) * s.Weight * ReuseJacobian(oldOrigin, origin, s) * count, count, Random01(random));
            }
        }
    }
    RtGiSample kept = pick.Sample;
    float target = Target(origin, n, kept);
    float now = Density(origin, n, kept);
    float before = Density(oldOrigin, oldNormal, kept);
    float all = now + before * count;
    kept.Weight = target > 0.0 && all > 0.0
        ? min(pick.Sum * (old ? before : now) / all, MaxRayRadiance * RtPi) / max(target, 1e-12)
        : 0.0;
    // A sample that something now hides would otherwise stay, win again and darken the neighbours for some frames.
    float3 toKept = kept.Position - origin;
    float dist = length(toKept);
    if (old && kept.Weight > 0.0 && dist > 0.02)
        kept.Weight *= TraceRtVisibility(SceneTlas, RtRecords, Push.RecordCount, Materials, origin, toKept / dist, 0.005,
            dist * 0.99 - 0.01, RT_MASK_ALL, RAY_FLAG_CULL_BACK_FACING_TRIANGLES);
    return kept;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.TraceWidth || tid.y >= Push.TraceHeight) return;
    uint slot = tid.y * Push.TraceWidth + tid.x;
    if (KeepSamples) OutReservoirs[slot] = {};

    uint2 fullSize = uint2(Push.FullWidth, Push.FullHeight);
    int2 fullPx = RtGatherFullPixel(int2(tid.xy), Push.FrameIndex, Push.HalfRes != 0u, fullSize);

    float depth = DepthTex.Load(int3(fullPx, 0)).r;
    if (depth <= 1e-6)
    {
        OutRawGather[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float4 nr = NormalRoughnessTex.Load(int3(fullPx, 0));
    float nrLenSq = dot(nr.rgb, nr.rgb);
    if (nrLenSq < 1e-4)
    {
        OutRawGather[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float3 N = nr.rgb * rsqrt(nrLenSq);
    bool isFoliage = nr.a > 1.1;

    float3 worldPos = RtGatherWorldPos(fullPx, depth, fullSize, Push.InvViewProj);
    float3 camPos = Frame.CameraPosNear.xyz;
    float viewDist = length(worldPos - camPos);

    float rayTMax = Push.RayTMax > 0.0 ? Push.RayTMax : 180.0;

    // Half-res already traces 1/4 of full-res pixels: 2x2 trace stride = 1/16 full-res, 1x1 trace stride = 1/4 full-res.
    uint strideMode = (Push.HalfRes != 0u ? 1u : 0u) + ((Push.SharcFlags & 8u) != 0u ? 1u : 0u);
    bool isUpdatePixel = SharcDeposit && SharcIsUpdatePixel(tid.xy, Push.FrameIndex, strideMode);
    uint sharcRng = RtCacheHashMix(tid.x ^ RtCacheHashMix(tid.y ^ RtCacheHashMix(Push.FrameIndex * 7919u + 1u)));
    float3 origin = RtGatherOrigin(worldPos, N, camPos, isFoliage);

    // Hybrid distance gate: beyond the final-gather fade + 3 m guard band, skip final-gather shading
    // (OpaqueForward seamlessly uses the world-space cache out to 95-125 m). Update pixels still trace
    // 1 ray out to RT_CACHE_FADE_END to keep distant LOD 3..5 voxels populated.
    if (viewDist > Frame.RtFgFadeEnd + 3.0)
    {
        OutRawGather[tid.xy] = float4(0.0, 0.0, 0.0, rayTMax);
        if (isUpdatePixel && viewDist <= RT_CACHE_FADE_END + 4.0)
        {
            float2 xi = RtGatherNoise(tid.xy, Push.FrameIndex);
            float3 farDir = SampleCosineHemisphere(N, xi.x, xi.y);
            float farT;
            float3 farHitN;
            TraceGatherRay(worldPos, N, isFoliage, true, sharcRng, origin, farDir, rayTMax, camPos, viewDist, farT, farHitN);
        }
        return;
    }

    // In a dark room few rays find the window, so more of them share the pixel there.
    uint rayCount = KeepSamples ? 1u : max(Push.RayCount, 1u);
    float3 sumRad = float3(0.0);
    float sumT = 0.0;
    float3 rayDir = N;
    float3 hitNormal = -N;
    for (uint ray = 0u; ray < rayCount; ray++)
    {
        float2 xi = RtGatherNoise(tid.xy, Push.FrameIndex * rayCount + ray);
        float hitT;
        rayDir = SampleCosineHemisphere(N, xi.x, xi.y);
        sumRad += TraceGatherRay(worldPos, N, isFoliage, isUpdatePixel && ray == 0u, sharcRng,
            origin, rayDir, rayTMax, camPos, viewDist, hitT, hitNormal);
        sumT += hitT;
    }
    OutRawGather[tid.xy] = float4(sumRad, sumT) / float(rayCount);
    if (KeepSamples)
    {
        RtGiSample found;
        found.Position = origin + rayDir * sumT;
        found.Normal = hitNormal;
        found.Radiance = sumRad;
        found.Weight = RtPi / max(Cosine(origin, N, found), 1e-3); // one over the chance of this direction
        found.Count = 1.0;
        OutReservoirs[slot] = PackReservoir(WithHistory(tid.xy, worldPos, origin, N, isFoliage, viewDist, found), isFoliage);
    }
}
