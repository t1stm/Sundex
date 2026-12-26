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
[[vk::binding(16, 0)]] Sampler2D PrevDepthNormalTex; // the denoiser's

// The sun's shadows at ray hits: from the shadow map, or traced.
[SpecializationConstant] const bool UseShadowMap = false;

// As in r3d_rt_cache_update. The denoiser limits what a single ray does to the picture.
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
    uint     Pad1;
    uint     Pad2;
};
[[vk::push_constant]] ConstantBuffer<RtFinalGatherPush> Push;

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
    slot = 0xFFFFFFFFu;
    if (Frame.RtCacheKeyLoAddr == 0ull || Frame.RtCacheKeyHiAddr == 0ull || Frame.RtCacheCellAddr == 0ull)
    {
        radiance = float3(0.0);
        return false;
    }

    float dist = length(worldPos - camPos);
    if (dist > RT_CACHE_FADE_END + 8.0)
    {
        radiance = float3(0.0);
        return false;
    }

    uint lod = RtCacheComputeLod(dist);
    if (RtCacheProbeBda(Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod, radiance, slot))
        return true;

    if (lod < RT_CACHE_MAX_LOD &&
        RtCacheProbeBda(Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod + 1u, radiance, slot))
        return true;

    if (lod > 0u &&
        RtCacheProbeBda(Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod - 1u, radiance, slot))
        return true;

    radiance = float3(0.0);
    return false;
}

// The light that one ray brings back, and how far it got.
float3 TraceGatherRay(float3 origin, float3 rayDir, float rayTMax, float3 camPos, out float hitT, out float3 hitNormal)
{
    float3 rayRad = float3(0.0);
    hitT = rayTMax;
    hitNormal = -rayDir;

    RtClosestHit hitInfo;
    if (Push.RecordCount > 0u && TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, rayDir, 0.005, rayTMax, RT_MASK_ALL, hitInfo,
            RAY_FLAG_CULL_BACK_FACING_TRIANGLES, true))
    {
        hitT = hitInfo.T;
        RtGeometryRecord rec = RtRecords[hitInfo.RecordIndex];
        RtHitSurface hit = FetchHitSurface(rec, hitInfo, Materials);
        hit.Emissive = min(hit.Emissive, float3(MaxGlow));

        float3 V = -rayDir;
        float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
        float3 hitN = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;
        hitNormal = geoN;

        // Multi-bounce termination into the Phase 5 world-space radiance cache (stored in E/Pi units).
        float3 bounce = float3(0.0);
        float3 diffuseAlbedo = hit.Albedo * (1.0 - hit.Metallic);
        float3 cacheFront, directFront;
        uint slot;
        if (LookupCacheBounceBda(hit.WorldPos, hitN, camPos, cacheFront, slot))
            bounce += cacheFront * diffuseAlbedo;
        bool cached = CacheDirectLight && !RtLightChangeNear(Changes, hit.WorldPos, 0.5)
            && LookupCacheDirectBda(slot, directFront);
        float3 direct = cached ? hit.Emissive + directFront * diffuseAlbedo : float3(0.0);

        if ((hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0))
        {
            float3 cacheBack, directBack;
            if (LookupCacheBounceBda(hit.WorldPos, -hitN, camPos, cacheBack, slot))
                bounce += cacheBack * hit.TransmissionAlbedo;
            cached = cached && LookupCacheDirectBda(slot, directBack);
            if (cached) direct += directBack * hit.TransmissionAlbedo;
        }

        if (!cached)
        {
            direct = EvaluateDirectHitRadianceWithShadowMap<1>(
                hit, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
                Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
        }

        rayRad = direct + bounce;
    }
    else
    {
        rayRad = EvaluateRtSkyMiss(rayDir, Frame, SkyLut, Push.AtmosphereEnabled != 0u, false);
    }

    if (any(isnan(rayRad)) || any(isinf(rayRad)))
        return float3(0.0);
    float luma = RtLuminance(rayRad);
    return max(rayRad, float3(0.0)) * (luma > MaxRayRadiance ? MaxRayRadiance / luma : 1.0);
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
        float4 dn = PrevDepthNormalTex.Load(int3(q, 0));
        float3 before = RtGatherWorldPos(RtGatherFullPixel(q, Restir.PrevFrameIndex, Push.HalfRes != 0u, fullSize), dn.w,
            fullSize, Restir.PrevInvViewProj);
        float3 moved = before - p;
        if (dn.w > 1e-6 && dot(dn.xyz, n) > 0.9 && abs(dot(moved, n)) < max(0.08, 0.02 * viewDist)
            && length(moved) < max(0.45, 0.08 * viewDist))
        {
            RtGiReservoir stored = PrevReservoirs[uint(q.y) * Push.TraceWidth + uint(q.x)];
            RtGiSample s = UnpackReservoir(stored);
            float changeCap = RtLightChangeFrames(Changes, p, 8.0, Restir.DeltaTime);
            count = changeCap <= 1.05 ? 0.0 : min(s.Count, min(foliage ? 4.0 : Restir.MaxCount, changeCap - 1.0));
            // Exactly where that ray started. With a mere guess, light that is centimeters away grows from frame to frame.
            oldOrigin = RtGatherOrigin(before, dn.xyz, Restir.PrevCameraPos.xyz, stored.Foliage != 0u);
            oldNormal = dn.xyz;
            if (count > 0.0)
                old = pick.Add(s, Target(origin, n, s) * s.Weight * ReuseJacobian(oldOrigin, origin, s) * count, count, Random01(random));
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

    // Hybrid distance gate: beyond the final-gather fade + 3 m guard band, skip tracing cleanly
    // (OpaqueForward seamlessly uses the Phase 5 world-space cache out to 95-125 m).
    if (viewDist > Frame.RtFgFadeEnd + 3.0)
    {
        OutRawGather[tid.xy] = float4(0.0, 0.0, 0.0, rayTMax);
        return;
    }

    float3 origin = RtGatherOrigin(worldPos, N, camPos, isFoliage);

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
        sumRad += TraceGatherRay(origin, rayDir, rayTMax, camPos, hitT, hitNormal);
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
