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

// The sun's shadows at ray hits: from the shadow map, or traced.
[SpecializationConstant] const bool UseShadowMap = false;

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

// Combines Interleaved Gradient Noise (blue-noise-like spatial error) with an R2 sequence over time
// for rapid temporal convergence with minimal spatial low-frequency clumping.
float2 SamplePixelR2(uint2 px, uint frameIndex)
{
    float ign0 = frac(52.9829189 * frac(dot(float2(px), float2(0.06711056, 0.00583715))));
    float ign1 = frac(52.9829189 * frac(dot(float2(px) + float2(5.588238, 17.1319), float2(0.06711056, 0.00583715))));
    float n = float(frameIndex & 255u);
    return frac(float2(ign0, ign1) + float2(0.7548776662 * n, 0.5698402910 * n));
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
float3 TraceGatherRay(float3 origin, float3 rayDir, float rayTMax, float3 camPos, out float hitT)
{
    float3 rayRad = float3(0.0);
    hitT = rayTMax;

    RtClosestHit hitInfo;
    if (Push.RecordCount > 0u && TraceRtClosestHit(
            SceneTlas, RtRecords, Push.RecordCount, Materials,
            origin, rayDir, 0.005, rayTMax, RT_MASK_ALL, hitInfo,
            RAY_FLAG_CULL_BACK_FACING_TRIANGLES))
    {
        hitT = hitInfo.T;
        RtGeometryRecord rec = RtRecords[hitInfo.RecordIndex];
        RtHitSurface hit = FetchHitSurface(rec, hitInfo, Materials);

        float3 V = -rayDir;
        float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
        float3 hitN = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;

        // Multi-bounce termination into the Phase 5 world-space radiance cache (stored in E/Pi units).
        float3 bounce = float3(0.0);
        float3 diffuseAlbedo = hit.Albedo * (1.0 - hit.Metallic);
        float3 cacheFront, directFront;
        uint slot;
        if (LookupCacheBounceBda(hit.WorldPos, hitN, camPos, cacheFront, slot))
            bounce += cacheFront * diffuseAlbedo;
        bool cached = CacheDirectLight && LookupCacheDirectBda(slot, directFront);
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
            direct = EvaluateDirectHitRadianceWithShadowMap(
                hit, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
                Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
        }
        direct = min(direct, float3(10.0));

        rayRad = direct + bounce;
    }
    else
    {
        rayRad = EvaluateRtSkyMiss(rayDir, Frame, SkyLut, Push.AtmosphereEnabled != 0u, false);
    }

    if (any(isnan(rayRad)) || any(isinf(rayRad)))
        return float3(0.0);
    return min(max(rayRad, float3(0.0)), float3(16.0));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.TraceWidth || tid.y >= Push.TraceHeight) return;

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

    // Wind-animated foliage uses a slightly larger normal offset so swayed cards don't self-hit rest-pose BLASes.
    float bias = isFoliage
        ? lerp(0.055, 0.13, saturate(viewDist / 40.0))
        : lerp(0.02, 0.08, saturate(viewDist / 40.0));
    // Also towards the camera: in a corner the depth of one sample, taken for the whole pixel, can lie just behind the other
    // wall. A ray from there would leave through that wall's back faces and bring daylight into a closed room.
    float3 origin = worldPos + (N - (worldPos - camPos) / max(viewDist, 1e-3)) * bias;

    // In a dark room few rays find the window, so more of them share the pixel there.
    uint rayCount = max(Push.RayCount, 1u);
    float3 sumRad = float3(0.0);
    float sumT = 0.0;
    for (uint ray = 0u; ray < rayCount; ray++)
    {
        float2 xi = SamplePixelR2(tid.xy, Push.FrameIndex * rayCount + ray);
        float hitT;
        sumRad += TraceGatherRay(origin, SampleCosineHemisphere(N, xi.x, xi.y), rayTMax, camPos, hitT);
        sumT += hitT;
    }
    OutRawGather[tid.xy] = float4(sumRad, sumT) / float(rayCount);
}
