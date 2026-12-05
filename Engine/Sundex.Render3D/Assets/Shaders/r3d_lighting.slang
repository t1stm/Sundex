// Metallic-roughness shading as glTF defines it, lit by the sun with cascaded shadows, the clustered point
// lights, and a sky and ground ambient term.
module r3d_lighting;

import r3d_common;
import r3d_atmosphere;

[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;   // xyz position, radius
[[vk::binding(4, 0)]] StructuredBuffer<float4> LightShades;   // rgb color, intensity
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
float SunShadow(float3 worldPos, float3 receiverNormal, float distantVisibility)
{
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
        float lit = 0.0;
        if (c == LastSunCascade && Frame.LastCascadePlaneBias > 0.0)
        {
            float2 gradient = ReceiverPlaneDepthGradient(receiverNormal, Frame.CascadeVP[c]);
            float limit = Frame.LastCascadePlaneBias;
            // The comparison sampler also filters between texel centers.
            reference += min(0.5 * dot(abs(gradient), texel), limit * 0.35);
            for (int y = -1; y <= 1; y++)
                for (int x = -1; x <= 1; x++)
                {
                    float2 offset = float2(x, y) * texel;
                    float correction = clamp(dot(gradient, offset), -limit, limit);
                    lit += ShadowMap.SampleCmpLevelZero(float3(uv + offset, float(c)), reference + correction);
                }
        }
        else
        {
            for (int y = -1; y <= 1; y++)
                for (int x = -1; x <= 1; x++)
                    lit += ShadowMap.SampleCmpLevelZero(float3(uv + float2(x, y) * texel, float(c)), reference);
        }
        return weight >= 1.0 ? lit / 9.0 : lerp(distantVisibility, lit / 9.0, weight);
    }
    return distantVisibility;
}

public uint ClusterIndex(float2 fragCoord, float viewDepth)
{
    uint x = min(uint(fragCoord.x / Frame.ScreenProj.x * float(ClusterX)), ClusterX - 1u);
    uint y = min(uint(fragCoord.y / Frame.ScreenProj.y * float(ClusterY)), ClusterY - 1u);
    float slice = log(max(viewDepth, Frame.CameraPosNear.w) / Frame.CameraPosNear.w) * Frame.Cluster.y * float(ClusterZ);
    uint z = min(uint(max(slice, 0.0)), ClusterZ - 1u);
    return x + y * ClusterX + z * ClusterX * ClusterY;
}

// Lit color of a surface point. fragCoord is SV_Position: pixel position and reversed-Z depth.
public float3 ShadeWithDirectLighting(Surface s, float3 worldPos, float4 fragCoord,
    float3 v, float3 sunL, DirectSurfaceLighting direct, float ambientOcclusion, float lightScale = 1.0,
    float sunVisibility = 1.0, float distantSunVisibility = 1.0)
{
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

    if (dot(s.Normal, sunL) > 0.0 ||
        (direct.SpecularRoughness > 0.0 && dot(direct.SpecularNormal, sunL) > 0.0) ||
        any(direct.SunTransmission > 0.0))
    {
        float cloudShadow = EvaluateCloudShadow(
            worldPos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
            Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);
        float3 sunRadiance = Frame.SunColor.rgb * Frame.SunDirIntensity.w;
        color += (Brdf(s, v, sunL, sunRadiance, direct, specAaVariance) + sunRadiance * direct.SunTransmission)
            * (SunShadow(worldPos, receiverNormal, distantSunVisibility) * cloudShadow * sunVisibility);
    }

    // Reversed-Z with an infinite far plane: depth = near / view depth.
    float viewDepth = Frame.CameraPosNear.w / max(fragCoord.z, 1e-7);
    uint cluster = ClusterIndex(fragCoord.xy, viewDepth);
    uint count = min(ClusterCounts[cluster], MaxLightsPerCluster);
    for (uint i = 0u; i < count; i++)
    {
        uint index = ClusterIndices[cluster * MaxLightsPerCluster + i];
        float4 bounds = LightBounds[index];
        float4 shade = LightShades[index];
        float3 toLight = bounds.xyz - worldPos;
        float d2 = dot(toLight, toLight);
        float r = bounds.w;
        if (d2 >= r * r) continue;
        // Inverse square, windowed to reach zero at the light's radius.
        float window = saturate(1.0 - (d2 * d2) / (r * r * r * r));
        float attenuation = window * window / (d2 + 1.0);
        color += Brdf(s, v, toLight * rsqrt(d2), shade.rgb * shade.w * attenuation, direct, specAaVariance);
    }

    float3 f0 = lerp(float3(0.04), s.BaseColor, s.Metallic);
    float3 ambient = lerp(Frame.AmbientGround.rgb, Frame.AmbientSky.rgb, s.Normal.y * 0.5 + 0.5) * Frame.AmbientSky.w;
    float3 fAmbient = f0 + (max(float3(1.0 - s.Roughness), f0) - f0) * pow(1.0 - max(dot(s.Normal, v), 0.0), 5.0);
    color += ambient * ambientOcclusion * ((1.0 - fAmbient) * (1.0 - s.Metallic) * s.BaseColor + fAmbient * (1.0 - s.Roughness * 0.5));
    color += s.Emissive;

    // Physically-inspired exponential aerial perspective matching the physical sky LUT horizon.
    return ApplyAerialPerspective(
        color * lightScale, worldPos, Frame.CameraPosNear.xyz, sunL,
        Frame.SunColor.rgb, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog, Frame.ValleyHaze);
}

public float3 Shade(Surface s, float3 worldPos, float4 fragCoord, float ambientOcclusion = 1.0,
    float sunVisibility = 1.0, float distantSunVisibility = 1.0)
{
    float3 v = normalize(Frame.CameraPosNear.xyz - worldPos);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    return ShadeWithDirectLighting(s, worldPos, fragCoord, v, sunL, direct, ambientOcclusion, 1.0, sunVisibility, distantSunVisibility);
}
