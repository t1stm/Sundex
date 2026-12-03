// Metallic-roughness shading as glTF defines it, lit by the sun with cascaded shadows, the clustered point
// lights, and a sky and ground ambient term.
module r3d_lighting;

import r3d_common;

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

// Outgoing radiance toward v for light arriving from l with the given radiance.
float3 Brdf(Surface s, float3 v, float3 l, float3 radiance)
{
    float3 n = s.Normal;
    float nl = saturate(dot(n, l));
    if (nl <= 0.0) return 0.0;
    float3 h = normalize(v + l);
    float nv = max(dot(n, v), 1e-4);
    float nh = saturate(dot(n, h));
    float vh = saturate(dot(v, h));
    float a = s.Roughness * s.Roughness;

    float3 f0 = lerp(float3(0.04), s.BaseColor, s.Metallic);
    float3 f = FresnelSchlick(f0, vh);
    float3 specular = DistributionGgx(nh, a) * VisibilitySmithGgx(nv, nl, a) * f;
    float3 diffuse = (1.0 - f) * (1.0 - s.Metallic) * s.BaseColor / Pi;
    return (diffuse + specular) * radiance * nl;
}

// 3x3 PCF in the first cascade that holds the point, across and in depth: a point past a cascade's far plane
// would compare against the cleared map and read as shadowed. Texel row 0 holds NDC y = +1.
float SunShadow(float3 worldPos)
{
    for (uint c = 0u; c < 4u; c++)
    {
        float4 sc = mul(float4(worldPos, 1.0), Frame.CascadeVP[c]);
        float2 uv = float2(sc.x * 0.5 + 0.5, 0.5 - sc.y * 0.5);
        if (any(uv <= 0.01) || any(uv >= 0.99) || sc.z <= 0.0 || sc.z >= 1.0) continue;

        uint w, h, layers;
        ShadowMap.GetDimensions(w, h, layers);
        float2 texel = 1.0 / float2(w, h);
        float reference = sc.z + Frame.CascadeBias[c];
        float lit = 0.0;
        for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
                lit += ShadowMap.SampleCmpLevelZero(float3(uv + float2(x, y) * texel, float(c)), reference);
        return lit / 9.0;
    }
    return 1.0;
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
public float3 Shade(Surface s, float3 worldPos, float4 fragCoord)
{
    float3 v = normalize(Frame.CameraPosNear.xyz - worldPos);
    float3 color = 0.0;

    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    if (dot(s.Normal, sunL) > 0.0)
        color += Brdf(s, v, sunL, Frame.SunColor.rgb * Frame.SunDirIntensity.w) * SunShadow(worldPos);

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
        color += Brdf(s, v, toLight * rsqrt(d2), shade.rgb * shade.w * attenuation);
    }

    float3 f0 = lerp(float3(0.04), s.BaseColor, s.Metallic);
    float3 ambient = lerp(Frame.AmbientGround.rgb, Frame.AmbientSky.rgb, s.Normal.y * 0.5 + 0.5) * Frame.AmbientSky.w;
    float3 fAmbient = f0 + (max(float3(1.0 - s.Roughness), f0) - f0) * pow(1.0 - max(dot(s.Normal, v), 0.0), 5.0);
    color += ambient * ((1.0 - fAmbient) * (1.0 - s.Metallic) * s.BaseColor + fAmbient * (1.0 - s.Roughness * 0.5));
    return color + s.Emissive;
}
