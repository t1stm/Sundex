// Metallic-roughness shading as glTF defines it, lit by the sun with cascaded shadows, the clustered point
// lights, and a sky and ground ambient term.
module r3d_lighting;

import sundex_bindless;
import r3d_common;
import r3d_atmosphere;
import r3d_rt_cache_common;
import r3d_rt_gather_common;
import r3d_macro_shadow;

public struct LightShade
{
    public float4 ColorIntensity; // rgb color, intensity
    public float4 SpotDirScale;   // xyz = unitDir * scale, w = offset; (0,0,0,1) for point light
};

[[vk::binding(3, 0)]] public StructuredBuffer<float4> LightBounds;      // xyz position, radius
[[vk::binding(4, 0)]] public StructuredBuffer<LightShade> LightShades;  // color/intensity + spot cone
[[vk::binding(5, 0)]] public StructuredBuffer<uint> ClusterCounts;
[[vk::binding(6, 0)]] public StructuredBuffer<uint> ClusterIndices;
[[vk::binding(7, 0)]] public Sampler2DArrayShadow ShadowMap;

static const float Pi = 3.14159265;

public struct Surface
{
    public float3 BaseColor;
    public float Alpha;
    public float3 Normal;
    public float Metallic;
    public float Roughness;
    public float3 Emissive;
};

public struct DirectSurfaceLighting
{
    public float3 SpecularNormal;
    public float SpecularRoughness; // Zero uses the surface normal and roughness.
    public float3 SunTransmission; // Transmitted radiance per unit of incident sunlight.
    public float SpecularDim; // 0 keeps the whole reflection of a light, 1 none of it.
};

// Reads the material's textures for a point with the given interpolated vertex data.
public Surface LoadSurface(MaterialRecord mat, float2 uv, float3 normal, float4 tangent)
{
    Surface s;
    float4 baseColor = mat.BaseColorFactor;
    if (mat.BaseColorTex != NoTexture) baseColor *= SampleBindless(mat.BaseColorTex, uv);
    s.BaseColor = baseColor.rgb;
    s.Alpha = baseColor.a;

    s.Roughness = mat.EmissiveAndRoughness.w;
    s.Metallic = mat.MetallicFactor;
    if (mat.MrTex != NoTexture)
    {
        float4 mr = SampleBindless(mat.MrTex, uv);
        s.Roughness *= mr.g;
        s.Metallic *= mr.b;
    }
    s.Roughness = clamp(s.Roughness, 0.045, 1.0);
    s.Metallic = saturate(s.Metallic);

    s.Normal = SimpleShading ? normalize(normal) : MappedNormal(mat, uv, normal, tangent);

    s.Emissive = mat.EmissiveAndRoughness.xyz;
    if (mat.EmissiveTex != NoTexture) s.Emissive *= SampleBindless(mat.EmissiveTex, uv).rgb;
    return s;
}

float DistributionGgx(float nh, float a)
{
    float a2 = a * a;
    float f = (nh * a2 - nh) * nh + 1.0;
    return a2 / (Pi * f * f);
}

float VisibilitySmithGgx(float nv, float nl, float a)
{
    float a2 = a * a;
    float gv = nl * sqrt((nv - nv * a2) * nv + a2);
    float gl = nv * sqrt((nl - nl * a2) * nl + a2);
    return 0.5 / max(gv + gl, 1e-5);
}

float3 FresnelSchlick(float3 f0, float vh)
{
    return f0 + (1.0 - f0) * pow(1.0 - vh, 5.0);
}

// Geometric specular anti-aliasing (Tokuyoshi and Kaplanyan): normal variance across the pixel quad.
// Uses screen derivatives, so call it from uniform control flow.
float GeometricSpecularAaVariance(float3 n)
{
    float3 dndu = ddx(n);
    float3 dndv = ddy(n);
    float variance = 0.25 * (dot(dndu, dndu) + dot(dndv, dndv));
    return min(variance, 0.18);
}

// Outgoing radiance toward v for light arriving from l with the given radiance.
float3 Brdf(Surface s, float3 v, float3 l, float3 radiance, DirectSurfaceLighting direct,
    float specAaVariance)
{
    bool separateSpecular = direct.SpecularRoughness > 0.0;
    float3 specNormal = separateSpecular ? direct.SpecularNormal : s.Normal;
    float roughness = separateSpecular ? direct.SpecularRoughness : s.Roughness;
    float nl = saturate(dot(s.Normal, l));
    float specNl = separateSpecular ? saturate(dot(specNormal, l)) : nl;
    if (max(nl, specNl) <= 0.0) return 0.0;
    if (SimpleShading) return radiance * s.BaseColor * ((1.0 - s.Metallic) * nl / Pi);

    float3 h = v + l;
    h *= rsqrt(max(dot(h, h), 1e-8));
    float vh = saturate(dot(v, h));
    float3 f0 = lerp(float3(0.04), s.BaseColor, s.Metallic);
    float3 f = FresnelSchlick(f0, vh);
    float3 diffuse = (1.0 - f) * (1.0 - s.Metallic) * s.BaseColor / Pi;
    float nv = max(dot(specNormal, v), 1e-4);
    float nh = saturate(dot(specNormal, h));
    float a = roughness * roughness;
    a = sqrt(saturate(a * a + specAaVariance));
    float3 specular = DistributionGgx(nh, a) * VisibilitySmithGgx(nv, specNl, a) * f;
    // Bounds fireflies on flat sub-pixel geometry, where the derivatives see no normal variance.
    // specNl equals nl without a separate specular normal.
    float3 specContrib = min(specular * specNl, float3(0.5)) * (1.0 - direct.SpecularDim);
    return (diffuse * nl + specContrib) * radiance;
}

static const uint LastSunCascade = 3u;
static const float ShadowUvMargin = 0.01;

float2 ShadowUv(float3 shadowClip)
{
    return float2(shadowClip.x * 0.5 + 0.5, 0.5 - shadowClip.y * 0.5);
}

bool ContainsShadowReceiver(float2 uv, float depth)
{
    return all(uv > ShadowUvMargin) && all(uv < 1.0 - ShadowUvMargin) && depth > 0.0 && depth < 1.0;
}

float LastCascadeWeight(float3 shadowClip)
{
    float2 xy = abs(shadowClip.xy) / (1.0 - 2.0 * ShadowUvMargin);
    float z = abs(shadowClip.z * 2.0 - 1.0);
    float edge = max(max(xy.x, xy.y), z);
    return 1.0 - smoothstep(1.0 - Frame.LastCascadeFadeFraction, 1.0, edge);
}

public float DistantSunWeight(float3 worldPos)
{
    float3 shadowClip = mul(float4(worldPos, 1.0), Frame.CascadeVP[LastSunCascade]).xyz;
    if (Frame.LastCascadeFadeFraction <= 0.0)
        return ContainsShadowReceiver(ShadowUv(shadowClip), shadowClip.z) ? 0.0 : 1.0;
    return 1.0 - LastCascadeWeight(shadowClip);
}

// 32x32 texel tiles of each 2048-texel cascade (ShadowCascades.Resolution), side by side in Frame.ShadowTilesTexture.
static const uint ShadowTilesPerSide = 64u;

// 1 when every caster depth the filter around uv can read passes the comparison for references between referenceLo
// and referenceHi, 0 when none does, and -1 when the filter has to decide. After s&box's shadow tiles (MIT).
float ShadowTileVisibility(float2 uv, uint cascade, float referenceLo, float referenceHi)
{
    if (Frame.ShadowTilesTexture == 0u) return -1.0;
    uint2 tile = min(uint2(uv * float(ShadowTilesPerSide)), ShadowTilesPerSide - 1u);
    float2 range = sxTextures[NonUniformResourceIndex(Frame.ShadowTilesTexture - 1u)]
        .Load(int3(int(cascade * ShadowTilesPerSide + tile.x), int(tile.y), 0)).xy;
    // The comparison passes where the reference is at least the stored depth (reversed-Z: nearer the light).
    if (referenceLo >= range.y) return 1.0;
    if (referenceHi < range.x) return 0.0;
    return -1.0;
}

float2 ReceiverPlaneDepthGradient(float3 worldNormal, float4x4 vp)
{
    float3 x = float3(vp[0][0], vp[1][0], vp[2][0]);
    float3 y = float3(vp[0][1], vp[1][1], vp[2][1]);
    float3 z = float3(vp[0][2], vp[1][2], vp[2][2]);
    float nz = dot(worldNormal, z);
    if (abs(nz) < 1e-5) return float2(0.0);
    float2 nxy = float2(dot(worldNormal, x) / dot(x, x), dot(worldNormal, y) / dot(y, y));
    return float2(-2.0, 2.0) * nxy * (dot(z, z) / nz);
}

// Select the first valid cascade. The last cascade blends into the caller's distant sun visibility.
float CascadeSunShadow(float3 worldPos, float3 receiverNormal, float2 fragPos, float distantVisibility)
{
    static const float GoldenAngle = 2.39996323;
    float ign = frac(52.9829189 * frac(dot(fragPos, float2(0.06711056, 0.00583715))));
    float baseAngle = ign * 6.2831853;
    const float filterRadius = 1.65;

    for (uint c = 0u; c < 4u; c++)
    {
        float4 sc = mul(float4(worldPos, 1.0), Frame.CascadeVP[c]);
        float2 uv = ShadowUv(sc.xyz);
        if (!ContainsShadowReceiver(uv, sc.z)) continue;

        float weight = c == LastSunCascade && Frame.LastCascadeFadeFraction > 0.0 ? LastCascadeWeight(sc.xyz) : 1.0;
        if (weight <= 0.0) return distantVisibility;

        if (SimpleShading)
            return lerp(distantVisibility, ShadowMap.SampleCmpLevelZero(float3(uv, float(c)), sc.z + Frame.CascadeBias[c]), weight);

        uint w, h, layers;
        ShadowMap.GetDimensions(w, h, layers);
        float2 texel = 1.0 / float2(w, h);
        float reference = sc.z + Frame.CascadeBias[c];
        bool planeBias = c == LastSunCascade && Frame.LastCascadePlaneBias > 0.0;
        float2 gradient = float2(0.0);
        float limit = 0.0;
        if (planeBias)
        {
            gradient = ReceiverPlaneDepthGradient(receiverNormal, Frame.CascadeVP[c]);
            limit = Frame.LastCascadePlaneBias;
            // The comparison sampler also filters between texel centers.
            reference += min(0.5 * dot(abs(gradient), texel), limit * 0.35);
        }
        // A tile whose casters are all behind the receiver, or all in front of it, settles the filter in one read.
        float lit = ShadowTileVisibility(uv, c, reference - limit, reference + limit) * 9.0;
        if (lit < 0.0 && planeBias)
        {
            lit = 0.0;
            [unroll]
            for (int k = 0; k < 9; k++)
            {
                float r = sqrt((float(k) + 0.5) * (1.0 / 9.0)) * filterRadius;
                float theta = float(k) * GoldenAngle + baseAngle;
                float2 offset = float2(cos(theta), sin(theta)) * (r * texel);
                float correction = clamp(dot(gradient, offset), -limit, limit);
                lit += ShadowMap.SampleCmpLevelZero(float3(uv + offset, float(c)), reference + correction);
            }
        }
        else if (lit < 0.0)
        {
            lit = 0.0;
            [unroll]
            for (int k = 0; k < 9; k++)
            {
                float r = sqrt((float(k) + 0.5) * (1.0 / 9.0)) * filterRadius;
                float theta = float(k) * GoldenAngle + baseAngle;
                float2 offset = float2(cos(theta), sin(theta)) * (r * texel);
                lit += ShadowMap.SampleCmpLevelZero(float3(uv + offset, float(c)), reference);
            }
        }
        return weight >= 1.0 ? lit * (1.0 / 9.0) : lerp(distantVisibility, lit * (1.0 / 9.0), weight);
    }
    return distantVisibility;
}

public float MacroSunVisibility(float3 worldPos)
{
    float terrainVis, macroVis;
    EvalMacroSunShadow(worldPos, Frame.MacroShadowOrigin, Frame.MacroShadowAxes, Frame.MacroShadowTexture,
        terrainVis, macroVis);
    return macroVis;
}

public float MacroSunCoverage(float3 worldPos)
{
    float2 uv;
    return MacroShadowCoverage(worldPos, Frame.MacroShadowOrigin, Frame.MacroShadowAxes, Frame.MacroShadowTexture, uv);
}

// Whether a fragment whose depth changes by depthWidth across the pixel is on the surface that has the given depth.
bool SameScreenSurface(float fragDepth, float depth, float depthWidth)
{
    return abs(fragDepth - depth) <= max(2.0 * depthWidth, 0.002 * depth);
}

// A screen-space term at this pixel, packed with the depth it was computed for (contact_shadows, gtao_denoise), for
// a fragment whose depth changes by depthWidth across the pixel; textureIndex is the bindless index plus one. With
// MSAA a pixel can hold several surfaces, and the term is one of them: the farthest for contact shadows, the nearest
// for ambient occlusion (screen_depth). Other fragments get 1, unless they are within reachMeters of it in view
// depth, for a term that changes slowly enough to share.
float PackedScreenTerm(uint textureIndex, float4 fragCoord, float depthWidth, float reachMeters = 0.0)
{
    if (textureIndex == 0u) return 1.0;
    uint packed = asuint(sxTextures[NonUniformResourceIndex(textureIndex - 1u)]
        .Load(int3(int2(fragCoord.xy), 0)).r);
    float depth = asfloat(packed & ~0xFFu);
    float near = Frame.CameraPosNear.w;
    bool same = SameScreenSurface(fragCoord.z, depth, depthWidth)
        || abs(near / max(fragCoord.z, 1e-20) - near / max(depth, 1e-20)) <= reachMeters;
    return same ? float(packed & 0xFFu) * (1.0 / 255.0) : 1.0;
}

public float SunShadow(float3 worldPos, float3 receiverNormal, float2 fragPos, float distantVisibility, float contact)
{
    float macroVis = MacroSunVisibility(worldPos);
    if (macroVis <= 0.0) return 0.0;
    return macroVis * contact * CascadeSunShadow(worldPos, receiverNormal, fragPos, distantVisibility);
}

public uint ClusterIndex(float2 fragCoord, float viewDepth)
{
    uint x = min(uint(fragCoord.x / Frame.ScreenProj.x * float(ClusterX)), ClusterX - 1u);
    uint y = min(uint(fragCoord.y / Frame.ScreenProj.y * float(ClusterY)), ClusterY - 1u);
    float slice = log(max(viewDepth, Frame.CameraPosNear.w) / Frame.CameraPosNear.w) * Frame.Cluster.y * float(ClusterZ);
    uint z = min(uint(max(slice, 0.0)), ClusterZ - 1u);
    return x + y * ClusterX + z * ClusterX * ClusterY;
}

public static const uint ShadowedLights = 32u; // bits per pixel in r3d_rt_light_shadows and light_shadows
static const uint LightShadowTaps = 5u;
static const float LightShadowReach = 0.5; // meters of view depth
static const int2 LightShadowOffsets[LightShadowTaps] = { int2(0, 0), int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
static const int2 LightShadowDiagonals[LightShadowTaps] = { int2(0, 0), int2(-1, -1), int2(1, -1), int2(-1, 1), int2(1, 1) };

// The point and spot lights' shadow bits around a fragment, traced or from shadow maps (light_shadows).
struct LightShadows
{
    uint Bits[LightShadowTaps];
    uint Count;
    float Fade; // 1 past the distance they reach
};

// Takes the pixel and its neighbours where they hold the fragment's surface: that smooths the shadows' edges, and gives
// an MSAA edge fragment its own surface's shadows when the pixel's are another's. When only a checkerboard is traced, a
// traced pixel's traced neighbours are the diagonal ones, and any other pixel has the four next to it. A fragment that
// isn't in the depth prepass, like a fallen leaf, takes the nearest surface's within LightShadowReach. The bits follow
// one cluster's light list, which cluster is set to.
LightShadows GatherLightShadows(float3 worldPos, float4 fragCoord, float depthWidth, inout uint cluster)
{
    LightShadows s;
    s.Count = 0u;
    s.Fade = smoothstep(Frame.LightShadowFadeStart, Frame.LightShadowFadeEnd, length(worldPos - Frame.CameraPosNear.xyz));
    if (Frame.LightShadowsAddr == 0ull || s.Fade >= 1.0) return s;
    uint2* shadows = (uint2*)Frame.LightShadowsAddr;
    int2 size = int2(Frame.ScreenProj.xy);
    float viewDepth = Frame.CameraPosNear.w / max(fragCoord.z, 1e-7);
    float nearest = LightShadowReach;
    uint nearestBits = 0u, nearestCluster = 0u;
    int2 center = int2(fragCoord.xy);
    bool checkerboard = Frame.Counts.z > 1u;
    bool traced = !checkerboard || ((center.x + center.y) & 1) == 0;
    for (uint t = traced ? 0u : 1u; t < (SimpleShading ? (traced ? 1u : 2u) : LightShadowTaps); t++)
    {
        int2 px = center + (checkerboard && traced ? LightShadowDiagonals[t] : LightShadowOffsets[t]);
        if (any(px < 0) || any(px >= size)) continue;
        uint2 shadow = shadows[px.y * size.x + px.x];
        float depth = asfloat(shadow.y);
        float tapDepth = Frame.CameraPosNear.w / max(depth, 1e-7);
        uint tapCluster = ClusterIndex(float2(px) + 0.5, tapDepth);
        if (!SameScreenSurface(fragCoord.z, depth, depthWidth))
        {
            if (abs(tapDepth - viewDepth) >= nearest) continue;
            nearest = abs(tapDepth - viewDepth);
            nearestBits = shadow.x;
            nearestCluster = tapCluster;
            continue;
        }
        if (s.Count == 0u) cluster = tapCluster;
        else if (tapCluster != cluster) continue;
        s.Bits[s.Count++] = shadow.x;
    }
    if (s.Count == 0u && nearest < LightShadowReach)
    {
        s.Bits[s.Count++] = nearestBits;
        cluster = nearestCluster;
    }
    return s;
}

// How much of the light at this place in the cluster's list gets through, from 0 to 1.
float LightVisibility(LightShadows s, uint light)
{
    if (s.Count == 0u || light >= ShadowedLights) return 1.0;
    uint lit = 0u;
    for (uint t = 0u; t < s.Count; t++) lit += (s.Bits[t] >> light) & 1u;
    return lerp(float(lit) / float(s.Count), 1.0, s.Fade);
}

public struct DecalRecord
{
    public float4x4 InvModel;
    public uint AlbedoTex;
    public uint NormalTex;
    public uint OrmTex;
    public uint FlagsAndLayer;
    public float4 TintAndOpacity;
};

public struct ProbeRecord
{
    public float4x4 InvTransform;
    public float4 PositionAndBlend;
    public float4 HalfExtentsAndIntensity;
    public uint SpecularCubeIdx;
    public uint MaxMip;
    public uint Flags;
    public uint Priority;
    public float4 Sh0;
    public float4 Sh1;
    public float4 Sh2;
    public float4 Sh3;
    public float4 Sh4;
    public float4 Sh5;
    public float4 Sh6;
};

static const uint DecalAffectAlbedo    = 1u << 16u;
static const uint DecalAffectNormal    = 1u << 17u;
static const uint DecalAffectRoughness = 1u << 18u;
static const uint DecalAffectEmissive  = 1u << 19u;
static const uint DecalAffectMetallic  = 1u << 20u;

static const uint ProbeFlagHasSh       = 1u << 0u;
static const uint ProbeFlagHasSpecular = 1u << 1u;
static const uint ProbeFlagIsSphere    = 1u << 2u;

// False in the pipelines for scenes without light probes (LitPipeline.cs).
[SpecializationConstant] const bool LightProbes = true;

// Evaluates clustered projected OBB decals on a surface using analytic world-space derivatives for crisp mips.
public void ApplyClusteredDecals(inout Surface s, float3 worldPos, float4 fragCoord, float3 dpdxW, float3 dpdyW)
{
    if (Frame.DecalTableAddr == 0ull || Frame.DecalProbeCounts.x == 0u ||
        Frame.DecalClusterCountsAddr == 0ull || Frame.DecalClusterIndicesAddr == 0ull)
        return;

    float viewDepth = Frame.CameraPosNear.w / max(fragCoord.z, 1e-7);
    uint cluster = ClusterIndex(fragCoord.xy, viewDepth);
    uint* counts = (uint*)Frame.DecalClusterCountsAddr;
    uint count = min(counts[cluster], MaxDecalsPerCluster);
    if (count == 0u) return;

    uint* indices = (uint*)Frame.DecalClusterIndicesAddr;
    DecalRecord* decals = (DecalRecord*)Frame.DecalTableAddr;
    float3 baseGeoNormal = s.Normal;

    for (uint i = 0u; i < count; i++)
    {
        uint decalIdx = indices[cluster * MaxDecalsPerCluster + i];
        DecalRecord d = decals[decalIdx];
        float3 localP = mul(float4(worldPos, 1.0), d.InvModel).xyz;
        if (any(abs(localP) > 0.5)) continue;

        float2 uv = localP.xz + 0.5;
        float3 dLocalDx = mul(float4(dpdxW, 0.0), d.InvModel).xyz;
        float3 dLocalDy = mul(float4(dpdyW, 0.0), d.InvModel).xyz;
        float2 dUvDx = dLocalDx.xz;
        float2 dUvDy = dLocalDy.xz;

        float yFade = 1.0 - smoothstep(0.35, 0.5, abs(localP.y));
        float3 projUp = normalize(float3(d.InvModel[0][1], d.InvModel[1][1], d.InvModel[2][1]));
        float cosThresh = float((d.FlagsAndLayer >> 8u) & 0xFFu) * (1.0 / 255.0);
        float angleFade = smoothstep(cosThresh, min(cosThresh + 0.25, 1.0), dot(baseGeoNormal, projUp));

        float4 albedoSample = float4(1.0, 1.0, 1.0, 1.0);
        if (d.AlbedoTex != NoTexture)
        {
            albedoSample = sxTextures[NonUniformResourceIndex(d.AlbedoTex - 1u)]
                .SampleGrad(sxSamplers[1u], uv, dUvDx, dUvDy);
        }

        float alpha = saturate(d.TintAndOpacity.a * albedoSample.a * yFade * angleFade);
        if (alpha <= 0.001) continue;

        if ((d.FlagsAndLayer & DecalAffectAlbedo) != 0u)
            s.BaseColor = lerp(s.BaseColor, albedoSample.rgb * d.TintAndOpacity.rgb, alpha);

        if ((d.FlagsAndLayer & DecalAffectEmissive) != 0u)
            s.Emissive += albedoSample.rgb * d.TintAndOpacity.rgb * alpha;

        if ((d.FlagsAndLayer & DecalAffectNormal) != 0u && d.NormalTex != NoTexture)
        {
            float2 nxy = sxTextures[NonUniformResourceIndex(d.NormalTex - 1u)]
                .SampleGrad(sxSamplers[1u], uv, dUvDx, dUvDy).xy * 2.0 - 1.0;
            float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));
            float3 dT = normalize(float3(d.InvModel[0][0], d.InvModel[1][0], d.InvModel[2][0]));
            float3 dB = normalize(float3(d.InvModel[0][2], d.InvModel[1][2], d.InvModel[2][2]));
            // Reorient decal tangent frame to the receiving surface normal.
            float3 nSurf = s.Normal;
            float3 tOrtho = normalize(dT - nSurf * dot(dT, nSurf));
            float3 bOrtho = cross(nSurf, tOrtho);
            if (dot(bOrtho, dB) < 0.0) bOrtho = -bOrtho;
            float3 decalN = normalize(tOrtho * nxy.x + bOrtho * nxy.y + nSurf * nz);
            s.Normal = normalize(lerp(s.Normal, decalN, alpha));
        }

        if (((d.FlagsAndLayer & (DecalAffectRoughness | DecalAffectMetallic)) != 0u) && d.OrmTex != NoTexture)
        {
            float4 orm = sxTextures[NonUniformResourceIndex(d.OrmTex - 1u)]
                .SampleGrad(sxSamplers[1u], uv, dUvDx, dUvDy);
            if ((d.FlagsAndLayer & DecalAffectRoughness) != 0u)
                s.Roughness = lerp(s.Roughness, clamp(orm.g, 0.04, 1.0), alpha);
            if ((d.FlagsAndLayer & DecalAffectMetallic) != 0u)
                s.Metallic = lerp(s.Metallic, saturate(orm.b), alpha);
        }
    }
}

float3 EvaluateProbeSh(ProbeRecord p, float3 n)
{
    float3 c0 = p.Sh0.xyz;
    float3 c1 = float3(p.Sh0.w, p.Sh1.xy);
    float3 c2 = float3(p.Sh1.zw, p.Sh2.x);
    float3 c3 = p.Sh2.yzw;
    float3 c4 = p.Sh3.xyz;
    float3 c5 = float3(p.Sh3.w, p.Sh4.xy);
    float3 c6 = float3(p.Sh4.zw, p.Sh5.x);
    float3 c7 = p.Sh5.yzw;
    float3 c8 = p.Sh6.xyz;

    float3 res =
        c0 * 0.282095 +
        c1 * (0.488603 * n.y) +
        c2 * (0.488603 * n.z) +
        c3 * (0.488603 * n.x) +
        c4 * (1.092548 * n.x * n.y) +
        c5 * (1.092548 * n.y * n.z) +
        c6 * (0.315392 * (3.0 * n.z * n.z - 1.0)) +
        c7 * (1.092548 * n.x * n.z) +
        c8 * (0.546274 * (n.x * n.x - n.y * n.y));
    return max(res, float3(0.0));
}

void SampleClusteredProbes(
    float3 worldPos,
    float3 N,
    float3 V,
    float roughness,
    uint cluster,
    out float diffuseWeight,
    out float3 diffuseIrradianceOverPi,
    out float specWeight,
    out float3 specRadiance)
{
    diffuseWeight = 0.0;
    diffuseIrradianceOverPi = float3(0.0);
    specWeight = 0.0;
    specRadiance = float3(0.0);

    if (!LightProbes || Frame.ProbeTableAddr == 0ull || Frame.DecalProbeCounts.y == 0u ||
        Frame.ProbeClusterCountsAddr == 0ull || Frame.ProbeClusterIndicesAddr == 0ull)
        return;

    uint* counts = (uint*)Frame.ProbeClusterCountsAddr;
    uint count = min(counts[cluster], MaxProbesPerCluster);
    if (count == 0u) return;

    uint* indices = (uint*)Frame.ProbeClusterIndicesAddr;
    ProbeRecord* probes = (ProbeRecord*)Frame.ProbeTableAddr;

    float3 R = reflect(-V, N);
    float remainDiff = 1.0;
    float remainSpec = 1.0;
    uint evaluated = 0u;

    // Probes are pre-sorted by priority descending on CPU; blend up to top 2 overlapping probes.
    for (uint i = 0u; i < count && evaluated < 2u; i++)
    {
        ProbeRecord p = probes[indices[cluster * MaxProbesPerCluster + i]];
        float3 localP = mul(float4(worldPos, 1.0), p.InvTransform).xyz;
        float blendDist = max(p.PositionAndBlend.w, 0.01);
        float w = 0.0;
        if ((p.Flags & ProbeFlagIsSphere) != 0u)
        {
            float rLocal = length(localP);
            if (rLocal >= 0.5) continue;
            float maxHalf = max(p.HalfExtentsAndIntensity.x, max(p.HalfExtentsAndIntensity.y, p.HalfExtentsAndIntensity.z));
            float distToEdge = (0.5 - rLocal) * (2.0 * maxHalf);
            w = smoothstep(0.0, blendDist, distToEdge);
        }
        else
        {
            float3 a = abs(localP);
            if (any(a >= 0.5)) continue;
            float3 distVec = (0.5 - a) * (2.0 * p.HalfExtentsAndIntensity.xyz);
            float distToEdge = min(distVec.x, min(distVec.y, distVec.z));
            w = smoothstep(0.0, blendDist, distToEdge);
        }
        if (w <= 0.001) continue;

        float intensity = p.HalfExtentsAndIntensity.w;
        evaluated++;

        if ((p.Flags & ProbeFlagHasSh) != 0u && remainDiff > 0.001)
        {
            float contrib = w * remainDiff;
            diffuseIrradianceOverPi += EvaluateProbeSh(p, N) * intensity * contrib;
            diffuseWeight += contrib;
            remainDiff = max(0.0, remainDiff - contrib);
        }

        if ((p.Flags & ProbeFlagHasSpecular) != 0u && p.SpecularCubeIdx != NoTexture && remainSpec > 0.001)
        {
            // Parallax-correct reflection ray against the probe OBB in probe-local space.
            // Because InvTransform is affine, scalar t in local space equals world-space ray t.
            float3 localR = mul(float4(R, 0.0), p.InvTransform).xyz;
            float3 safeR = select(abs(localR) > 1e-6, localR, float3(1e-6));
            float3 invR = 1.0 / safeR;
            float3 t0 = (-0.5 - localP) * invR;
            float3 t1 = (0.5 - localP) * invR;
            float3 tmax = max(t0, t1);
            float tHit = max(min(tmax.x, min(tmax.y, tmax.z)), 0.0);
            float3 worldHit = worldPos + R * tHit;
            float3 correctedR = normalize(worldHit - p.PositionAndBlend.xyz);

            float mip = roughness * float(p.MaxMip);
            float3 cubeSample = sxCubes[NonUniformResourceIndex(p.SpecularCubeIdx - 1u)]
                .SampleLevel(sxSamplers[1u], correctedR, mip).rgb * intensity;
            float contrib = w * remainSpec;
            specRadiance += cubeSample * contrib;
            specWeight += contrib;
            remainSpec = max(0.0, remainSpec - contrib);
        }
    }

    if (diffuseWeight > 0.001) diffuseIrradianceOverPi /= diffuseWeight;
    if (specWeight > 0.001) specRadiance /= specWeight;
}

// Samples the Phase 5 world-space spatial-hash radiance cache via BDA (cosine-weighted incoming radiance E/Pi).
// Uses smooth 2D tangent-plane bilinear filtering (with automatic empty-corner renormalization) to eliminate
// voxel grid seams and stipple noise without crossing thin surfaces, falling back cleanly across LOD rings
// and past 95-125 m to the existing hemisphere ambient.
// Without filtered it reads one cell instead of four, for small or noisy surfaces where the cells' edges don't show.
public float3 SampleGlobalIndirectDiffuse(float3 worldPos, float3 normal, float2 fragPos, float3 fallbackAmbient,
    bool filtered = true)
{
    if ((Frame.RtGiFlags & 1u) == 0u ||
        Frame.RtCacheKeyLoAddr == 0ull ||
        Frame.RtCacheKeyHiAddr == 0ull ||
        Frame.RtCacheCellAddr == 0ull)
    {
        return fallbackAmbient;
    }

    float dist = length(worldPos - Frame.CameraPosNear.xyz);
    float fadeOut = 1.0 - smoothstep(RT_CACHE_FADE_START, RT_CACHE_FADE_END, dist);
    if (fadeOut <= 0.001)
        return fallbackAmbient;

    uint lod = RtCacheComputeLod(dist);
    float3 cacheRad;
    uint slot;
    bool found;
    if (filtered)
    {
        float ign0 = frac(52.9829189 * frac(dot(fragPos, float2(0.06711056, 0.00583715))));
        float ign1 = frac(52.9829189 * frac(dot(fragPos + float2(5.588238, 17.1319), float2(0.06711056, 0.00583715))));
        found = RtCacheSampleTangentBilinearBda(
            Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod, float2(ign0, ign1), cacheRad);

        // The next cells are twice as large, which would show as a line.
        float nextWeight = found ? RtCacheNextLodWeight(dist, lod) : 0.0;
        float3 nextRad;
        if (nextWeight > 0.0 && RtCacheSampleTangentBilinearBda(
                Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
                worldPos, normal, lod + 1u, float2(ign0, ign1), nextRad))
            cacheRad = lerp(cacheRad, nextRad, nextWeight);
    }
    else
    {
        found = RtCacheProbeBda(
            Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod, cacheRad, slot);
    }

    if (!found && lod < RT_CACHE_MAX_LOD)
    {
        found = RtCacheProbeBda(
            Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod + 1u, cacheRad, slot);
    }

    if (!found && lod > 0u)
    {
        found = RtCacheProbeBda(
            Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod - 1u, cacheRad, slot);
    }

    if (!found)
        return fallbackAmbient;

    return lerp(fallbackAmbient, cacheRad, fadeOut);
}

// ShadingView's debug terms, in linear light: the tonemap pass only encodes them for the display.
float3 DebugShading(uint view, Surface s, float3 worldPos)
{
    switch (view)
    {
    case 1u: return s.BaseColor;
    // Encoded values shown as they are, so undo the display encoding to come.
    case 2u: return pow(s.Normal * 0.5 + 0.5, 2.2);
    case 3u: return pow(s.Roughness, 2.2);
    default:
        static const float3 tints[4] = { float3(1.0, 0.2, 0.2), float3(0.2, 1.0, 0.2), float3(0.25, 0.4, 1.0), float3(1.0, 0.9, 0.2) };
        float shade = 0.25 + 0.75 * dot(s.BaseColor, float3(0.2126, 0.7152, 0.0722));
        for (uint c = 0u; c < 4u; c++)
        {
            float4 sc = mul(float4(worldPos, 1.0), Frame.CascadeVP[c]);
            if (ContainsShadowReceiver(ShadowUv(sc.xyz), sc.z)) return tints[c] * shade;
        }
        return float3(0.3) * shade;
    }
}

// What rays found a smooth opaque surface to reflect (r3d_rt_reflections), and how much of its reflection that is.
float4 TracedReflection(Surface s, float4 fragCoord)
{
    float weight = Frame.DecalProbeCounts.z != 0u ? MirrorWeight(s.Roughness) : 0.0;
    if (weight <= 0.0) return float4(0.0);
    int3 pixel = int3(int2(fragCoord.xy), 0);
    float4 traced = sxTextures[NonUniformResourceIndex(Frame.DecalProbeCounts.z - 1u)].Load(pixel);
    // Under MSAA a pixel's normal can be a mix of several surfaces', which reflects none of them.
    float3 tracedNormal = sxTextures[NonUniformResourceIndex(Frame.RtNormalRoughnessTex)].Load(pixel).xyz;
    return float4(traced.rgb, weight * traced.a * smoothstep(0.9, 0.98, dot(tracedNormal, s.Normal)));
}

// Lit color of a surface point. reflection replaces what the surface shows of the light around it, by its w. fragCoord is SV_Position: pixel position and reversed-Z depth.
public float3 ShadeWithDirectLighting(Surface s, float3 worldPos, float4 fragCoord,
    float3 v, float3 sunL, DirectSurfaceLighting direct, float materialOcclusion, float lightScale = 1.0,
    float sunVisibility = 1.0, float distantSunVisibility = 1.0, float3 giOffset = float3(0.0), float4 reflection = float4(0.0))
{
    if (Frame.Counts.y != 0u) return DebugShading(Frame.Counts.y, s, worldPos);
    float3 aaNormal = direct.SpecularRoughness > 0.0 ? direct.SpecularNormal : s.Normal;
    float specAaVariance = SimpleShading ? 0.0 : GeometricSpecularAaVariance(aaNormal);
    float3 color = 0.0;
    float3 receiverNormal = s.Normal;
    if (!SimpleShading && Frame.LastCascadePlaneBias > 0.0)
    {
        float3 planeNormal = cross(ddx(worldPos), ddy(worldPos));
        float normalLengthSq = dot(planeNormal, planeNormal);
        if (normalLengthSq > 1e-12) receiverNormal = planeNormal * rsqrt(normalLengthSq);
    }
    float contact = 1.0;
    float ambientOcclusion = materialOcclusion;
    // Frame.* is uniform across the quad, so taking fwidth inside this guard stays in uniform control flow.
    float depthWidth = 0.0;
    if ((Frame.ContactShadowTexture | Frame.AmbientOcclusionTexture) != 0u || Frame.LightShadowsAddr != 0ull)
    {
        depthWidth = fwidth(fragCoord.z);
        contact = PackedScreenTerm(Frame.ContactShadowTexture, fragCoord, depthWidth);
        ambientOcclusion = min(materialOcclusion,
            PackedScreenTerm(Frame.AmbientOcclusionTexture, fragCoord, depthWidth, Frame.AmbientOcclusionReach));
    }

    if (dot(s.Normal, sunL) > 0.0 ||
        (direct.SpecularRoughness > 0.0 && dot(direct.SpecularNormal, sunL) > 0.0) ||
        any(direct.SunTransmission > 0.0))
    {
        float cloudShadow = SimpleShading ? 1.0 : EvaluateCloudShadow(
            worldPos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
            Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);
        float3 sunRadiance = Frame.SunColor.rgb * Frame.SunDirIntensity.w;
        color += (Brdf(s, v, sunL, sunRadiance, direct, specAaVariance) + sunRadiance * direct.SunTransmission)
            * (SunShadow(worldPos, receiverNormal, fragCoord.xy, distantSunVisibility, contact) * cloudShadow * sunVisibility);
    }

    // Reversed-Z with an infinite far plane: depth = near / view depth.
    float viewDepth = Frame.CameraPosNear.w / max(fragCoord.z, 1e-7);
    uint cluster = ClusterIndex(fragCoord.xy, viewDepth);
    uint lightCluster = cluster;
    LightShadows shadows = GatherLightShadows(worldPos, fragCoord, depthWidth, lightCluster);
    uint count = min(ClusterCounts[lightCluster], MaxLightsPerCluster);
    for (uint i = 0u; i < count; i++)
    {
        float visibility = LightVisibility(shadows, i);
        if (visibility <= 0.0) continue;
        uint index = ClusterIndices[lightCluster * MaxLightsPerCluster + i];
        float4 bounds = LightBounds[index];
        float3 toLight = bounds.xyz - worldPos;
        float d2 = dot(toLight, toLight);
        float r = bounds.w;
        if (d2 >= r * r) continue;
        LightShade shade = LightShades[index];
        float3 l = toLight * rsqrt(max(d2, 1e-12));
        float spot = saturate(dot(-l, shade.SpotDirScale.xyz) + shade.SpotDirScale.w);
        if (spot <= 0.0) continue;
        // Inverse square, windowed to reach zero at the light's radius, modulated by spot cone.
        float window = saturate(1.0 - (d2 * d2) / (r * r * r * r));
        float attenuation = visibility * (window * window * spot * spot) / (d2 + 1.0);
        color += Brdf(s, v, l, shade.ColorIntensity.rgb * shade.ColorIntensity.w * attenuation, direct, specAaVariance);
    }

    float3 f0 = lerp(float3(0.04), s.BaseColor, s.Metallic);
    float skyFactor = s.Normal.y * 0.5 + 0.5;
    // Directional sky/ground ambient anisotropy: sunward sky + Mie horizon is brighter and warmer,
    // anti-solar sky is cooler. Gives shadowed/backlit cylinders 3D form and vertical normal maps relief.
    float sunUp = smoothstep(-0.05, 0.25, sunL.y);
    float sunWrap = dot(s.Normal, sunL) * 0.5 + 0.5;
    float3 skyDir = lerp(Frame.AmbientSky.rgb * float3(0.84, 0.90, 1.08),
                         Frame.AmbientSky.rgb * float3(1.18, 1.08, 0.94), sunWrap);
    float3 groundDir = Frame.AmbientGround.rgb * lerp(0.74, 1.20, sunWrap);
    float3 fallbackAmbient = lerp(groundDir, lerp(Frame.AmbientSky.rgb, skyDir, sunUp), skyFactor) * Frame.AmbientSky.w;

    // Clustered interior lighting probes: replace outdoor sky fallback ambient inside probe volumes
    // and provide parallax-corrected pre-filtered specular reflections.
    float probeDiffW, probeSpecW;
    float3 probeDiff, probeSpec;
    SampleClusteredProbes(worldPos, s.Normal, v, s.Roughness, cluster, probeDiffW, probeDiff, probeSpecW, probeSpec);
    if (probeDiffW > 0.001)
        fallbackAmbient = lerp(fallbackAmbient, probeDiff, probeDiffW);

    float3 indirectIrradianceOverPi;
    float fgWeight = 0.0;
    float3 fgGi = float3(0.0);
    if (!SimpleShading && (Frame.RtGiFlags & 2u) != 0u)
    {
        float dist = length(worldPos - Frame.CameraPosNear.xyz);
        float fgDistWeight = 1.0 - smoothstep(Frame.RtFgFadeStart, Frame.RtFgFadeEnd, dist);
        if (fgDistWeight > 0.001)
        {
            float2 screenUv = fragCoord.xy / Frame.ScreenProj.xy;
            float4 resolvedNr = sxTextures[NonUniformResourceIndex(Frame.RtNormalRoughnessTex)]
                .SampleLevel(sxSamplers[2u], screenUv, 0.0);
            float nrLenSq = dot(resolvedNr.rgb, resolvedNr.rgb);
            if (nrLenSq > 1e-4)
            {
                float nrLen = sqrt(nrLenSq);
                float3 resolvedN = resolvedNr.rgb / nrLen;
                float nDot = dot(s.Normal, resolvedN);
                // MSAA Halo Guard: on 4x MSAA silhouettes (partial sky coverage or divergent sub-sample normals),
                // smoothly blend to the Phase 5 world-space cache instead of haloing across geometry edges.
                float msaaWeight = smoothstep(0.35, 0.75, nDot) * smoothstep(0.55, 0.85, nrLen);
                float w = msaaWeight * fgDistWeight;
                if (w > 0.001)
                {
                    float3 sampledFg = sxTextures[NonUniformResourceIndex(Frame.RtIndirectGiTex)]
                        .Load(int3(int2(fragCoord.xy), 0)).rgb;
                    if (dot(sampledFg, float3(1.0)) > 1e-6 && !any(isnan(sampledFg)) && !any(isinf(sampledFg)))
                    {
                        fgGi = max(sampledFg, float3(0.0));
                        fgWeight = w;
                    }
                }
            }
        }
    }
    if (SimpleShading)
    {
        indirectIrradianceOverPi = fallbackAmbient;
    }
    else if (fgWeight >= 0.999)
    {
        indirectIrradianceOverPi = fgGi;
    }
    else
    {
        // Defer Phase 5 BDA cache probes to MSAA edge sub-samples and distances past RtFgFadeStart.
        // giOffset lets wind-swayed/shadow-biased foliage probe the cache at its rest-pose position (matching the static TLAS).
        float3 cacheIndirect = SampleGlobalIndirectDiffuse(worldPos + giOffset, s.Normal, fragCoord.xy, fallbackAmbient);
        indirectIrradianceOverPi = fgWeight > 0.001 ? lerp(cacheIndirect, fgGi, fgWeight) : cacheIndirect;
    }
    if (SimpleShading)
    {
        color += indirectIrradianceOverPi * (ambientOcclusion * (1.0 - s.Metallic) * s.BaseColor) + s.Emissive;
        return ApplyAerialPerspective(
            color * lightScale, worldPos, Frame.CameraPosNear.xyz, sunL,
            Frame.SunColor.rgb * Frame.SunColor.w, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog, Frame.ValleyHaze);
    }
    float3 fAmbient = f0 + (max(float3(1.0 - s.Roughness), f0) - f0) * pow(1.0 - max(dot(s.Normal, v), 0.0), 5.0);
    float specAtten = lerp((1.0 - s.Roughness) * (1.0 - s.Roughness), 1.0 - s.Roughness * 0.5, s.Metallic);
    float specAo = saturate(ambientOcclusion * ambientOcclusion + 0.15 * (1.0 - s.Roughness));
    float3 indirectSpecular = probeSpecW > 0.001
        ? lerp(indirectIrradianceOverPi * specAtten, probeSpec, probeSpecW)
        : indirectIrradianceOverPi * specAtten;
    float4 traced = TracedReflection(s, fragCoord);
    if (traced.w > 0.0) reflection = traced;
    indirectSpecular = lerp(indirectSpecular, reflection.rgb, reflection.w);
    color += indirectIrradianceOverPi * (ambientOcclusion * (1.0 - fAmbient) * (1.0 - s.Metallic) * s.BaseColor)
        + indirectSpecular * (specAo * fAmbient);
    color += s.Emissive;

    // Physically-inspired exponential aerial perspective matching the physical sky LUT horizon.
    return ApplyAerialPerspective(
        color * lightScale, worldPos, Frame.CameraPosNear.xyz, sunL,
        Frame.SunColor.rgb * Frame.SunColor.w, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog, Frame.ValleyHaze);
}

public float3 Shade(Surface s, float3 worldPos, float4 fragCoord, float ambientOcclusion = 1.0,
    float sunVisibility = 1.0, float distantSunVisibility = 1.0, float3 giOffset = float3(0.0), float4 reflection = float4(0.0))
{
    float3 v = normalize(Frame.CameraPosNear.xyz - worldPos);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    return ShadeWithDirectLighting(s, worldPos, fragCoord, v, sunL, direct, ambientOcclusion, 1.0,
        sunVisibility, distantSunVisibility, giOffset, reflection);
}
