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
[[vk::binding(17, 0)]] Texture2D<uint2> PrevDepthNormalTex;

// SHaRC Phase 2 path-driven back-propagation deposit buffers (disabled for AveragedPaths via SharcDeposit = false).
// CellData stays strictly read-only via Frame.RtCacheCellAddr throughout this dispatch.
[SpecializationConstant] const bool SharcDeposit = false;
[[vk::binding(18, 0)]] RWStructuredBuffer<uint> HashKeyLo;
[[vk::binding(19, 0)]] RWStructuredBuffer<uint> HashKeyHi;
[[vk::binding(20, 0)]] RWStructuredBuffer<uint2> CellCoords;
[[vk::binding(21, 0)]] RWStructuredBuffer<uint> CellLastUsed;
[[vk::binding(22, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumBounce;
[[vk::binding(23, 0)]] RWStructuredBuffer<SharcAccumUint4> AccumDirect;
[[vk::binding(24, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGuides;
[[vk::binding(25, 0)]] RWStructuredBuffer<SharcAccumInt4> AccumGradients;

// As in r3d_rt_final_gather.
[SpecializationConstant] const bool UseShadowMap = false;
[SpecializationConstant] const bool CacheDirectLight = false;
static const float MaxRayRadiance = 64.0;
static const float SecondaryMaxRadiance = 6.0; // tames rare 2nd-bounce flashlight/sun spikes without biasing diffuse rooms
static const float MaxGlow = 10.0;
static const uint FlagFoliage = 1u;
static const uint FlagReusable = 2u;
static const uint MaxSharcVerts = 4u;

struct SharcVertex
{
    float3 WorldPos;
    float3 Normal;        // surface normal of the side the outgoing ray left from
    float3 OutDir;        // outgoing ray direction
    float3 Direct;        // outgoing direct radiance toward the previous vertex (unclamped up to MaxRayRadiance)
    float3 ScatterWeight; // throughput multiplier from next vertex's outgoing radiance to this vertex's outgoing radiance
    float3 SegmentAtten;  // glass transmission attenuation along the segment leaving this vertex
    float3 DirectIrrad;   // unmodulated direct irradiance / pi (valid when Flags bit 1 is set)
    float  IrradWeight;   // up / (pi * pdf) for unbiased guided irradiance / pi deposit
    uint   Flags;         // bit 0: CanDepositBounce, bit 1: HasDirect, bit 2: IsTlasOwned, bit 3: SkipIfTlasOwned
};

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
    uint  SharcFlags;   // bit 0: Guides, bit 1: Gradients, bit 2: DiscreteToggle, bit 3: TightStride (1-in-4), bit 4: DropStale
    float DeltaTime;
};
[[vk::push_constant]] ConstantBuffer<PathPush> Push;

float3 ClampPathRadiance(float3 rad)
{
    if (any(isnan(rad)) || any(isinf(rad)))
        return float3(0.0);
    rad = max(rad, float3(0.0));
    float luma = RtLuminance(rad);
    return luma > MaxRayRadiance ? rad * (MaxRayRadiance * rcp(luma)) : rad;
}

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
// When SharcDeposit && doDeposit, records up to MaxSharcVerts path vertices and back-propagates unbiased bounce
// radiance + direct light + guiding/gradient deposits into the SHaRC frame accumulators on termination.
float3 TracePath(float3 primaryPos, float3 primaryN, bool primaryFoliage, float primaryIrradWeight, bool doDeposit,
    float3 origin, float3 rayDir, float3 camPos, float viewDist, inout uint random,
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
    float pixelAngle = 2.0 / max(Frame.ScreenProj.y * Frame.ScreenProj.w, 1.0);
    float coneWidth = pixelAngle * viewDist;
    float coneSpread = pixelAngle + 0.25;

    bool deposit = SharcDeposit && doDeposit;
    // Update paths must trace past hit 1 whenever the cache is active so bounce-1 surfaces (including off-screen
    // walls behind the camera) keep receiving fresh multi-bounce deposits and never freeze at a stale frame-1 value.
    uint effCacheFrom = (deposit && Push.CacheFrom <= Push.MaxHits) ? max(Push.CacheFrom, 2u) : Push.CacheFrom;
    bool dropStale = (Push.SharcFlags & 16u) != 0u && Changes.Count.x > 0u;
    bool forceCoarse = (Push.SharcFlags & 4u) != 0u;

    SharcVertex verts[MaxSharcVerts];
    uint vertCount = 0u;
    bool overflowed = false;
    float3 tailRadiance = float3(0.0);
    float3 tailThrough = float3(1.0);
    float3 tailLight = float3(0.0);

    if (deposit)
    {
        SharcVertex v0;
        v0.WorldPos = primaryPos;
        v0.Normal = primaryN;
        v0.OutDir = rayDir;
        v0.Direct = float3(0.0);
        v0.ScatterWeight = float3(1.0);
        v0.SegmentAtten = float3(1.0);
        v0.DirectIrrad = float3(0.0);
        if (CacheDirectLight && Push.RecordCount > 0u)
        {
            v0.DirectIrrad = ClampPathRadiance(EvaluateDirectHitRadianceWithShadowMap<1>(
                MakeRtCellSurface(primaryPos, primaryN, primaryFoliage), -primaryN,
                Frame, SceneTlas, RtRecords, Push.RecordCount,
                Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap));
        }
        v0.IrradWeight = primaryIrradWeight;
        v0.Flags = 1u
            | (CacheDirectLight ? 2u : 0u)
            | (!primaryFoliage ? 4u : 8u);
        verts[0] = v0;
        vertCount = 1u;
    }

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
            float3 skyRad = EvaluateRtSkyMiss(rayDir, Frame, SkyLut, Push.AtmosphereEnabled != 0u, false);
            light += through * skyRad;
            if (!recordedFirst)
            {
                rcPos = origin + rayDir * Push.RayTMax;
                rcNormal = -rayDir;
                rcReusable = !hitGlassBeforeFirst;
            }
            if (deposit)
            {
                float3 clampedSky = ClampPathRadiance(skyRad);
                if (overflowed) tailLight += tailThrough * clampedSky;
                else tailRadiance = clampedSky;
            }
            break;
        }

        coneWidth += found.T * coneSpread;
        RtHitSurface hit = FetchHitSurface(RtRecords[found.RecordIndex], found, Materials, coneWidth, hitIndex == 1u);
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
                if (deposit)
                {
                    if (overflowed) tailThrough *= hit.TransmissionAlbedo;
                    else if (vertCount > 0u) verts[vertCount - 1u].SegmentAtten *= hit.TransmissionAlbedo;
                }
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

        bool stale = dropStale && RtLightChangeFrames(Changes, hit.WorldPos, 8.0, max(Push.DeltaTime, 1e-4)) <= 1.05;

        float3 cachedLight, directLight;
        float samples, backSamples = 0.0;
        uint slot, backSlot = 0xFFFFFFFFu;
        bool settled = CachedBounce(hit.WorldPos, hitN, camPos, cachedLight, samples, slot);
        if (stale)
        {
            cachedLight = float3(0.0);
            settled = false;
        }
        // Diffuse cache holds irradiance/pi; on metals this approximates multi-bounce tail on the final hit.
        float3 bounce = cachedLight * (metallic ? hit.Albedo : diffuseAlbedo);

        // On deposit paths, evaluate fresh direct irradiance on diffuse opaque hits so AccumDirect keeps refreshing.
        float3 directIrrad = float3(0.0);
        bool hasDirect = false;
        bool cached = false;
        float3 direct = float3(0.0);

        if (deposit && CacheDirectLight && !thin && !metallic)
        {
            directIrrad = ClampPathRadiance(EvaluateDirectHitRadianceWithShadowMap<1>(
                MakeRtCellSurface(hit.WorldPos, hitN, RtIsTree(hit.Kind)), -hitN,
                Frame, SceneTlas, RtRecords, Push.RecordCount,
                Materials, LightBounds, LightShades, LightGrid, ShadowMap, UseShadowMap));
            direct = hit.Emissive + directIrrad * diffuseAlbedo;
            hasDirect = true;
            cached = true;
        }
        else if (!deposit && !stale)
        {
            // Metals reflect direct light specularly (not captured by diffuse direct cache), so evaluate exact BRDF on metals.
            cached = CacheDirectLight && !metallic && !RtLightChangeNear(Changes, hit.WorldPos, 0.5) && CachedDirect(slot, directLight);
            direct = cached ? hit.Emissive + directLight * diffuseAlbedo : float3(0.0);
        }

        if (thin)
        {
            float3 backCachedLight;
            CachedBounce(hit.WorldPos, -hitN, camPos, backCachedLight, backSamples, backSlot);
            if (!stale)
                bounce += backCachedLight * back;
            if (!deposit && cached)
            {
                cached = CachedDirect(backSlot, directLight);
                if (cached) direct += directLight * back;
            }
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
        settled = settled && !(metallic && hit.Roughness < 0.5) && hitIndex >= effCacheFrom && samples >= Push.CacheSamples
            && found.T > RtCacheCellSize(RtCacheComputeLod(length(hit.WorldPos - camPos)));
        bool last = hitIndex == Push.MaxHits;
        if (settled || last)
        {
            float3 termBounce = (settled || Push.CacheFrom <= Push.MaxHits) ? bounce : float3(0.0);
            // The last hit takes what the cache has, settled or not.
            if (settled || Push.CacheFrom <= Push.MaxHits) light += through * bounce;
            if (deposit)
            {
                if (CacheDirectLight && hasDirect)
                {
                    SharcDepositVertex(
                        HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
                        AccumBounce, AccumDirect, AccumGuides, AccumGradients,
                        hit.WorldPos, hitN, camPos, Push.FrameIndex,
                        float3(0.0), false, float3(0.0), directIrrad, true,
                        SHARC_CELL_FLAG_TLAS, false, false, true, forceCoarse, false);
                }
                float3 termOut = ClampPathRadiance(direct + termBounce);
                if (overflowed) tailLight += tailThrough * termOut;
                else tailRadiance = termOut;
            }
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
        float3 scatterWeight = float3(0.0);
        float irradW = 1.0;
        bool canDepositBounce = false;
        float3 depNormal = hitN;
        float3 nextRayDir = rayDir;
        bool sampleValid = true;

        if (metallic && PathRand01(random) < metalChance)
        {
            float3 nextDir, weight;
            if (!SampleRtMetal(hit, hitN, geoN, -rayDir, float2(PathRand01(random), PathRand01(random)), nextDir, weight))
            {
                sampleValid = false;
            }
            else
            {
                scatterWeight = weight / metalChance;
                nextRayDir = nextDir;
                origin = hit.WorldPos + geoN * 0.02;
                coneSpread = min(coneSpread + 0.25 * hit.Roughness * hit.Roughness, 1.0);
            }
        }
        else
        {
            if (frontLuma + backLuma <= 1e-6)
            {
                sampleValid = false;
            }
            else
            {
                float frontChance = frontLuma / (frontLuma + backLuma);
                bool goFront = PathRand01(random) < frontChance;
                float side = goFront ? 1.0 : -1.0;
                float3 nextN = hitN * side;
                RtGuide guide = CellGuide(goFront ? slot : backSlot, goFront ? samples : backSamples);
                nextRayDir = guide.Direction(nextN, float2(PathRand01(random), PathRand01(random)));
                float up = dot(nextRayDir, nextN);
                if (up <= 1e-4)
                {
                    sampleValid = false;
                }
                else
                {
                    irradW = up / (RtPi * max(guide.Density(nextN, nextRayDir), 1e-6));
                    scatterWeight = (goFront ? front / frontChance : back / (1.0 - frontChance)) / (1.0 - metalChance) * irradW;
                    canDepositBounce = true;
                    depNormal = nextN;
                    // A normal map can send it into the surface; the mirrored direction keeps its light.
                    float above = dot(nextRayDir, geoN) * side;
                    if (above < 0.0) nextRayDir -= geoN * (2.0 * above * side);
                    origin = hit.WorldPos + geoN * (side * 0.02);
                    coneSpread = min(coneSpread + 0.25, 1.0);
                }
            }
        }

        if (!sampleValid)
        {
            if (deposit)
            {
                if (CacheDirectLight && hasDirect)
                {
                    SharcDepositVertex(
                        HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
                        AccumBounce, AccumDirect, AccumGuides, AccumGradients,
                        hit.WorldPos, hitN, camPos, Push.FrameIndex,
                        float3(0.0), false, float3(0.0), directIrrad, true,
                        SHARC_CELL_FLAG_TLAS, false, false, true, forceCoarse, false);
                }
                float3 directClamped = ClampPathRadiance(direct);
                if (overflowed) tailLight += tailThrough * directClamped;
                else tailRadiance = directClamped;
            }
            break;
        }

        through *= scatterWeight;
        rayDir = nextRayDir;

        if (hitIndex >= 2u)
        {
            float keep = clamp(RtLuminance(through), 0.05, 1.0);
            if (PathRand01(random) >= keep)
            {
                if (deposit)
                {
                    if (CacheDirectLight && hasDirect)
                    {
                        SharcDepositVertex(
                            HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
                            AccumBounce, AccumDirect, AccumGuides, AccumGradients,
                            hit.WorldPos, hitN, camPos, Push.FrameIndex,
                            float3(0.0), false, float3(0.0), directIrrad, true,
                            SHARC_CELL_FLAG_TLAS, false, false, true, forceCoarse, false);
                    }
                    float3 directClamped = ClampPathRadiance(direct);
                    if (overflowed) tailLight += tailThrough * directClamped;
                    else tailRadiance = directClamped;
                }
                break;
            }
            through /= keep;
            scatterWeight /= keep;
        }

        if (deposit)
        {
            float3 directClamped = ClampPathRadiance(direct);
            if (!overflowed && vertCount < MaxSharcVerts)
            {
                SharcVertex v;
                v.WorldPos = hit.WorldPos;
                v.Normal = depNormal;
                v.OutDir = rayDir;
                v.Direct = directClamped;
                v.ScatterWeight = scatterWeight;
                v.SegmentAtten = float3(1.0);
                v.DirectIrrad = directIrrad;
                v.IrradWeight = irradW;
                v.Flags = (canDepositBounce ? 1u : 0u) | (hasDirect ? 2u : 0u) | 4u;
                verts[vertCount] = v;
                vertCount++;
            }
            else if (!overflowed)
            {
                overflowed = true;
                tailLight = directClamped;
                tailThrough = scatterWeight;
            }
            else
            {
                tailLight += tailThrough * directClamped;
                tailThrough *= scatterWeight;
            }
        }
    }

    if (deposit && vertCount > 0u)
    {
        float3 incoming = overflowed ? ClampPathRadiance(tailLight) : tailRadiance;
        bool doGuides = (Push.SharcFlags & 1u) != 0u;
        bool doGradients = (Push.SharcFlags & 2u) != 0u;

        [loop]
        for (int i = int(vertCount) - 1; i >= 0; i--)
        {
            SharcVertex v = verts[i];
            incoming *= v.SegmentAtten;

            bool canBounce = (v.Flags & 1u) != 0u;
            bool hasDirect = (v.Flags & 2u) != 0u;
            uint cellFlags = (v.Flags & 4u) != 0u ? SHARC_CELL_FLAG_TLAS : 0u;
            bool skipIfTlas = (v.Flags & 8u) != 0u;

            if (canBounce || (CacheDirectLight && hasDirect))
            {
                float3 depBounce = ClampPathRadiance(incoming * v.IrradWeight);
                SharcDepositVertex(
                    HashKeyLo, HashKeyHi, CellCoords, CellLastUsed,
                    AccumBounce, AccumDirect, AccumGuides, AccumGradients,
                    v.WorldPos, v.Normal, camPos, Push.FrameIndex,
                    depBounce, canBounce, v.OutDir, v.DirectIrrad, hasDirect,
                    cellFlags, doGuides, doGradients, CacheDirectLight,
                    forceCoarse, skipIfTlas);
            }

            if (i > 0)
                incoming = ClampPathRadiance(v.Direct + v.ScatterWeight * incoming);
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
        uint2 dn = PrevDepthNormalTex.Load(int3(q, 0));
        float prevDepth = asfloat(dn.y);
        if (prevDepth > 1e-6)
        {
            float3 prevN = UnpackRtNormal(dn.x);
            float3 before = RtGatherWorldPos(q, prevDepth, Push.Size, Restir.PrevInvViewProj);
            float3 moved = before - p;
            if (dot(prevN, n) > 0.9 && abs(dot(moved, n)) < max(0.08, 0.02 * viewDist)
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
                    prevOrigin = RtGatherOrigin(before, prevN, Restir.PrevCameraPos.xyz, (stored.Foliage & FlagFoliage) != 0u);
                    prevNormal = prevN;
                    hasPrev = true;
                }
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

    bool isUpdatePixel = SharcDeposit && SharcIsUpdatePixel(tid.xy, Push.FrameIndex, (Push.SharcFlags & 8u) != 0u ? 1u : 0u);
    float3 origin = RtGatherOrigin(worldPos, N, camPos, isFoliage);
    // For everything after the first ray, whose directions have to cover the hemisphere evenly instead.
    uint random = RtCacheHashMix(tid.x + tid.y * 8192u + Push.FrameIndex * 67108864u) ^ (Push.FrameIndex * 2654435769u);

    // Further away the lit shaders read the cache instead; update pixels still trace 1 path out to RT_CACHE_FADE_END
    // to keep distant LOD 3..5 voxels populated.
    if (viewDist > Frame.RtFgFadeEnd + 3.0)
    {
        OutLight[tid.xy] = float4(0.0, 0.0, 0.0, Push.RayTMax);
        if (isUpdatePixel && viewDist <= RT_CACHE_FADE_END + 4.0)
        {
            float3 ownLight;
            float ownSamples;
            uint ownSlot;
            CachedBounce(worldPos, N, camPos, ownLight, ownSamples, ownSlot);
            RtGuide farGuide = CellGuide(ownSlot, ownSamples);
            float2 xi = RtGatherNoise(tid.xy, Push.FrameIndex);
            float3 rayDir = farGuide.Direction(N, xi);
            float up = dot(rayDir, N);
            if (up > 1e-4)
            {
                float invPdf = rcp(max(farGuide.Density(N, rayDir), 1e-6));
                float firstT;
                float3 rcPos, rcNormal;
                bool rcReusable;
                TracePath(worldPos, N, isFoliage, up * rcp(RtPi) * invPdf, true,
                    origin, rayDir, camPos, viewDist, random, firstT, rcPos, rcNormal, rcReusable);
            }
        }
        return;
    }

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
            invPdf = rcp(max(guide.Density(N, rayDir), 1e-6));
            float irradWeight0 = up * rcp(RtPi) * invPdf;
            rawRad = TracePath(worldPos, N, isFoliage, irradWeight0, isUpdatePixel && path == 0u,
                origin, rayDir, camPos, viewDist, random, firstT, rcPos, rcNormal, rcReusable);
            sum += float4(rawRad * irradWeight0, firstT);
        }
        else
        {
            sum += float4(0.0, 0.0, 0.0, firstT);
        }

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
