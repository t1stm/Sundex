// Metallic-roughness shading as glTF defines it, lit by the sun with cascaded shadows, the clustered point
// lights, and a sky and ground ambient term.
module r3d_lighting;

import sundex_bindless;
import r3d_common;
import r3d_atmosphere;
import r3d_rt_cache_common;
import r3d_macro_shadow;

public struct LightShade
{
    public float4 ColorIntensity; // rgb color, intensity
    public float4 SpotDirScale;   // xyz = unitDir * scale, w = offset; (0,0,0,1) for point light
};

[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;      // xyz position, radius
[[vk::binding(4, 0)]] StructuredBuffer<LightShade> LightShades;  // color/intensity + spot cone
[[vk::binding(5, 0)]] StructuredBuffer<uint> ClusterCounts;
[[vk::binding(6, 0)]] StructuredBuffer<uint> ClusterIndices;
[[vk::binding(7, 0)]] Sampler2DArrayShadow ShadowMap;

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

    float3 n = normalize(normal);
    if (mat.NormalTex != NoTexture)
    {
        float3 t = normalize(tangent.xyz - n * dot(n, tangent.xyz));
        float3 b = cross(n, t) * tangent.w;
        float2 xy = SampleBindless(mat.NormalTex, uv).xy * 2.0 - 1.0;
        float3 tn = float3(xy, sqrt(saturate(1.0 - dot(xy, xy))));
        n = normalize(tn.x * t + tn.y * b + tn.z * n);
    }
    s.Normal = n;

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
    float3 specContrib = min(specular * specNl, float3(0.5));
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
    bool same = abs(fragCoord.z - depth) <= max(2.0 * depthWidth, 0.002 * depth)
        || abs(near / max(fragCoord.z, 1e-20) - near / max(depth, 1e-20)) <= reachMeters;
    return same ? float(packed & 0xFFu) * (1.0 / 255.0) : 1.0;
}

float SunShadow(float3 worldPos, float3 receiverNormal, float2 fragPos, float distantVisibility, float contact)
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

// Samples the Phase 5 world-space spatial-hash radiance cache via BDA (cosine-weighted incoming radiance E/Pi).
// Uses smooth 2D tangent-plane bilinear filtering (with automatic empty-corner renormalization) to eliminate
// voxel grid seams and stipple noise without crossing thin surfaces, falling back cleanly across LOD rings
// and past 95-125 m to the existing hemisphere ambient.
public float3 SampleGlobalIndirectDiffuse(float3 worldPos, float3 normal, float2 fragPos, float3 fallbackAmbient)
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
    float ign0 = frac(52.9829189 * frac(dot(fragPos, float2(0.06711056, 0.00583715))));
    float ign1 = frac(52.9829189 * frac(dot(fragPos + float2(5.588238, 17.1319), float2(0.06711056, 0.00583715))));

    float3 cacheRad;
    bool found = RtCacheSampleTangentBilinearBda(
        Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
        worldPos, normal, lod, float2(ign0, ign1), cacheRad);

    float sampleCount;
    if (!found && lod < RT_CACHE_MAX_LOD)
    {
        found = RtCacheProbeBda(
            Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod + 1u, cacheRad, sampleCount);
    }

    if (!found && lod > 0u)
    {
        found = RtCacheProbeBda(
            Frame.RtCacheKeyLoAddr, Frame.RtCacheKeyHiAddr, Frame.RtCacheCellAddr,
            worldPos, normal, lod - 1u, cacheRad, sampleCount);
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

// Lit color of a surface point. fragCoord is SV_Position: pixel position and reversed-Z depth.
public float3 ShadeWithDirectLighting(Surface s, float3 worldPos, float4 fragCoord,
    float3 v, float3 sunL, DirectSurfaceLighting direct, float materialOcclusion, float lightScale = 1.0,
    float sunVisibility = 1.0, float distantSunVisibility = 1.0, float3 giOffset = float3(0.0))
{
    if (Frame.Counts.y != 0u) return DebugShading(Frame.Counts.y, s, worldPos);
    float3 aaNormal = direct.SpecularRoughness > 0.0 ? direct.SpecularNormal : s.Normal;
    float specAaVariance = GeometricSpecularAaVariance(aaNormal);
    float3 color = 0.0;
    float3 receiverNormal = s.Normal;
    if (Frame.LastCascadePlaneBias > 0.0)
    {
        float3 planeNormal = cross(ddx(worldPos), ddy(worldPos));
        float normalLengthSq = dot(planeNormal, planeNormal);
        if (normalLengthSq > 1e-12) receiverNormal = planeNormal * rsqrt(normalLengthSq);
    }
    float contact = 1.0;
    float ambientOcclusion = materialOcclusion;
    // Frame.* is uniform across the quad, so taking fwidth inside this guard stays in uniform control flow.
    if ((Frame.ContactShadowTexture | Frame.AmbientOcclusionTexture) != 0u)
    {
        float depthWidth = fwidth(fragCoord.z);
        contact = PackedScreenTerm(Frame.ContactShadowTexture, fragCoord, depthWidth);
        ambientOcclusion = min(materialOcclusion,
            PackedScreenTerm(Frame.AmbientOcclusionTexture, fragCoord, depthWidth, Frame.AmbientOcclusionReach));
    }

    if (dot(s.Normal, sunL) > 0.0 ||
        (direct.SpecularRoughness > 0.0 && dot(direct.SpecularNormal, sunL) > 0.0) ||
        any(direct.SunTransmission > 0.0))
    {
        float cloudShadow = EvaluateCloudShadow(
            worldPos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
            Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);
        float3 sunRadiance = Frame.SunColor.rgb * Frame.SunDirIntensity.w;
        color += (Brdf(s, v, sunL, sunRadiance, direct, specAaVariance) + sunRadiance * direct.SunTransmission)
            * (SunShadow(worldPos, receiverNormal, fragCoord.xy, distantSunVisibility, contact) * cloudShadow * sunVisibility);
    }

    // Reversed-Z with an infinite far plane: depth = near / view depth.
    float viewDepth = Frame.CameraPosNear.w / max(fragCoord.z, 1e-7);
    uint cluster = ClusterIndex(fragCoord.xy, viewDepth);
    uint count = min(ClusterCounts[cluster], MaxLightsPerCluster);
    for (uint i = 0u; i < count; i++)
    {
        uint index = ClusterIndices[cluster * MaxLightsPerCluster + i];
        float4 bounds = LightBounds[index];
        LightShade shade = LightShades[index];
        float3 toLight = bounds.xyz - worldPos;
        float d2 = dot(toLight, toLight);
        float r = bounds.w;
        if (d2 >= r * r) continue;
        float3 l = toLight * rsqrt(max(d2, 1e-12));
        float spot = saturate(dot(-l, shade.SpotDirScale.xyz) + shade.SpotDirScale.w);
        if (spot <= 0.0) continue;
        // Inverse square, windowed to reach zero at the light's radius, modulated by spot cone.
        float window = saturate(1.0 - (d2 * d2) / (r * r * r * r));
        float attenuation = (window * window * spot * spot) / (d2 + 1.0);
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
    float3 indirectIrradianceOverPi;
    float fgWeight = 0.0;
    float3 fgGi = float3(0.0);
    if ((Frame.RtGiFlags & 2u) != 0u)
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
    if (fgWeight >= 0.999)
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
    float3 fAmbient = f0 + (max(float3(1.0 - s.Roughness), f0) - f0) * pow(1.0 - max(dot(s.Normal, v), 0.0), 5.0);
    float specAtten = lerp((1.0 - s.Roughness) * (1.0 - s.Roughness), 1.0 - s.Roughness * 0.5, s.Metallic);
    float specAo = saturate(ambientOcclusion * ambientOcclusion + 0.15 * (1.0 - s.Roughness));
    color += indirectIrradianceOverPi * (ambientOcclusion * (1.0 - fAmbient) * (1.0 - s.Metallic) * s.BaseColor
        + specAo * fAmbient * specAtten);
    color += s.Emissive;

    // Physically-inspired exponential aerial perspective matching the physical sky LUT horizon.
    return ApplyAerialPerspective(
        color * lightScale, worldPos, Frame.CameraPosNear.xyz, sunL,
        Frame.SunColor.rgb * Frame.SunColor.w, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog, Frame.ValleyHaze);
}

public float3 Shade(Surface s, float3 worldPos, float4 fragCoord, float ambientOcclusion = 1.0,
    float sunVisibility = 1.0, float distantSunVisibility = 1.0, float3 giOffset = float3(0.0))
{
    float3 v = normalize(Frame.CameraPosNear.xyz - worldPos);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    return ShadeWithDirectLighting(s, worldPos, fragCoord, v, sunL, direct, ambientOcclusion, 1.0,
        sunVisibility, distantSunVisibility, giOffset);
}
