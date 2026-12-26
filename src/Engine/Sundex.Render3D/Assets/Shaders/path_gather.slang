// The indirect light of RtGiQuality.PathTraced: per pixel one or more multi-bounce paths (diffuse, metallic VNDF GGX,
// thin-leaf transmission, thin-dielectric window glass) guided by per-cell vMF lobes and terminated into the radiance cache.
// With KeepSamples enabled (ReSTIR PT), records each path's reconnection vertex, performs exact 2-sample pairwise MIS temporal
// reconnection reuse, and hands temporal reservoirs to r3d_rt_pt_restir.slang for spatial pairwise MIS resampling.
import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;
import r3d_rt_cache_common;
import r3d_rt_gather_common;
import r3d_rt_light_changes;
import r3d_rt_guide;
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
[[vk::binding(9, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutLight;
[[vk::binding(10, 0)]] Sampler2DArrayShadow ShadowMap;
[[vk::binding(11, 0)]] StructuredBuffer<uint> LightGrid;
[[vk::binding(12, 0)]] ConstantBuffer<RtLightChanges> Changes;
[[vk::binding(13, 0)]] StructuredBuffer<float4> CellGuides; // by slot of the cache, another buffer without Push.GuideChance

// ReSTIR PT temporal reservoir inputs/outputs (only read/written when KeepSamples is true).
[SpecializationConstant] const bool KeepSamples = false;

struct PtRestirInfo
{
    float4x4 PrevViewProj;
    float4x4 PrevInvViewProj;
    float4 PrevCameraPos;
    uint PrevFrameIndex;
    uint HistoryValid;
    float MaxCount;
    float DeltaTime;
};
[[vk::binding(14, 0)]] ConstantBuffer<PtRestirInfo> Restir;
[[vk::binding(15, 0)]] StructuredBuffer<RtGiReservoir> PrevReservoirs;
[[vk::binding(16, 0)]] RWStructuredBuffer<RtGiReservoir> OutReservoirs;
[[vk::binding(17, 0)]] Sampler2D PrevDepthNormalTex;

// As in r3d_rt_final_gather.
[SpecializationConstant] const bool UseShadowMap = false;
[SpecializationConstant] const bool CacheDirectLight = false;
static const float MaxRayRadiance = 64.0;
static const float SecondaryMaxRadiance = 6.0; // tames rare 2nd-bounce flashlight/sun spikes without biasing diffuse rooms
static const float MaxGlow = 10.0;
static const uint FlagFoliage = 1u;
static const uint FlagReusable = 2u;

struct PathPush
{
    float4x4 InvViewProj;
    uint2 Size;
    uint  FrameIndex;
    uint  RecordCount;
    uint  AtmosphereEnabled;
    float RayTMax;
    uint  PathCount;    // per pixel
    uint  MaxHits;      // where a path ends at the latest
    uint  CacheFrom;    // the first hit at which the cache may end it; above MaxHits, it never does
    float CacheSamples; // how many samples make a cell settled
    float Blend;        // how much of the picture this frame replaces: below 1 it averages frames, for a still camera
    float GuideChance;  // how many of the rays prefer the directions that the cache's cells got their light from
};
[[vk::push_constant]] ConstantBuffer<PathPush> Push;

float PathRand01(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return float(((word >> 22u) ^ word) >> 8u) * (1.0 / 16777216.0);
}

RtGuide CellGuide(uint slot, float samples)
{
    return MakeRtGuide(Push.GuideChance > 0.0 && slot < RT_CACHE_TABLE_SIZE ? CellGuides[slot] : float4(0.0), samples,
        Push.GuideChance);
}

bool CachedBounce(float3 p, float3 n, float3 camPos, out float3 light, out float samples, out uint slot)
{
    return RtCacheLookupBda(Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr, p, n, camPos,
        light, samples, slot);
}

bool CachedDirect(uint slot, out float3 light)
{
    float4 data = slot < RT_CACHE_TABLE_SIZE ? ((float4*)Frame.RtCacheCellAddr)[slot + RT_CACHE_DIRECT] : float4(0.0);
    light = data.xyz;
    return data.w >= RT_CACHE_DIRECT_MIN_SAMPLES;
}

// Traces one multi-bounce path, returning outgoing radiance along the initial ray, its first hit distance, and the
// reconnection vertex (hit 1 if diffuse/rough and >= 0.15 m away, or sky miss).
float3 TracePath(float3 origin, float3 rayDir, float3 camPos, inout uint random,
    out float firstT, out float3 rcPos, out float3 rcNormal, out bool rcReusable)
{
    float3 light = float3(0.0);
    float3 through = float3(1.0); // what the surfaces so far leave of the light
    firstT = Push.RayTMax;
    rcPos = origin + rayDir * Push.RayTMax;
    rcNormal = -rayDir;
    rcReusable = true; // sky misses are reusable across planar neighbors
    bool recordedFirst = false;
    bool hitGlassBeforeFirst = false;
    uint glassPasses = 0u;

    [loop]
    for (uint hitIndex = 1u; hitIndex <= Push.MaxHits; hitIndex++)
    {
        RtClosestHit found;
        // On secondary bounces hit.WorldPos is an exact RT hit pushed 2 cm inward; keeping back faces prevents corner rays
        // that start within tMin of an adjacent slab from escaping a closed room into daylight.
        uint rayFlags = hitIndex == 1u ? RAY_FLAG_CULL_BACK_FACING_TRIANGLES : RAY_FLAG_NONE;
        float tMin = hitIndex == 1u ? 0.005 : 0.001;
        if (Push.RecordCount == 0u || !TraceRtClosestHit(
                SceneTlas, RtRecords, Push.RecordCount, Materials,
                origin, rayDir, tMin, Push.RayTMax, RT_MASK_ALL, found, rayFlags))
        {
            light += through * EvaluateRtSkyMiss(rayDir, Frame, SkyLut, Push.AtmosphereEnabled != 0u, false);
            if (!recordedFirst)
            {
                rcPos = origin + rayDir * Push.RayTMax;
                rcNormal = -rayDir;
                rcReusable = !hitGlassBeforeFirst;
            }
            break;
        }

        RtHitSurface hit = FetchHitSurface(RtRecords[found.RecordIndex], found, Materials);
        hit.Emissive = min(hit.Emissive, float3(MaxGlow));
        float3 geoN = dot(hit.GeoNormal, rayDir) > 0.0 ? -hit.GeoNormal : hit.GeoNormal;
        float3 hitN = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;

        // Thin-dielectric window glass: double-interface Fresnel reflects or transmits without consuming a diffuse bounce.
        if ((hit.Flags & RT_FLAG_THIN_DIELECTRIC) != 0u && glassPasses < 4u)
        {
            float3 v = -rayDir;
            float f = 0.04 + 0.96 * pow(1.0 - saturate(dot(v, hitN)), 5.0);
            float fThin = (2.0 * f) / (1.0 + f);
            if (PathRand01(random) < fThin)
            {
                rayDir = reflect(rayDir, hitN);
                origin = hit.WorldPos + geoN * 0.01;
                if (!recordedFirst) hitGlassBeforeFirst = true;
            }
            else
            {
                through *= hit.TransmissionAlbedo;
                origin = hit.WorldPos - geoN * 0.01;
            }
            glassPasses++;
            hitIndex--;
            continue;
        }

        if (!recordedFirst)
        {
            recordedFirst = true;
            firstT = found.T;
            rcPos = hit.WorldPos;
            rcNormal = geoN;
            // Reconnection at bounce 1 is invertible & view-independent when rough (> 0.2), non-metallic, and >= 0.15 m away.
            rcReusable = !hitGlassBeforeFirst && hit.Roughness > 0.2 && hit.Metallic <= 0.25 && found.T >= 0.15;
        }

        float3 diffuseAlbedo = hit.Albedo * (1.0 - hit.Metallic);
        bool thin = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);
        float3 back = thin ? hit.TransmissionAlbedo : float3(0.0);
        bool metallic = hit.Metallic > 0.25;

        float3 cachedLight, directLight;
        float samples, backSamples = 0.0;
        uint slot, backSlot = 0xFFFFFFFFu;
        bool settled = CachedBounce(hit.WorldPos, hitN, camPos, cachedLight, samples, slot);
        // Diffuse cache holds irradiance/pi; on metals this approximates multi-bounce tail on the final hit.
        float3 bounce = cachedLight * (metallic ? hit.Albedo : diffuseAlbedo);
        // Metals reflect direct light specularly (not captured by diffuse direct cache), so evaluate exact BRDF on metals.
        bool cached = CacheDirectLight && !metallic && !RtLightChangeNear(Changes, hit.WorldPos, 0.5) && CachedDirect(slot, directLight);
        float3 direct = cached ? hit.Emissive + directLight * diffuseAlbedo : float3(0.0);
        if (thin)
        {
            CachedBounce(hit.WorldPos, -hitN, camPos, cachedLight, backSamples, backSlot);
            bounce += cachedLight * back;
            cached = cached && CachedDirect(backSlot, directLight);
            if (cached) direct += directLight * back;
        }
        if (!cached)
        {
            direct = EvaluateDirectHitRadianceWithShadowMap<1>(
                hit, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
                Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap);
        }
        float3 contrib = through * min(direct, float3(hitIndex == 1u ? MaxRayRadiance : SecondaryMaxRadiance));
        if (hitIndex >= 2u)
        {
            float cLuma = RtLuminance(contrib);
            if (cLuma > SecondaryMaxRadiance) contrib *= SecondaryMaxRadiance / cLuma;
        }
        light += contrib;

        // From closer than a cell is wide, its one value for the whole cell shows: under furniture, in corners, far away.
        // Smooth metallic surfaces bounce instead of terminating into the diffuse cache early.
        settled = settled && !(metallic && hit.Roughness < 0.5) && hitIndex >= Push.CacheFrom && samples >= Push.CacheSamples
            && found.T > RtCacheCellSize(RtCacheComputeLod(length(hit.WorldPos - camPos)));
        bool last = hitIndex == Push.MaxHits;
        if (settled || last)
        {
            // The last hit takes what the cache has, settled or not.
            if (settled || Push.CacheFrom <= Push.MaxHits) light += through * bounce;
            break;
        }

        // On to the next surface: glossy VNDF bounce on metals, diffuse/transmissive bounce elsewhere.
        float3 mirrored = metallic ? RtMetalFresnel(hit, hitN, -rayDir) : float3(0.0);
        float3 front = diffuseAlbedo * (1.0 - mirrored);
        back *= 1.0 - mirrored;
        float frontLuma = RtLuminance(front);
        float backLuma = RtLuminance(back);
        float metalLuma = RtLuminance(mirrored);
        float totalLuma = metalLuma + frontLuma + backLuma;
        float metalChance = metallic && totalLuma > 1e-6 ? metalLuma / totalLuma : 0.0;
        if (metallic && PathRand01(random) < metalChance)
        {
            float3 nextDir, weight;
            if (!SampleRtMetal(hit, hitN, geoN, -rayDir, float2(PathRand01(random), PathRand01(random)), nextDir, weight)) break;
            through *= weight / metalChance;
            rayDir = nextDir;
            origin = hit.WorldPos + geoN * 0.02;
        }
        else
        {
            if (frontLuma + backLuma <= 1e-6) break;
            float frontChance = frontLuma / (frontLuma + backLuma);
            bool goFront = PathRand01(random) < frontChance;
            float side = goFront ? 1.0 : -1.0;
            float3 nextN = hitN * side;
            RtGuide guide = CellGuide(goFront ? slot : backSlot, goFront ? samples : backSamples);
            rayDir = guide.Direction(nextN, float2(PathRand01(random), PathRand01(random)));
            float up = dot(rayDir, nextN);
            if (up <= 1e-4) break;
            through *= (goFront ? front / frontChance : back / (1.0 - frontChance)) / (1.0 - metalChance) * (up / (RtPi * guide.Density(nextN, rayDir)));
            // A normal map can send it into the surface; the mirrored direction keeps its light.
            float above = dot(rayDir, geoN) * side;
            if (above < 0.0) rayDir -= geoN * (2.0 * above * side);
            origin = hit.WorldPos + geoN * (side * 0.02);
        }

        if (hitIndex >= 2u)
        {
            float keep = clamp(RtLuminance(through), 0.05, 1.0);
            if (PathRand01(random) >= keep) break;
            through /= keep;
        }
    }

    if (any(isnan(light)) || any(isinf(light))) return float3(0.0);
    float luma = RtLuminance(light);
    return max(light, float3(0.0)) * (luma > MaxRayRadiance ? MaxRayRadiance / luma : 1.0);
}

bool ReconnectionVisible(float3 origin, float3 targetPos)
{
    float3 toTarget = targetPos - origin;
    float dist = length(toTarget);
    if (dist <= 0.02) return true;
    return TraceRtVisibility(SceneTlas, RtRecords, Push.RecordCount, Materials, origin, toTarget / dist, 0.005,
        dist * 0.99 - 0.01, RT_MASK_ALL, RAY_FLAG_NONE) > 0.5;
}

// Temporal 2-sample pairwise MIS reconnection reuse for ReSTIR PT. What it returns is visible from origin.
RtGiReservoir TemporalCombine(uint2 px, float3 p, float3 origin, float3 n, bool foliage, float viewDist,
    RtGiSample found, bool foundReusable)
{
    float mc = max(found.Count, 1.0);
    float foundTarget = Target(origin, n, found);

    float4 clip = mul(float4(p, 1.0), Restir.PrevViewProj);
    float2 uv = float2(clip.x, -clip.y) / max(clip.w, 1e-5) * 0.5 + 0.5;
    int2 q = int2(floor(uv * float2(Push.Size)));

    bool hasPrev = false;
    RtGiSample prevSample = (RtGiSample)0;
    float3 prevOrigin = origin;
    float3 prevNormal = n;
    float mt = 0.0;
    bool prevReusable = false;

    if (Restir.HistoryValid != 0u && clip.w > 1e-5 && all(q >= 0) && all(q < int2(Push.Size)))
    {
        float4 dn = PrevDepthNormalTex.Load(int3(q, 0));
        float3 before = RtGatherWorldPos(q, dn.w, Push.Size, Restir.PrevInvViewProj);
        float3 moved = before - p;
        if (dn.w > 1e-6 && dot(dn.xyz, n) > 0.9 && abs(dot(moved, n)) < max(0.08, 0.02 * viewDist)
            && length(moved) < max(0.45, 0.08 * viewDist))
        {
            RtGiReservoir stored = PrevReservoirs[uint(q.y) * Push.Size.x + uint(q.x)];
            RtGiSample s = UnpackReservoir(stored);
            float changeCap = RtLightChangeFrames(Changes, p, 8.0, Restir.DeltaTime);
            // Drop temporal reservoir right at a lamp jump, then ramp smoothly so frames after the toggle accumulate immediately.
            mt = changeCap <= 1.05 ? 0.0 : min(s.Count, min(foliage ? 3.0 : Restir.MaxCount, changeCap - 1.0));
            prevReusable = (stored.Foliage & FlagReusable) != 0u;
            // Also with a sample that can't be moved here: the weights of the two have to add up to 1 whatever was found before.
            if (mt > 0.0)
            {
                prevSample = s;
                prevOrigin = RtGatherOrigin(before, dn.xyz, Restir.PrevCameraPos.xyz, (stored.Foliage & FlagFoliage) != 0u);
                prevNormal = dn.xyz;
                hasPrev = true;
            }
        }
    }

    if (!hasPrev)
    {
        RtGiReservoir r = PackReservoir(found, foliage);
        r.Foliage = (foliage ? FlagFoliage : 0u) | (foundReusable ? FlagReusable : 0u);
        return r;
    }

    uint random = RandomSeed(px, Push.FrameIndex * 2u);
    RtGiPick pick;
    pick.Sample = found;
    pick.Sample.Count = 0.0;
    pick.Sum = 0.0;
    bool pickedOld = false;

    // Pairwise MIS between current candidate (c) and shifted temporal sample (t).
    float backwardTerm = 0.0;
    if (foundReusable && foundTarget > 0.0)
    {
        float jBackward = SymmetricReuseJacobian(origin, prevOrigin, found);
        if (jBackward > 0.0)
            backwardTerm = mt * Target(prevOrigin, prevNormal, found) * jBackward;
    }
    float misC = (mc * foundTarget) / max(mc * foundTarget + backwardTerm, 1e-12);
    pick.Add(found, misC * foundTarget * found.Weight, mc, 0.0);

    if (prevReusable && prevSample.Weight > 0.0)
    {
        float jForward = SymmetricReuseJacobian(prevOrigin, origin, prevSample);
        if (jForward > 0.0)
        {
            float targetAtC = Target(origin, n, prevSample);
            float targetAtT = Target(prevOrigin, prevNormal, prevSample);
            if (targetAtC > 0.0 && targetAtT > 0.0)
            {
                float shiftedPdf = targetAtC * jForward;
                float misT = (mt * targetAtT) / max(mt * targetAtT + mc * shiftedPdf, 1e-12);
                if (pick.Add(prevSample, misT * shiftedPdf * prevSample.Weight, mt, Random01(random)))
                    pickedOld = true;
            }
        }
    }

    RtGiSample kept = pick.Sample;
    kept.Count = min(mc + mt, Restir.MaxCount + mc);
    float keptTarget = Target(origin, n, kept);
    kept.Weight = keptTarget > 0.0
        ? min(pick.Sum, MaxRayRadiance * RtPi) / max(keptTarget, 1e-12)
        : 0.0;
    // A sample that something now hides would otherwise stay, win again and darken the neighbours for some frames.
    if (pickedOld && kept.Weight > 0.0 && !ReconnectionVisible(origin, kept.Position)) kept.Weight = 0.0;

    RtGiReservoir packed = PackReservoir(kept, foliage);
    bool keptReusable = pickedOld ? true : foundReusable;
    packed.Foliage = (foliage ? FlagFoliage : 0u) | (keptReusable ? FlagReusable : 0u);
    return packed;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;
    uint slot = tid.y * Push.Size.x + tid.x;
    if (KeepSamples) OutReservoirs[slot] = {};

    int2 px = int2(tid.xy);
    float depth = DepthTex.Load(int3(px, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(px, 0));
    float nrLenSq = dot(nr.rgb, nr.rgb);
    if (depth <= 1e-6 || nrLenSq < 1e-4)
    {
        OutLight[tid.xy] = float4(0.0);
        return;
    }

    float3 N = nr.rgb * rsqrt(nrLenSq);
    bool isFoliage = nr.a > 1.1;
    float3 worldPos = RtGatherWorldPos(px, depth, Push.Size, Push.InvViewProj);
    float3 camPos = Frame.CameraPosNear.xyz;
    float viewDist = length(worldPos - camPos);
    // Further away the lit shaders read the cache instead.
    if (viewDist > Frame.RtFgFadeEnd + 3.0)
    {
        OutLight[tid.xy] = float4(0.0, 0.0, 0.0, Push.RayTMax);
        return;
    }

    float3 origin = RtGatherOrigin(worldPos, N, camPos, isFoliage);

    // For everything after the first ray, whose directions have to cover the hemisphere evenly instead.
    uint random = RtCacheHashMix(tid.x + tid.y * 8192u + Push.FrameIndex * 67108864u) ^ (Push.FrameIndex * 2654435769u);
    float3 ownLight;
    float ownSamples;
    uint ownSlot;
    CachedBounce(worldPos, N, camPos, ownLight, ownSamples, ownSlot);
    RtGuide guide = CellGuide(ownSlot, ownSamples);
    float4 sum = float4(0.0);

    RtGiPick candPick;
    candPick.Sample = (RtGiSample)0;
    candPick.Sum = 0.0;
    bool candReusable = false;

    for (uint path = 0u; path < Push.PathCount; path++)
    {
        // The even ones repeat after 256, too soon for a long average.
        float2 xi = Push.Blend < 1.0 ? float2(PathRand01(random), PathRand01(random))
            : RtGatherNoise(tid.xy, Push.FrameIndex * Push.PathCount + path);
        float3 rayDir = guide.Direction(N, xi);
        float up = dot(rayDir, N);
        float firstT = Push.RayTMax;
        float3 rcPos = origin + rayDir * Push.RayTMax;
        float3 rcNormal = -rayDir;
        bool rcReusable = false;
        float3 rawRad = float3(0.0);
        float invPdf = 0.0;
        if (up > 1e-4)
        {
            rawRad = TracePath(origin, rayDir, camPos, random, firstT, rcPos, rcNormal, rcReusable);
            invPdf = rcp(max(guide.Density(N, rayDir), 1e-6));
        }
        sum += float4(rawRad * (up * rcp(RtPi) * invPdf), firstT);

        if (KeepSamples)
        {
            RtGiSample cand;
            cand.Position = rcPos;
            cand.Normal = rcNormal;
            cand.Radiance = rawRad;
            cand.Weight = invPdf;
            cand.Count = 1.0;
            float risW = Target(origin, N, cand) * cand.Weight;
            bool taken = candPick.Add(cand, risW, 1.0, PathRand01(random));
            // Without any light yet, all are as good: the reservoir still needs a real place and distance.
            if (candPick.Sum <= 0.0 && PathRand01(random) * float(path + 1u) < 1.0)
            {
                candPick.Sample = cand;
                taken = true;
            }
            if (taken) candReusable = rcReusable;
        }
    }
    sum /= float(Push.PathCount);
    OutLight[tid.xy] = Push.Blend < 1.0 ? lerp(OutLight[tid.xy], sum, Push.Blend) : sum;

    if (KeepSamples)
    {
        RtGiSample chosen = candPick.Sample;
        chosen.Count = float(Push.PathCount);
        float target = Target(origin, N, chosen);
        chosen.Weight = target > 0.0
            ? min(candPick.Sum / float(Push.PathCount), MaxRayRadiance * RtPi) / max(target, 1e-12)
            : 0.0;
        OutReservoirs[slot] = TemporalCombine(tid.xy, worldPos, origin, N, isFoliage, viewDist, chosen, candReusable);
    }
}
