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
// Must match LightTable.Grid*.
static const uint  RtLightGridSize   = 32u;
static const float RtLightGridMeters = 16.0;
static const uint  RtLightGridHeader = RtLightGridSize * RtLightGridSize + 1u;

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
    public uint4    Counts;             // x = light count, z = one in this many pixels has light shadows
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
    public float RtLightSourceRadius;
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
    public float  DitherFade;
    public uint   HeightTex;
    public float  HeightDepth;
    public uint   Pad0;
    public uint   Pad1;
};

// How wide a light's shadow edge is where one of the four softened lights is blocked, in a byte each; 0 where it is lit.
static const float WidestShadowEdge = 0.25; // meters
public uint PackShadowWidth(uint slot, float width)
{
    return max(uint(round(sqrt(saturate(width / WidestShadowEdge)) * 255.0)), 1u) << (slot * 8u);
}
public float4 UnpackShadowWidths(uint packed)
{
    float4 w = float4((packed >> uint4(0u, 8u, 16u, 24u)) & 0xFFu) / 255.0;
    return w * w * WidestShadowEdge;
}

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

// The mip whose texels are as wide as a ray at its hit. coneUvSq is (coneWidth * uvPerMeter)^2; <= 0 reads LOD 0.
float RtHitLod(uint texturePlusOne, float coneUvSq)
{
    if (coneUvSq <= 0.0) return 0.0;
    uint width, height;
    sxTextures[NonUniformResourceIndex(texturePlusOne - 1u)].GetDimensions(width, height);
    return 0.5 * log2(max(coneUvSq * (float(width) * float(height)), 1.0));
}

float4 RtSampleHit(uint texturePlusOne, float2 uv, float coneUvSq)
{
    return sxTextures[NonUniformResourceIndex(texturePlusOne - 1u)]
        .SampleLevel(sxSamplers[RtRepeatSampler], uv, RtHitLod(texturePlusOne, coneUvSq));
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

public bool EvaluateRtAlphaCandidate(
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    uint candIdx,
    uint primIdx,
    float2 bary,
    bool passThinDielectric = false)
{
    if (candIdx >= recordCount) return true;
    RtGeometryRecord rec = records[candIdx];
    if (RtRecordHasFlag(rec, RT_FLAG_THIN_DIELECTRIC))
    {
        if (!passThinDielectric) return true;
        // Thin architectural glass lets shadow & diffuse rays pass unless nearly opaque.
        RtMaterialRecord mat = materials[rec.MaterialId];
        float alpha = mat.BaseColorFactor.a;
        if (mat.BaseColorTex != RtNoTexture)
            alpha *= RtSampleBindlessLod0(mat.BaseColorTex, RtInterpolateHitUV(rec, primIdx, bary)).a;
        return alpha >= 0.85;
    }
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
    uint rayFlags = RAY_FLAG_NONE,
    bool passThinDielectric = false)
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
                q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), passThinDielectric))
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
                q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), true))
            {
                q.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return q.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0.0 : 1.0;
}

// Reconstructs unified surface material properties for any GeometryKind hit. coneWidth is how wide the ray is at the hit,
// in meters, for picking the textures' mips; 0 reads the sharpest. Set sampleNormalMap = false on coarse diffuse bounces
// to skip tangent loads, tangent-frame orthonormalization, and NormalTex fetches.
public RtHitSurface FetchHitSurface(
    RtGeometryRecord rec,
    RtClosestHit hit,
    StructuredBuffer<RtMaterialRecord> materials,
    float coneWidth = 0.0,
    bool sampleNormalMap = true)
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
        float2 u0, u1, u2;
        LoadRtMeshPoolNormalUV(rec, tri.x, n0, u0);
        LoadRtMeshPoolNormalUV(rec, tri.y, n1, u1);
        LoadRtMeshPoolNormalUV(rec, tri.z, n2, u2);
        float3 localN = n0 * w.x + n1 * w.y + n2 * w.z;
        float2 uv = u0 * w.x + u1 * w.y + u2 * w.z;

        s.WorldPos = RtTransformPoint3x4(localPos, hit.ObjectToWorld);
        float3x3 cof = RtNormalMatrix3x4(hit.ObjectToWorld);
        float3 worldGeoN = mul(cof, localGeoN);
        float worldAreaSq = dot(worldGeoN, worldGeoN);
        float invWorldArea = rsqrt(max(worldAreaSq, 1e-18));
        s.GeoNormal = worldAreaSq > 1e-12 ? worldGeoN * invWorldArea : float3(0.0, 1.0, 0.0);
        s.Normal = RtSafeNormalize(mul(cof, localN), float3(0.0, 1.0, 0.0));

        float coneUvSq = 0.0;
        if (coneWidth > 0.0)
        {
            float2 du = u1 - u0;
            float2 dv = u2 - u0;
            coneUvSq = (coneWidth * coneWidth) * abs(du.x * dv.y - du.y * dv.x) * invWorldArea;
        }

        RtMaterialRecord mat = materials[rec.MaterialId];
        float4 baseColor = mat.BaseColorFactor;
        if (mat.BaseColorTex != RtNoTexture)
            baseColor *= RtSampleHit(mat.BaseColorTex, uv, coneUvSq);
        s.Albedo = clamp(baseColor.rgb, float3(0.0), float3(RtMaxEnergySum));
        if ((flags & RT_FLAG_THIN_DIELECTRIC) != 0u)
            s.TransmissionAlbedo = lerp(float3(1.0), s.Albedo, saturate(baseColor.a));

        s.Roughness = mat.EmissiveAndRoughness.w;
        s.Metallic = mat.MetallicFactor;
        if (mat.MrTex != RtNoTexture)
        {
            float4 mr = RtSampleHit(mat.MrTex, uv, coneUvSq);
            s.Roughness *= mr.g;
            s.Metallic *= mr.b;
        }
        s.Roughness = clamp(s.Roughness, 0.045, 1.0);
        s.Metallic = saturate(s.Metallic);

        if (sampleNormalMap && mat.NormalTex != RtNoTexture)
        {
            float4 t0 = LoadRtMeshPoolTangent(rec, tri.x);
            float4 t1 = LoadRtMeshPoolTangent(rec, tri.y);
            float4 t2 = LoadRtMeshPoolTangent(rec, tri.z);
            float4 localT = float4(t0.xyz * w.x + t1.xyz * w.y + t2.xyz * w.z, t0.w);
            float3 worldT = RtSafeNormalize(mul((float3x3)hit.ObjectToWorld, localT.xyz), float3(1.0, 0.0, 0.0));
            worldT = worldT - s.Normal * dot(s.Normal, worldT);
            float tLenSq = dot(worldT, worldT);
            if (tLenSq > 1e-8)
            {
                worldT *= rsqrt(tLenSq);
                float3 worldB = cross(s.Normal, worldT) * (localT.w >= 0.0 ? 1.0 : -1.0);
                float2 xy = RtSampleHit(mat.NormalTex, uv, coneUvSq).xy * 2.0 - 1.0;
                float3 tn = float3(xy, sqrt(saturate(1.0 - dot(xy, xy))));
                s.Normal = RtSafeNormalize(tn.x * worldT + tn.y * worldB + tn.z * s.Normal, s.Normal);
            }
        }

        s.Emissive = mat.EmissiveAndRoughness.xyz;
        if (mat.EmissiveTex != RtNoTexture && any(s.Emissive > 0.0))
            s.Emissive *= RtSampleHit(mat.EmissiveTex, uv, coneUvSq).rgb;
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
    float4 tintAo = UnpackRtTintAo(v0.PackedTintAo) * w.x
                  + UnpackRtTintAo(v1.PackedTintAo) * w.y
                  + UnpackRtTintAo(v2.PackedTintAo) * w.z;

    s.WorldPos = RtTransformPoint3x4(localPos, hit.ObjectToWorld);
    float3x3 cof = RtNormalMatrix3x4(hit.ObjectToWorld);
    s.GeoNormal = RtSafeNormalize(mul(cof, localGeoN), float3(0.0, 1.0, 0.0));
    s.Normal = RtSafeNormalize(mul(cof, localN), float3(0.0, 1.0, 0.0));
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
            float2 uv = UnpackRtHalfUV(v0.PackedHalfUV) * w.x
                      + UnpackRtHalfUV(v1.PackedHalfUV) * w.y
                      + UnpackRtHalfUV(v2.PackedHalfUV) * w.z;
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

public bool RtIsTree(uint kind)
{
    return kind == RT_KIND_TREE_LEAF || kind == RT_KIND_TREE_STEM;
}

// The point where a radiance cache cell gathers light, as a white surface, so that the light reflected at it is E/Pi.
public RtHitSurface MakeRtCellSurface(float3 position, float3 normal, bool tree)
{
    RtHitSurface s = (RtHitSurface)0;
    s.WorldPos = position;
    s.Normal = normal;
    s.GeoNormal = normal;
    s.Albedo = float3(1.0);
    s.Roughness = 1.0;
    s.Kind = tree ? RT_KIND_TREE_STEM : RT_KIND_TERRAIN;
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

// How much of the light that comes from toEye's side a metal mirrors. The rest reaches its diffuse part.
public float3 RtMetalFresnel(RtHitSurface s, float3 n, float3 toEye)
{
    return RtFresnelSchlick(lerp(float3(0.04), s.Albedo, s.Metallic), clamp(dot(n, toEye), 0.02, 1.0));
}

// Picks where a path goes on from a metal, by the microfacet normals that toEye sees (Dupuy and Benyoub 2023). weight is the
// BRDF times the cosine over the chance of the direction. False when the light would hit the surface again and is lost.
public bool SampleRtMetal(RtHitSurface s, float3 n, float3 geoN, float3 toEye, float2 xi, out float3 dir, out float3 weight)
{
    float3 t = normalize(abs(n.y) < 0.99 ? cross(float3(0.0, 1.0, 0.0), n) : cross(float3(1.0, 0.0, 0.0), n));
    float3 b = cross(n, t);
    float3 v = normalize(float3(dot(toEye, t), dot(toEye, b), max(dot(toEye, n), 0.02))); // a bumpy normal can face away
    float a = max(s.Roughness * s.Roughness, 0.01);

    float3 stretched = normalize(float3(v.xy * a, v.z));
    float phi = 2.0 * RtPi * xi.x;
    float z = (1.0 - xi.y) * (1.0 + stretched.z) - stretched.z;
    float r = sqrt(saturate(1.0 - z * z));
    float3 h = float3(r * cos(phi), r * sin(phi), z) + stretched;
    h = normalize(float3(h.xy * a, max(h.z, 1e-6)));

    float3 l = 2.0 * dot(v, h) * h - v;
    dir = n;
    weight = float3(0.0);
    if (l.z <= 1e-4) return false;

    // What the visible normals leave of the BRDF: Fresnel and the Smith term G2 / G1, with 1 + 2 * lambda for both sides.
    float a2 = a * a;
    float seen = sqrt(1.0 + a2 * (1.0 - v.z * v.z) / (v.z * v.z));
    float lit = sqrt(1.0 + a2 * max(1.0 - l.z * l.z, 0.0) / (l.z * l.z));
    float3 f0 = lerp(float3(0.04), s.Albedo, s.Metallic);
    weight = RtFresnelSchlick(f0, saturate(dot(v, h))) * ((1.0 + seen) / (seen + lit));

    dir = normalize(t * l.x + b * l.y + n * l.z);
    // A normal map can send it into the surface; the mirrored direction keeps its light.
    float above = dot(dir, geoN);
    if (above < 0.0) dir -= geoN * (2.0 * above);
    return true;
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

// The sides of a hit surface that face the ray that found it.
struct RtHitFrame
{
    float3 V;
    float3 GeoN;
    float3 N;
    bool ThinTransmissive;
};

// What a light adds at a hit point if the ray to it is free.
struct RtShadowRay
{
    float3 Radiance;
    float3 Direction;
    float TMax;
};

RtHitFrame MakeRtHitFrame(RtHitSurface hit, float3 rayDir)
{
    RtHitFrame f;
    f.V = -rayDir;
    f.GeoN = dot(hit.GeoNormal, f.V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
    f.N = dot(hit.Normal, f.GeoN) < 0.0 ? -hit.Normal : hit.Normal;
    f.ThinTransmissive = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);
    return f;
}

// Reflection from the front, or what comes through a thin leaf lit from behind.
float3 EvalRtHitBrdf(RtHitSurface hit, RtHitFrame f, float3 L)
{
    float nl = dot(f.N, L);
    if (nl > 0.0) return EvalRtBrdf(hit, f.N, f.V, L);
    return f.ThinTransmissive ? hit.TransmissionAlbedo * (-nl / RtPi) : float3(0.0);
}

RtShadowRay SampleRtHitSun(RtHitSurface hit, RtHitFrame f, RtFrameData frame)
{
    RtShadowRay ray;
    ray.Radiance = float3(0.0);
    ray.Direction = -RtSafeNormalize(frame.SunDirIntensity.xyz, float3(0.0, -1.0, 0.0));
    ray.TMax = 200.0;

    float3 sunRadiance = frame.SunColor.rgb * frame.SunDirIntensity.w;
    if (all(sunRadiance <= 0.0) || ray.Direction.y <= -0.05) return ray;
    float3 brdf = EvalRtHitBrdf(hit, f, ray.Direction);
    if (all(brdf <= 0.0)) return ray;

    float terrainVis = 1.0;
    float macroVis = 1.0;
    EvalMacroSunShadow(hit.WorldPos, frame.MacroShadowOrigin, frame.MacroShadowAxes,
        frame.MacroShadowTexture, terrainVis, macroVis);
    if (terrainVis <= 0.001) return ray;
    float cloudShadow = macroVis * EvaluateCloudShadow(
        hit.WorldPos, ray.Direction, frame.CloudShadowInfo.xy, frame.CloudShadowInfo.z,
        frame.CloudShadowInfo.w, frame.HorizonColor.w, frame.CloudShadowContrast);
    ray.Radiance = brdf * sunRadiance * cloudShadow;
    return ray;
}

uint RtHitSeed(float3 worldPos, uint frameIndex)
{
    uint h = asuint(worldPos.x) * 0x9E3779B9u ^ asuint(worldPos.y) * 0xC2B2AE35u ^ asuint(worldPos.z) * 0x85EBCA6Bu
        ^ frameIndex * 0x27D4EB2Fu;
    h ^= h >> 16u; h *= 0x7FEB352Du;
    h ^= h >> 15u; h *= 0x846CA68Bu;
    h ^= h >> 16u;
    return h;
}

// A new number for each light: stretching one over all of them runs out of bits, and ends in 0 / 0.
float RtHitRandom(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return float(((word >> 22u) ^ word) >> 8u) * (1.0 / 16777216.0);
}

// With Count 1, picks one of the point and spot lights that reach the hit, in proportion to what each would add unshadowed,
// and scales it up to stand for all of them (weighted reservoir sampling). Averaged over rays, that equals tracing to every
// light. With more it takes that many lights, those that add the most, for mirrors, where nothing averages the noise away.
// Each of them stands for itself only: if it stood for lights behind a wall too, it would be too bright.
void SampleRtHitLights<let Count : int>(
    RtHitSurface hit,
    RtHitFrame f,
    RtFrameData frame,
    StructuredBuffer<float4> lightBounds,
    StructuredBuffer<RtLightShade> lightShades,
    StructuredBuffer<uint> lightGrid,
    out RtShadowRay picked[Count])
{
    float weights[Count];
    for (int k = 0; k < Count; k++)
    {
        weights[k] = 0.0;
        picked[k].Radiance = float3(0.0);
        picked[k].Direction = float3(0.0, 1.0, 0.0);
        picked[k].TMax = 0.0;
    }

    // The 0.04 stands for the highlight, which a black surface has too.
    float frontAlbedo = RtLuminance(hit.Albedo) + 0.04;
    float backAlbedo = f.ThinTransmissive ? RtLuminance(hit.TransmissionAlbedo) : 0.0;
    uint random = RtHitSeed(hit.WorldPos, frame.RtFrameIndex);
    float weightSum = 0.0;

    uint2 square = uint2(int2(floor(hit.WorldPos.xz / RtLightGridMeters))) & (RtLightGridSize - 1u);
    uint cell = square.y * RtLightGridSize + square.x;
    uint end = lightGrid[cell + 1u];
    for (uint slot = lightGrid[cell]; slot < end; slot++)
    {
        uint i = lightGrid[RtLightGridHeader + slot];
        float4 bounds = lightBounds[i];
        float3 toLight = bounds.xyz - hit.WorldPos;
        float d2 = dot(toLight, toLight);
        float r2 = bounds.w * bounds.w;
        if (d2 >= r2 || d2 < 1e-6) continue;

        float dist = sqrt(d2);
        float3 L = toLight / dist;
        float nl = dot(f.N, L);
        RtLightShade shade = lightShades[i];
        float spot = saturate(dot(-L, shade.SpotDirScale.xyz) + shade.SpotDirScale.w);
        float window = saturate(1.0 - (d2 * d2) / (r2 * r2));
        float attenuation = (window * window * spot * spot) / (d2 + 1.0);
        RtShadowRay ray;
        ray.Radiance = shade.ColorIntensity.rgb * (shade.ColorIntensity.w * attenuation);
        ray.Direction = L;
        ray.TMax = dist - frame.RtLightSourceRadius;

        float weight = RtLuminance(ray.Radiance) * (nl > 0.0 ? frontAlbedo * nl : backAlbedo * -nl);
        if (weight <= 0.0) continue;
        if (Count == 1)
        {
            weightSum += weight;
            if (RtHitRandom(random) * weightSum < weight)
            {
                weights[0] = weight;
                picked[0] = ray;
            }
            continue;
        }
        for (int k = 0; k < Count; k++)
        {
            if (weight <= weights[k]) continue;
            float otherWeight = weights[k];
            RtShadowRay other = picked[k];
            weights[k] = weight;
            picked[k] = ray;
            weight = otherWeight;
            ray = other;
        }
    }

    for (int k = 0; k < Count; k++)
    {
        if (weights[k] <= 0.0) break;
        picked[k].Radiance *= (Count == 1 ? weightSum / weights[k] : 1.0) * EvalRtHitBrdf(hit, f, picked[k].Direction);
    }
}

// All rays go through one trace, as every inlined copy of it makes the shader larger and slower.
float3 TraceRtShadowRays<let Count : int>(
    RtHitSurface hit,
    RtHitFrame f,
    RtShadowRay sun,
    RtShadowRay lights[Count],
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials)
{
    float3 radiance = float3(0.0);
    [loop]
    for (int i = 0; i <= Count; i++)
    {
        RtShadowRay ray = sun;
        if (i > 0) ray = lights[Count == 1 ? 0 : i - 1];
        if (all(ray.Radiance <= 0.0)) continue;
        float side = dot(f.N, ray.Direction) > 0.0 ? 0.025 : -0.025;
        radiance += ray.Radiance * TraceRtVisibility(
            tlas, records, recordCount, materials,
            hit.WorldPos + f.GeoN * side, ray.Direction, 0.005, ray.TMax, RtShadowMask);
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
    StructuredBuffer<RtLightShade> lightShades,
    StructuredBuffer<uint> lightGrid)
{
    RtHitFrame f = MakeRtHitFrame(hit, rayDir);
    RtShadowRay sun = SampleRtHitSun(hit, f, frame);
    RtShadowRay light[1];
    SampleRtHitLights<1>(hit, f, frame, lightBounds, lightShades, lightGrid, light);
    return hit.Emissive + TraceRtShadowRays<1>(hit, f, sun, light, tlas, records, recordCount, materials);
}

// Evaluates direct outgoing radiance at a real-time RTGI bounce hit using the 4-cascade ShadowMap
// for sun visibility (with automatic fallback to TraceRtVisibility outside the cascades).
// Pass a specialization constant as useShadowMap, so that a pipeline holds only the sun shadows it uses. Lights is the
// Count of SampleRtHitLights.
public float3 EvaluateDirectHitRadianceWithShadowMap<let Lights : int>(
    RtHitSurface hit,
    float3 rayDir,
    RtFrameData frame,
    RaytracingAccelerationStructure tlas,
    StructuredBuffer<RtGeometryRecord> records,
    uint recordCount,
    StructuredBuffer<RtMaterialRecord> materials,
    StructuredBuffer<float4> lightBounds,
    StructuredBuffer<RtLightShade> lightShades,
    StructuredBuffer<uint> lightGrid,
    Sampler2DArrayShadow shadowMap,
    bool useShadowMap)
{
    RtHitFrame f = MakeRtHitFrame(hit, rayDir);
    RtShadowRay sun = SampleRtHitSun(hit, f, frame);
    RtShadowRay lights[Lights];
    SampleRtHitLights<Lights>(hit, f, frame, lightBounds, lightShades, lightGrid, lights);

    float3 radiance = hit.Emissive;
    // Static rest-pose RT tree archetypes must not sample wind-swaying rasterized shadow cascades,
    // which otherwise modulate bounce illumination on the ~2.26 s wind sway cycle.
    if (useShadowMap && !RtIsTree(hit.Kind) && any(sun.Radiance > 0.0))
    {
        // Push toward the sun so thin leaf cards don't self-shadow in the shadow map.
        float3 samplePos = dot(f.N, sun.Direction) > 0.0
            ? hit.WorldPos + f.GeoN * 0.06 + sun.Direction * 0.04
            : hit.WorldPos + sun.Direction * 0.14;
        float sunVis;
        if (TrySampleRtShadowMap(shadowMap, frame, samplePos, sunVis))
        {
            radiance += sun.Radiance * sunVis;
            sun.Radiance = float3(0.0);
        }
    }
    return radiance + TraceRtShadowRays<Lights>(hit, f, sun, lights, tlas, records, recordCount, materials);
}
