// Unified ray-tracing hit shading, traversal helpers, thin-leaf sunlight transmission,
// local point lights, and sky-miss evaluation shared by the reference path tracer (Phase 4),
// world-space radiance cache (Phase 5), and final gather (Phase 6).
// Binding-free Slang module so any compute shader can import it with its own descriptor layout.
module r3d_rt_hit;

import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_macro_shadow;
import r3d_shadow_receivers;

public static const float RtPi            = 3.14159265359;
public static const uint  RtNoTexture     = 0u;
public static const uint  RtClampSampler  = 0u; // Sampler.LinearClamp
public static const uint  RtRepeatSampler = 4u; // Sampler.AnisotropicRepeat
public static const uint  RtShadowMask    = RT_MASK_MESH_POOL | RT_MASK_TERRAIN | RT_MASK_TREE_STEM | RT_MASK_TREE_LEAF;
public static const float RtMaxEnergySum  = 0.92;

// Binary-identical to ReferenceRenderer3D.FrameData / r3d_common.FrameData.
public struct RtFrameData
{
    public float4x4 PrevViewProj;
    public float4x4 ViewMatrix;
    public float4x4 CascadeVP[4];
    public float4   CascadeBias;
    public float4   CameraPosNear;      // xyz, near plane
    public float4   SunDirIntensity;    // direction light travels, intensity
    public float4   SunColor;           // rgb, w = scale on the haze glow around the key light
    public float4   AmbientSky;         // rgb, intensity
    public float4   AmbientGround;      // rgb
    public float4   ScreenProj;         // width, height, P00, P11
    public float4   Cluster;            // far, 1 / log(far / near)
    public uint4    Counts;             // x = light count
    public float4   AtmosphereFog;      // x = hazeDensity, y = heightFalloff, z = baseHeight, w = mieStrength
    public float4   CloudShadowInfo;    // xy = windOffsetXZ, z = cloudCoverage, w = cloudShadowStrength
    public float4   HorizonColor;       // rgb = physical horizon in-scatter color, w = cloudAltitude
    public float4   ZenithColor;        // rgb = physical zenith color, w = time
    public float4   ValleyHaze;         // density, inverse height scale, base altitude, cool tint
    public uint     CustomLightingFeatures;
    public float    LastCascadeFadeFraction;
    public float    LastCascadePlaneBias;
    public float    CloudShadowContrast;
    public uint64_t RtCacheKeyLoAddr;
    public uint64_t RtCacheKeyHiAddr;
    public uint64_t RtCacheCellAddr;
    public uint     RtGiFlags;
    public uint     RtFrameIndex;
    public uint     RtIndirectGiTex;
    public uint     RtNormalRoughnessTex;
    public float    RtFgFadeStart;
    public float    RtFgFadeEnd;
    public float4 MacroShadowAxes; // world-to-U and world-to-V axes
    public float2 MacroShadowOrigin;
    public uint MacroShadowTexture; // bindless index plus one
    public uint ShadowTilesTexture;
    public float4x4 ViewProjNoJitter;
    public ShadowReceivers Receivers;
    public uint ContactShadowTexture;
    public uint AmbientOcclusionTexture;
    public float AmbientOcclusionReach;
    public uint ScreenTermsPad;
};

// Binary-identical to MaterialRecord in r3d_common.slang.
public struct RtMaterialRecord
{
    public float4 BaseColorFactor;
    public float4 EmissiveAndRoughness; // xyz = emissive, w = roughness
    public uint   BaseColorTex;
    public uint   NormalTex;
    public uint   MrTex;
    public uint   EmissiveTex;
    public float  MetallicFactor;
    public float  AlphaCutoff;
    public uint   AlphaMode;
    public uint   Pad;
};

public struct RtClosestHit
{
    public uint     RecordIndex;
    public uint     PrimitiveIndex;
    public float2   Barycentrics;
    public float    T;
    public float3x4 ObjectToWorld;
    public bool     FrontFace;
};

public struct RtHitSurface
{
    public float3 WorldPos;
    public float3 Normal;
    public float3 GeoNormal;
    public float3 Albedo;
    public float3 TransmissionAlbedo;
    public float3 Emissive;
    public float  Roughness;
    public float  Metallic;
    public uint   Flags;
    public uint   Kind;
};

public float4 RtSampleBindlessLod0(uint texturePlusOne, float2 uv)
{
    return sxTextures[NonUniformResourceIndex(texturePlusOne - 1u)].SampleLevel(sxSamplers[RtRepeatSampler], uv, 0.0);
}

public float RtLuminance(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float3 RtSafeNormalize(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-12 ? v * rsqrt(lenSq) : fallback;
}

bool EvaluateRtAlphaCandidate(
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    uint candIdx,
    uint primIdx,
    float2 bary)
{
    if (candIdx >= recordCount) return true;
    RtGeometryRecord rec = records[candIdx];
    if (!RtRecordHasFlag(rec, RT_FLAG_ALPHA_TESTED)) return true;

    uint kind = RtRecordKind(rec);
    if (kind == RT_KIND_TREE_LEAF)
    {
        float2 uv = RtInterpolateHitUV(rec, primIdx, bary);
        uint texSlot = rec.MaterialId & 0xFFFFu;
        float alpha = sxTextures[NonUniformResourceIndex(texSlot)].SampleLevel(sxSamplers[RtClampSampler], uv, 0.0).a;
        return alpha >= 0.5;
    }

    if (kind == RT_KIND_MESH_POOL)
    {
        RtMaterialRecord mat = materials[rec.MaterialId];
        float alpha = mat.BaseColorFactor.a;
        if (mat.BaseColorTex != RtNoTexture)
        {
            float2 uv = RtInterpolateHitUV(rec, primIdx, bary);
            alpha *= RtSampleBindlessLod0(mat.BaseColorTex, uv).a;
        }
        return alpha >= mat.AlphaCutoff;
    }

    return true;
}

// Traces a closest-hit ray with bindless alpha testing for non-opaque leaf/masked triangles.
public bool TraceRtClosestHit(
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    float3 origin,
    float3 dir,
    float tMin,
    float tMax,
    uint mask,
    out RtClosestHit hit,
    uint rayFlags = RAY_FLAG_NONE)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tMin;
    ray.TMax = tMax;

    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(tlas, rayFlags, mask, ray);
    while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            uint candIdx = q.CandidateInstanceID() + q.CandidateGeometryIndex();
            if (EvaluateRtAlphaCandidate(records, recordCount, materials, candIdx,
                q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics()))
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        hit.RecordIndex = q.CommittedInstanceID() + q.CommittedGeometryIndex();
        hit.PrimitiveIndex = q.CommittedPrimitiveIndex();
        hit.Barycentrics = q.CommittedTriangleBarycentrics();
        hit.T = q.CommittedRayT();
        hit.ObjectToWorld = q.CommittedObjectToWorld3x4();
        hit.FrontFace = q.CommittedTriangleFrontFace();
        return hit.RecordIndex < recordCount;
    }

    hit = (RtClosestHit)0;
    return false;
}

// Traces an any-hit visibility ray (returns 1.0 if unoccluded, 0.0 if occluded).
public float TraceRtVisibility(
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    float3 origin,
    float3 dir,
    float tMin,
    float tMax,
    uint mask,
    uint rayFlags = RAY_FLAG_NONE)
{
    if (tMax <= tMin) return 1.0;

    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tMin;
    ray.TMax = tMax;

    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(tlas, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | rayFlags, mask, ray);
    while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            uint candIdx = q.CandidateInstanceID() + q.CandidateGeometryIndex();
            if (EvaluateRtAlphaCandidate(records, recordCount, materials, candIdx,
                q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics()))
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0.0 : 1.0;
}

// Visibility ray toward a local point light that ignores the light's own emissive housing/bulb
// right around lightPos (e.g. LanternGrove's 0.25 m emissive lantern spheres).
public float TraceRtLightVisibility(
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    float3 origin,
    float3 dir,
    float tMin,
    float lightDist,
    uint mask)
{
    float tMax = lightDist - 0.02;
    if (tMax <= tMin) return 1.0;

    RtClosestHit hit;
    if (!TraceRtClosestHit(tlas, records, recordCount, materials, origin, dir, tMin, tMax, mask, hit))
        return 1.0;

    RtGeometryRecord rec = records[hit.RecordIndex];
    if (RtRecordKind(rec) == RT_KIND_MESH_POOL && (lightDist - hit.T) < 0.65)
    {
        RtMaterialRecord mat = materials[rec.MaterialId];
        if (any(mat.EmissiveAndRoughness.xyz > 0.01))
            return 1.0;
    }
    return 0.0;
}

// Reconstructs unified surface material properties for any GeometryKind hit.
public RtHitSurface FetchHitSurface(
    RtGeometryRecord rec,
    RtClosestHit hit,
    StructuredBuffer<RtMaterialRecord> materials)
{
    RtHitSurface s = (RtHitSurface)0;
    uint kind = RtRecordKind(rec);
    uint flags = RtRecordFlags(rec);
    s.Kind = kind;
    s.Flags = flags;

    float3 w = float3(1.0 - hit.Barycentrics.x - hit.Barycentrics.y, hit.Barycentrics.x, hit.Barycentrics.y);
    uint3 tri = LoadRtTriangleIndices(rec, hit.PrimitiveIndex);

    if (kind == RT_KIND_MESH_POOL && rec.AttributeAddr != 0ull)
    {
        float3 p0 = LoadRtMeshPoolPosition(rec, tri.x);
        float3 p1 = LoadRtMeshPoolPosition(rec, tri.y);
        float3 p2 = LoadRtMeshPoolPosition(rec, tri.z);
        float3 localPos = p0 * w.x + p1 * w.y + p2 * w.z;
        float3 localGeoN = cross(p1 - p0, p2 - p0);

        float3 n0, n1, n2;
        float4 t0, t1, t2;
        float2 u0, u1, u2;
        LoadRtMeshPoolAttributes(rec, tri.x, n0, t0, u0);
        LoadRtMeshPoolAttributes(rec, tri.y, n1, t1, u1);
        LoadRtMeshPoolAttributes(rec, tri.z, n2, t2, u2);
        float3 localN = n0 * w.x + n1 * w.y + n2 * w.z;
        float4 localT = float4(t0.xyz * w.x + t1.xyz * w.y + t2.xyz * w.z, t0.w);
        float2 uv = u0 * w.x + u1 * w.y + u2 * w.z;

        s.WorldPos = RtTransformPoint3x4(localPos, hit.ObjectToWorld);
        s.GeoNormal = RtTransformNormal3x4(localGeoN, hit.ObjectToWorld);
        s.Normal = RtTransformNormal3x4(localN, hit.ObjectToWorld);

        RtMaterialRecord mat = materials[rec.MaterialId];
        float4 baseColor = mat.BaseColorFactor;
        if (mat.BaseColorTex != RtNoTexture)
            baseColor *= RtSampleBindlessLod0(mat.BaseColorTex, uv);
        s.Albedo = clamp(baseColor.rgb, float3(0.0), float3(RtMaxEnergySum));

        s.Roughness = mat.EmissiveAndRoughness.w;
        s.Metallic = mat.MetallicFactor;
        if (mat.MrTex != RtNoTexture)
        {
            float4 mr = RtSampleBindlessLod0(mat.MrTex, uv);
            s.Roughness *= mr.g;
            s.Metallic *= mr.b;
        }
        s.Roughness = clamp(s.Roughness, 0.045, 1.0);
        s.Metallic = saturate(s.Metallic);

        if (mat.NormalTex != RtNoTexture)
        {
            float3 worldT = RtSafeNormalize(mul((float3x3)hit.ObjectToWorld, localT.xyz), float3(1.0, 0.0, 0.0));
            worldT = worldT - s.Normal * dot(s.Normal, worldT);
            float tLenSq = dot(worldT, worldT);
            if (tLenSq > 1e-8)
            {
                worldT *= rsqrt(tLenSq);
                float3 worldB = cross(s.Normal, worldT) * (localT.w >= 0.0 ? 1.0 : -1.0);
                float2 xy = RtSampleBindlessLod0(mat.NormalTex, uv).xy * 2.0 - 1.0;
                float3 tn = float3(xy, sqrt(saturate(1.0 - dot(xy, xy))));
                s.Normal = RtSafeNormalize(tn.x * worldT + tn.y * worldB + tn.z * s.Normal, s.Normal);
            }
        }

        s.Emissive = mat.EmissiveAndRoughness.xyz;
        if (mat.EmissiveTex != RtNoTexture)
            s.Emissive *= RtSampleBindlessLod0(mat.EmissiveTex, uv).rgb;
        s.Emissive = max(s.Emissive, float3(0.0));
        return s;
    }

    // Procedural RtVertex stream: Terrain, TreeStem, TreeLeaf, VistaProxy.
    RtVertex v0 = LoadRtVertex(rec, tri.x);
    RtVertex v1 = LoadRtVertex(rec, tri.y);
    RtVertex v2 = LoadRtVertex(rec, tri.z);

    float3 localPos = v0.Position * w.x + v1.Position * w.y + v2.Position * w.z;
    float3 localGeoN = cross(v1.Position - v0.Position, v2.Position - v0.Position);
    float3 localN = UnpackRtOctNormal(v0.PackedOctNormal) * w.x
                  + UnpackRtOctNormal(v1.PackedOctNormal) * w.y
                  + UnpackRtOctNormal(v2.PackedOctNormal) * w.z;
    float2 uv = UnpackRtHalfUV(v0.PackedHalfUV) * w.x
              + UnpackRtHalfUV(v1.PackedHalfUV) * w.y
              + UnpackRtHalfUV(v2.PackedHalfUV) * w.z;
    float4 tintAo = UnpackRtTintAo(v0.PackedTintAo) * w.x
                  + UnpackRtTintAo(v1.PackedTintAo) * w.y
                  + UnpackRtTintAo(v2.PackedTintAo) * w.z;

    s.WorldPos = RtTransformPoint3x4(localPos, hit.ObjectToWorld);
    s.GeoNormal = RtTransformNormal3x4(localGeoN, hit.ObjectToWorld);
    s.Normal = RtTransformNormal3x4(localN, hit.ObjectToWorld);
    s.Metallic = 0.0;
    s.Emissive = float3(0.0);

    if (kind == RT_KIND_TERRAIN)
    {
        // terrain_rt_emit.slang packs sqrt(saturate(linearAlbedo)) in RGB and roughness in A.
        s.Albedo = clamp(tintAo.rgb * tintAo.rgb, float3(0.0), float3(RtMaxEnergySum));
        s.Roughness = clamp(tintAo.a > 0.01 ? tintAo.a : 0.92, 0.045, 1.0);
        return s;
    }

    if (kind == RT_KIND_TREE_STEM)
    {
        float3 baseBark = any(rec.DequantScale.rgb > 0.0) ? rec.DequantScale.rgb : float3(0.115, 0.092, 0.069);
        s.Albedo = clamp(baseBark * tintAo.rgb, float3(0.0), float3(RtMaxEnergySum));
        s.Roughness = clamp(rec.DequantScale.w > 0.01 ? rec.DequantScale.w : 0.90, 0.045, 1.0);
        return s;
    }

    if (kind == RT_KIND_TREE_LEAF)
    {
        float3 baseAlbedo;
        float thickness;
        float roughness;

        if ((flags & RT_FLAG_ALPHA_TESTED) != 0u)
        {
            uint colorSlot = rec.MaterialId & 0xFFFFu;
            uint matSlot = (rec.MaterialId >> 16u) & 0xFFFFu;
            float4 texCol = sxTextures[NonUniformResourceIndex(colorSlot)].SampleLevel(sxSamplers[RtClampSampler], uv, 0.0);
            float invA = rcp(max(texCol.a, 1.0 / 255.0));
            float3 decoded = saturate(texCol.rgb * invA);
            baseAlbedo = decoded * decoded * tintAo.rgb;

            if (matSlot != 0u && matSlot != colorSlot)
            {
                float4 texMat = saturate(sxTextures[NonUniformResourceIndex(matSlot)].SampleLevel(sxSamplers[RtClampSampler], uv, 0.0) * invA);
                thickness = texMat.b;
                // Broad diffuse-dominant leaf roughness (matches tree_leaf_forward.slang) to avoid mirror glints on flat cards.
                roughness = clamp(lerp(0.72, 0.92, texMat.a), 0.72, 0.92);
            }
            else
            {
                thickness = 0.30;
                roughness = 0.80;
            }
        }
        else
        {
            // Opaque foliage proxy (coarse crowns 24-120 m, or area-matched opaque leaf cutouts without OMM).
            float3 speciesLeaf = any(rec.DequantScale.rgb > 0.0) ? rec.DequantScale.rgb : float3(0.064, 0.122, 0.037);
            baseAlbedo = speciesLeaf * tintAo.rgb;
            thickness = 0.35;
            roughness = 0.78;
        }

        float transScale = rec.DequantScale.w > 0.0 ? rec.DequantScale.w : 1.0;
        float3 transTint = any(rec.DequantOffset.xyz > 0.0) ? rec.DequantOffset.xyz : float3(1.45, 1.25, 0.50);
        // Woody stems/petioles baked into the twig card have thickness ~1.0 -> zero transmission.
        float bladeMask = 1.0 - smoothstep(0.76, 1.0, thickness);
        float3 transAlbedo = baseAlbedo * transTint * (1.0 - thickness * 0.5) * bladeMask * transScale;

        // Strict per-channel energy conservation: Albedo + TransmissionAlbedo <= 0.92.
        float3 clampedAlbedo = clamp(baseAlbedo, float3(0.0), float3(RtMaxEnergySum));
        transAlbedo = max(transAlbedo, float3(0.0));
        float3 energySum = clampedAlbedo + transAlbedo;
        float3 energyScale = min(float3(1.0), float3(RtMaxEnergySum) / max(energySum, float3(1e-6)));

        s.Albedo = clampedAlbedo * energyScale;
        s.TransmissionAlbedo = transAlbedo * energyScale;
        s.Roughness = roughness;
        return s;
    }

    // VistaProxy or generic RtVertex fallback.
    s.Albedo = clamp(tintAo.rgb * tintAo.rgb, float3(0.0), float3(RtMaxEnergySum));
    s.Roughness = 0.88;
    return s;
}

float RtDistributionGgx(float nh, float a)
{
    float a2 = a * a;
    float f = (nh * a2 - nh) * nh + 1.0;
    return a2 / max(RtPi * f * f, 1e-6);
}

float RtVisibilitySmithGgx(float nv, float nl, float a)
{
    float a2 = a * a;
    float gv = nl * sqrt((nv - nv * a2) * nv + a2);
    float gl = nv * sqrt((nl - nl * a2) * nl + a2);
    return 0.5 / max(gv + gl, 1e-5);
}

float3 RtFresnelSchlick(float3 f0, float vh)
{
    return f0 + (1.0 - f0) * pow(1.0 - vh, 5.0);
}

// Energy-conserving Lambert diffuse + clamped GGX specular BRDF * NdotL.
public float3 EvalRtBrdf(RtHitSurface s, float3 N, float3 V, float3 L)
{
    float nl = saturate(dot(N, L));
    if (nl <= 0.0) return float3(0.0);

    float3 H = RtSafeNormalize(V + L, N);
    float vh = saturate(dot(V, H));
    float nv = max(dot(N, V), 1e-4);
    float nh = saturate(dot(N, H));

    float3 f0 = lerp(float3(0.04), s.Albedo, s.Metallic);
    float3 F = RtFresnelSchlick(f0, vh);
    float3 diffuse = (1.0 - F) * (1.0 - s.Metallic) * s.Albedo * (1.0 / RtPi);

    float a = max(s.Roughness * s.Roughness, 0.002);
    float3 spec = RtDistributionGgx(nh, a) * RtVisibilitySmithGgx(nv, nl, a) * F;
    float3 specContrib = min(spec * nl, float3(0.5));
    return diffuse * nl + specContrib;
}

// Evaluates physical sky LUT (or ambient hemisphere fallback when atmosphere is disabled).
// On secondary diffuse bounce rays, clamps radiance to avoid double-counting the solar disk.
public float3 EvaluateRtSkyMiss(
    float3 rayDir,
    RtFrameData frame,
    Sampler2D skyLut,
    bool atmosphereEnabled,
    bool isPrimary)
{
    float3 dir = RtSafeNormalize(rayDir, float3(0.0, 1.0, 0.0));
    float3 toSun = -RtSafeNormalize(frame.SunDirIntensity.xyz, float3(0.0, -1.0, 0.0));

    if (!atmosphereEnabled)
    {
        if (isPrimary)
        {
            float3 horizon = float3(0.58, 0.72, 0.88);
            float3 zenith  = float3(0.14, 0.30, 0.62);
            float3 ground  = float3(0.20, 0.19, 0.18);
            float3 sky = dir.y >= 0.0
                ? lerp(horizon, zenith, pow(saturate(dir.y), 0.6))
                : lerp(horizon, ground, saturate(-dir.y * 6.0));
            float sunDot = saturate(dot(dir, toSun));
            sky += float3(1.0, 0.85, 0.6) * (pow(sunDot, 1500.0) * 40.0 + pow(sunDot, 12.0) * 0.25);
            return sky;
        }
        return lerp(frame.AmbientGround.rgb, frame.AmbientSky.rgb, dir.y * 0.5 + 0.5) * frame.AmbientSky.w;
    }

    float3 sky = max(skyLut.SampleLevel(DirectionToSkyLutUv(dir), 0.0).rgb, float3(0.0));
    if (isPrimary)
    {
        float sunDot = dot(dir, toSun);
        float sunVis = smoothstep(-0.02, 0.04, toSun.y) * smoothstep(-0.005, 0.015, dir.y);
        float disc = smoothstep(0.99975, 0.99992, sunDot);
        float corona = pow(saturate(sunDot), 320.0) * 1.4;
        float3 sunTint = lerp(float3(1.0, 0.55, 0.22), frame.SunColor.rgb, smoothstep(0.0, 0.35, toSun.y));
        sky += sunTint * ((disc * 32.0 + corona) * frame.SunDirIntensity.w * 0.35 * sunVis);
        return sky;
    }

    // Clamp diffuse-bounce sky radiance so bright Mie forward-scatter never produces fireflies.
    return min(sky, float3(4.0));
}

// Samples the 4-cascade sun shadow map for a bounce-hit point using a single hardware-filtered comparison tap.
// Returns false if samplePos falls outside all 4 cascades so the caller can fall back to TraceRtVisibility.
public bool TrySampleRtShadowMap(
    Sampler2DArrayShadow shadowMap,
    RtFrameData frame,
    float3 samplePos,
    out float visibility)
{
    [unroll]
    for (uint c = 0u; c < 4u; c++)
    {
        float4 sc = mul(float4(samplePos, 1.0), frame.CascadeVP[c]);
        float2 uv = float2(sc.x * 0.5 + 0.5, 0.5 - sc.y * 0.5);
        // A cascade that leaves out casters the camera can't see the shadows of holds them all only in its receivers'
        // space; elsewhere the next cascade, or a traced ray, has them.
        if (all(uv > float2(0.01)) && all(uv < float2(0.99)) && sc.z > 0.0 && sc.z < 1.0
            && ShadowReceiverContains(frame.Receivers, c, samplePos))
        {
            visibility = shadowMap.SampleCmpLevelZero(float3(uv, float(c)), sc.z + frame.CascadeBias[c]);
            return true;
        }
    }
    visibility = 0.0;
    return false;
}

float3 EvaluateDirectLocalLights(
    RtHitSurface hit,
    float3 N,
    float3 geoN,
    float3 V,
    bool thinTransmissive,
    RtFrameData frame,
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    StructuredBuffer<float4> lightBounds,
    StructuredBuffer<RtLightShade> lightShades)
{
    float3 radiance = float3(0.0);
    uint lightCount = min(frame.Counts.x, 64u);
    for (uint i = 0u; i < lightCount; i++)
    {
        float4 bounds = lightBounds[i];
        float3 toLight = bounds.xyz - hit.WorldPos;
        float d2 = dot(toLight, toLight);
        float r = bounds.w;
        if (d2 >= r * r || d2 < 1e-6) continue;

        float dist = sqrt(d2);
        float3 L = toLight / dist;
        float nl = dot(N, L);
        float backNl = thinTransmissive ? dot(-N, L) : 0.0;
        if (nl <= 0.0 && backNl <= 0.0) continue;

        RtLightShade shade = lightShades[i];
        float spot = saturate(dot(-L, shade.SpotDirScale.xyz) + shade.SpotDirScale.w);
        if (spot <= 0.0) continue;

        float r2 = r * r;
        float window = saturate(1.0 - (d2 * d2) / (r2 * r2));
        float attenuation = (window * window * spot * spot) / (d2 + 1.0);
        float3 lightRad = shade.ColorIntensity.rgb * (shade.ColorIntensity.w * attenuation);

        if (nl > 0.0)
        {
            float vis = TraceRtLightVisibility(
                tlas, records, recordCount, materials,
                hit.WorldPos + geoN * 0.025, L, 0.005, dist, RtShadowMask);
            if (vis > 0.0)
                radiance += vis * lightRad * EvalRtBrdf(hit, N, V, L);
        }
        else if (backNl > 0.0)
        {
            float vis = TraceRtLightVisibility(
                tlas, records, recordCount, materials,
                hit.WorldPos - geoN * 0.025, L, 0.005, dist, RtShadowMask);
            if (vis > 0.0)
                radiance += vis * lightRad * (hit.TransmissionAlbedo * (1.0 / RtPi)) * backNl;
        }
    }
    return radiance;
}

// Evaluates direct outgoing radiance at a hit point using exact ray-traced sun visibility (reference path tracer).
public float3 EvaluateDirectHitRadiance(
    RtHitSurface hit,
    float3 rayDir,
    RtFrameData frame,
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    StructuredBuffer<float4> lightBounds,
    StructuredBuffer<RtLightShade> lightShades)
{
    float3 V = -rayDir;
    float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
    float3 N = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;
    bool thinTransmissive = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);

    float3 radiance = hit.Emissive;

    // 1. Direct Sun (Front-Side + Thin-Leaf Back-Side Transmission).
    float3 sunL = -RtSafeNormalize(frame.SunDirIntensity.xyz, float3(0.0, -1.0, 0.0));
    float3 sunRadiance = frame.SunColor.rgb * frame.SunDirIntensity.w;
    bool sunActive = any(sunRadiance > 0.0) && sunL.y > -0.05;
    if (sunActive)
    {
        float nl = dot(N, sunL);
        float backNl = thinTransmissive ? dot(-N, sunL) : 0.0;
        float terrainVis = 1.0;
        float macroVis = 1.0;
        if (nl > 0.0 || backNl > 0.0)
            EvalMacroSunShadow(hit.WorldPos, frame.MacroShadowOrigin, frame.MacroShadowAxes,
                frame.MacroShadowTexture, terrainVis, macroVis);
        if (terrainVis > 0.001 && (nl > 0.0 || backNl > 0.0))
        {
            float cloudShadow = macroVis * EvaluateCloudShadow(
                hit.WorldPos, sunL, frame.CloudShadowInfo.xy, frame.CloudShadowInfo.z,
                frame.CloudShadowInfo.w, frame.HorizonColor.w, frame.CloudShadowContrast);

            if (nl > 0.0)
            {
                float sunVis = TraceRtVisibility(
                    tlas, records, recordCount, materials,
                    hit.WorldPos + geoN * 0.025, sunL, 0.005, 200.0, RtShadowMask);
                if (sunVis > 0.0)
                    radiance += sunVis * cloudShadow * sunRadiance * EvalRtBrdf(hit, N, V, sunL);
            }

            if (backNl > 0.0)
            {
                float backVis = TraceRtVisibility(
                    tlas, records, recordCount, materials,
                    hit.WorldPos - geoN * 0.025, sunL, 0.005, 200.0, RtShadowMask);
                if (backVis > 0.0)
                    radiance += backVis * cloudShadow * sunRadiance * (hit.TransmissionAlbedo * (1.0 / RtPi)) * backNl;
            }
        }
    }

    // 2. Local Point Lights.
    radiance += EvaluateDirectLocalLights(
        hit, N, geoN, V, thinTransmissive, frame, tlas, records, recordCount,
        materials, lightBounds, lightShades);
    return radiance;
}

// Evaluates direct outgoing radiance at a real-time RTGI bounce hit using the 4-cascade ShadowMap
// for sun visibility (with automatic fallback to TraceRtVisibility outside the cascades).
public float3 EvaluateDirectHitRadianceWithShadowMap(
    RtHitSurface hit,
    float3 rayDir,
    RtFrameData frame,
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    StructuredBuffer<float4> lightBounds,
    StructuredBuffer<RtLightShade> lightShades,
    Sampler2DArrayShadow shadowMap,
    bool useShadowMap)
{
    if (!useShadowMap)
    {
        return EvaluateDirectHitRadiance(
            hit, rayDir, frame, tlas, records, recordCount, materials, lightBounds, lightShades);
    }

    float3 V = -rayDir;
    float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
    float3 N = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;
    bool thinTransmissive = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);

    float3 radiance = hit.Emissive;

    // 1. Direct Sun via ShadowMap cascades (fallback to TraceRtVisibility outside cascades).
    float3 sunL = -RtSafeNormalize(frame.SunDirIntensity.xyz, float3(0.0, -1.0, 0.0));
    float3 sunRadiance = frame.SunColor.rgb * frame.SunDirIntensity.w;
    bool sunActive = any(sunRadiance > 0.0) && sunL.y > -0.05;
    if (sunActive)
    {
        float nl = dot(N, sunL);
        float backNl = thinTransmissive ? dot(-N, sunL) : 0.0;
        float terrainVis = 1.0;
        float macroVis = 1.0;
        if (nl > 0.0 || backNl > 0.0)
            EvalMacroSunShadow(hit.WorldPos, frame.MacroShadowOrigin, frame.MacroShadowAxes,
                frame.MacroShadowTexture, terrainVis, macroVis);
        if (terrainVis > 0.001 && (nl > 0.0 || backNl > 0.0))
        {
            float cloudShadow = macroVis * EvaluateCloudShadow(
                hit.WorldPos, sunL, frame.CloudShadowInfo.xy, frame.CloudShadowInfo.z,
                frame.CloudShadowInfo.w, frame.HorizonColor.w, frame.CloudShadowContrast);

            // Static rest-pose RT tree archetypes must not sample wind-swaying rasterized shadow cascades,
            // which otherwise modulate bounce illumination on the ~2.26 s wind sway cycle.
            bool traceTreeSunRay = (hit.Kind == RT_KIND_TREE_LEAF || hit.Kind == RT_KIND_TREE_STEM);

            if (nl > 0.0)
            {
                float sunVis;
                if (traceTreeSunRay || !TrySampleRtShadowMap(shadowMap, frame, hit.WorldPos + geoN * 0.06 + sunL * 0.04, sunVis))
                {
                    sunVis = TraceRtVisibility(
                        tlas, records, recordCount, materials,
                        hit.WorldPos + geoN * 0.025, sunL, 0.005, 200.0, RtShadowMask);
                }
                if (sunVis > 0.0)
                    radiance += sunVis * cloudShadow * sunRadiance * EvalRtBrdf(hit, N, V, sunL);
            }

            if (backNl > 0.0)
            {
                float backVis;
                // Push toward the sun so thin leaf cards don't self-shadow in the shadow map.
                if (traceTreeSunRay || !TrySampleRtShadowMap(shadowMap, frame, hit.WorldPos + sunL * 0.14, backVis))
                {
                    backVis = TraceRtVisibility(
                        tlas, records, recordCount, materials,
                        hit.WorldPos - geoN * 0.025, sunL, 0.005, 200.0, RtShadowMask);
                }
                if (backVis > 0.0)
                    radiance += backVis * cloudShadow * sunRadiance * (hit.TransmissionAlbedo * (1.0 / RtPi)) * backNl;
            }
        }
    }

    // 2. Local Point Lights.
    radiance += EvaluateDirectLocalLights(
        hit, N, geoN, V, thinTransmissive, frame, tlas, records, recordCount,
        materials, lightBounds, lightShades);
    return radiance;
}
