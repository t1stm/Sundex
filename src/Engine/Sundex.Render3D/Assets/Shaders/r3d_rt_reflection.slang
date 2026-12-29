// Ray-traced mirror reflections: what the pass for opaque surfaces (r3d_rt_reflections), see-through surfaces and water
// share. ReferenceRenderer3D.BindReflections binds what it reads.
module r3d_rt_reflection;

import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;
import r3d_rt_cache_common;

[[vk::binding(20, 0)]] RaytracingAccelerationStructure ReflectedScene;
[[vk::binding(21, 0)]] StructuredBuffer<RtGeometryRecord> ReflectedRecords;
[[vk::binding(22, 0)]] StructuredBuffer<RtMaterialRecord> ReflectedMaterials;
[[vk::binding(23, 0)]] StructuredBuffer<float4> ReflectedLightBounds;
[[vk::binding(24, 0)]] StructuredBuffer<RtLightShade> ReflectedLightShades;
[[vk::binding(25, 0)]] StructuredBuffer<uint> ReflectedLightGrid;
[[vk::binding(26, 0)]] Sampler2DArrayShadow ReflectedShadowMap;
[[vk::binding(27, 0)]] Sampler2D ReflectedSky;
[[vk::binding(28, 0)]] ConstantBuffer<RtFrameData> ReflectionFrame;

static const float ReflectionReach = 1000.0; // meters
public static const int MirrorLamps = 4; // how many lamps light what a mirror shows, those that add the most

// The bounced light at a hit, over Pi, from the radiance cache. Unlike a gather ray, a mirror shows the cache's cells, so
// they are blended. Cells that nobody has looked at yet, and those too far away, get the sky's ambient light.
float3 ReflectedBounce(float3 worldPos, float3 normal)
{
    float3 ambient = lerp(ReflectionFrame.AmbientGround.rgb, ReflectionFrame.AmbientSky.rgb, normal.y * 0.5 + 0.5)
        * ReflectionFrame.AmbientSky.w;
    float dist = length(worldPos - ReflectionFrame.CameraPosNear.xyz);
    float near = 1.0 - smoothstep(RT_CACHE_FADE_START, RT_CACHE_FADE_END, dist);
    if (near <= 0.0 || ReflectionFrame.RtCacheKeyLoAddr == 0ull) return ambient;

    uint lod = RtCacheComputeLod(dist);
    float3 cached;
    float avgSamples;
    if (RtCacheSampleTangentBilinearBda(ReflectionFrame.RtCacheKeyLoAddr, ReflectionFrame.RtCacheKeyHiAddr,
            ReflectionFrame.RtCacheCellAddr, worldPos, normal, lod, float2(0.5), cached, avgSamples))
    {
        if (lod < RT_CACHE_MAX_LOD)
        {
            float lodWeight = RtCacheNextLodWeight(dist, lod);
            float confWeight = 1.0 - saturate(avgSamples / 12.0);
            if (lodWeight > 0.0 || confWeight > 0.0)
            {
                float3 nextRad;
                float nextSamples;
                if (RtCacheSampleTangentBilinearBda(ReflectionFrame.RtCacheKeyLoAddr, ReflectionFrame.RtCacheKeyHiAddr,
                        ReflectionFrame.RtCacheCellAddr, worldPos, normal, lod + 1u, float2(0.5), nextRad, nextSamples))
                {
                    float nextWeight = max(lodWeight, confWeight * saturate(nextSamples / 12.0));
                    cached = lerp(cached, nextRad, nextWeight);
                }
            }
        }
        return lerp(ambient, cached, near);
    }
    if (lod < RT_CACHE_MAX_LOD &&
        RtCacheSampleTangentBilinearBda(ReflectionFrame.RtCacheKeyLoAddr, ReflectionFrame.RtCacheKeyHiAddr,
            ReflectionFrame.RtCacheCellAddr, worldPos, normal, lod + 1u, float2(0.5), cached))
        return lerp(ambient, cached, near);
    return ambient;
}

// What a mirror at origin shows in direction dir, seen from viewDistance away. blur widens the ray, in radians, for
// surfaces that are less than smooth. False when the ray leaves the scene, with the sky's light. Lamps is MirrorLamps for
// pictures that nothing averages; with 1 the ray picks a lamp at random, which is right on average.
public bool TraceReflection<let Lamps : int>(float3 origin, float3 dir, float viewDistance, float blur, out float3 radiance,
    out float hitDistance)
{
    hitDistance = ReflectionReach;
    uint records, stride;
    ReflectedRecords.GetDimensions(records, stride);

    RtClosestHit found;
    if (!TraceRtClosestHit(ReflectedScene, ReflectedRecords, records, ReflectedMaterials, origin, dir, 0.005,
            ReflectionReach, RT_MASK_ALL, found, RAY_FLAG_CULL_BACK_FACING_TRIANGLES))
    {
        radiance = EvaluateRtSkyMiss(dir, ReflectionFrame, ReflectedSky, ReflectionFrame.AtmosphereFog.w > 0.0, false);
        return false;
    }

    hitDistance = found.T;
    float pixel = 2.0 / (ReflectionFrame.ScreenProj.y * ReflectionFrame.ScreenProj.w);
    RtHitSurface hit = FetchHitSurface(ReflectedRecords[found.RecordIndex], found, ReflectedMaterials,
        pixel * (viewDistance + found.T) + blur * found.T);
    float3 geoN = dot(hit.GeoNormal, dir) > 0.0 ? -hit.GeoNormal : hit.GeoNormal;
    float3 hitN = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;

    radiance = ReflectedBounce(hit.WorldPos, hitN) * (hit.Albedo * (1.0 - hit.Metallic) + hit.TransmissionAlbedo);
    radiance += EvaluateDirectHitRadianceWithShadowMap<Lamps>(hit, dir, ReflectionFrame, ReflectedScene, ReflectedRecords, records,
        ReflectedMaterials, ReflectedLightBounds, ReflectedLightShades, ReflectedLightGrid, ReflectedShadowMap, true);
    radiance = clamp(radiance, float3(0.0), float3(16.0));
    if (any(isnan(radiance))) radiance = float3(0.0);
    radiance = ApplyAerialPerspective(radiance, hit.WorldPos, origin, -normalize(ReflectionFrame.SunDirIntensity.xyz),
        ReflectionFrame.SunColor.rgb * ReflectionFrame.SunColor.w, ReflectionFrame.HorizonColor.rgb,
        ReflectionFrame.ZenithColor.rgb, ReflectionFrame.AtmosphereFog, ReflectionFrame.ValleyHaze);
    return true;
}

public bool TraceReflection(float3 origin, float3 dir, float viewDistance, float blur, out float3 radiance)
{
    float hitDistance;
    return TraceReflection<MirrorLamps>(origin, dir, viewDistance, blur, radiance, hitDistance);
}
