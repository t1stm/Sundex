// Shared water rendering structs, Gerstner macro waves, dual-phase flow ripples,
// interactive ripple normal evaluation, shoreline foam, and underwater caustics.
module water_common;

import wind_field;

public struct WaterFrameUniforms
{
    public float4x4 InvViewProj;
    public float4 RippleOriginAndInvSize; // xy = ripple window origin XZ, z = 1 / rippleWorldSize, w = time
    public float4 ScreenAndMisc;          // xy = 1 / renderSize, z = renderWidth, w = renderHeight
    public float4 CameraAndState;         // xyz = cameraPos, w = cameraUnderwater (1 if submerged)
};

public struct WaterBodyParamsGpu
{
    public float4 ShallowColorAndClarity; // rgb = shallowColor, w = clarity (metres)
    public float4 DeepColorAndWaveScale;  // rgb = deepColor, w = waveScale
    public float4 OpticalParams;          // x = foamThreshold, y = flowSpeed, z = refractionStrength, w = roughness
    public float4 SurfaceInfo;            // x = elevation, y = kind (0=Lake, 1=River, 2=Ocean), z = enabled, w = pad
};

public struct WaterDrawPush
{
    public uint BodyIndex;
    public uint IsOcean;
    public float OceanElevation;
    public float Pad;
};

public struct WaterWaveEval
{
    public float3 Offset;
    public float3 Normal;
    public float Crest;
};

float waterHash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float waterNoise2(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = waterHash21(i);
    float b = waterHash21(i + float2(1.0, 0.0));
    float c = waterHash21(i + float2(0.0, 1.0));
    float d = waterHash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// The slope of waterNoise2.
float2 waterNoiseSlope(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float2 du = 6.0 * f * (1.0 - f);
    float a = waterHash21(i);
    float b = waterHash21(i + float2(1.0, 0.0));
    float c = waterHash21(i + float2(0.0, 1.0));
    float d = waterHash21(i + float2(1.0, 1.0));
    return du * float2(lerp(b - a, d - c, u.y), lerp(c - a, d - b, u.x));
}

public float waterFbm3(float2 p)
{
    const float2x2 rot = float2x2(0.80, -0.60, 0.60, 0.80);
    float v = 0.0;
    float a = 0.5;
    for (int i = 0; i < 3; i++)
    {
        v += a * waterNoise2(p);
        p = mul(p, rot) * 2.04 + float2(11.3, 7.1);
        a *= 0.5;
    }
    return v;
}

// The slope of waterFbm3.
public float2 waterFbm3Slope(float2 p)
{
    const float2x2 octave = float2x2(0.80, -0.60, 0.60, 0.80) * 2.04;
    float2x2 toOctave = float2x2(1.0, 0.0, 0.0, 1.0);
    float2 slope = float2(0.0);
    float a = 0.5;
    for (int i = 0; i < 3; i++)
    {
        slope += a * mul(toOctave, waterNoiseSlope(p));
        p = mul(p, octave) + float2(11.3, 7.1);
        toOctave = mul(toOctave, octave);
        a *= 0.5;
    }
    return slope;
}

// 6 directional Gerstner waves modulated by local WindField velocity and gust intensity.
public WaterWaveEval evalGerstnerWaves(
    float2 worldXZ,
    float time,
    float waveScale,
    float2 windVel,
    float gust,
    float distFade)
{
    WaterWaveEval res;
    res.Offset = float3(0.0, 0.0, 0.0);
    res.Normal = float3(0.0, 1.0, 0.0);
    res.Crest = 0.0;

    float ampScale = max(waveScale, 0.0) * distFade;
    if (ampScale <= 1e-4)
        return res;

    float windSpeed = length(windVel);
    float2 windDir = windSpeed > 0.05 ? windVel / windSpeed : float2(0.82, 0.57);
    float2 windPerp = float2(-windDir.y, windDir.x);
    float windMul = clamp(0.45 + windSpeed * 0.22 + gust * 0.28, 0.35, 2.2);

    // 6 waves oriented around the local wind axis (cos/sin spread, wavelength, amplitude, speed).
    static const float4 waves[6] = {
        float4( 0.98,  0.18, 11.5, 0.055),
        float4( 0.86, -0.51,  7.4, 0.036),
        float4( 0.64,  0.77,  4.8, 0.022),
        float4( 0.30, -0.95,  3.1, 0.014),
        float4(-0.42,  0.91,  2.1, 0.009),
        float4( 0.92, -0.39,  1.35, 0.0055)
    };

    float3 offset = float3(0.0, 0.0, 0.0);
    float2 grad = float2(0.0, 0.0);
    float crest = 0.0;

    for (int i = 0; i < 6; i++)
    {
        float2 d = normalize(windDir * waves[i].x + windPerp * waves[i].y);
        float wavelength = waves[i].z;
        float k = 6.2831853 / wavelength;
        float c = sqrt(9.81 / k);
        float a = waves[i].w * ampScale * windMul;
        float steep = min(0.32, k * a * 2.4);
        float phase = k * (dot(d, worldXZ) - c * time) + float(i) * 1.37;
        float s = sin(phase);
        float cs = cos(phase);

        offset.x += d.x * (steep / k) * cs;
        offset.z += d.y * (steep / k) * cs;
        offset.y += a * s;

        float wa = k * a;
        grad += d * (wa * cs);
        crest += max(s, 0.0) * wa;
    }

    res.Offset = offset;
    res.Normal = normalize(float3(-grad.x, 1.0, -grad.y));
    res.Crest = saturate(crest * 1.4 - 0.35);
    return res;
}

// High-frequency detail ripple gradient using dual-phase flow advection for flowing rivers
// or wind-advected multi-scale detail ripples for lakes/oceans.
public float2 evalDetailRippleGrad(
    float2 worldXZ,
    float2 flowDir,
    float flowSpeed,
    float2 windVel,
    float time,
    float waveScale)
{
    float scale = max(waveScale, 0.15);
    float2 dir = length(flowDir) > 0.01 ? normalize(flowDir) : normalize(windVel + float2(0.001, 0.0));
    float speed = flowSpeed > 0.01 ? flowSpeed : clamp(length(windVel) * 0.28 + 0.18, 0.15, 1.4);

    // Dual-phase flowmap advection (two half-cycle offset layers prevent stretching or popping).
    float cycle = 2.4;
    float p0 = frac(time / cycle);
    float p1 = frac(time / cycle + 0.5);
    float blend = abs(2.0 * p0 - 1.0);

    float2 adv0 = worldXZ - dir * (p0 * speed * cycle);
    float2 adv1 = worldXZ - dir * (p1 * speed * cycle);

    float2 g0 = waterFbm3Slope(adv0 * 1.65);
    float2 g1 = waterFbm3Slope(adv1 * 1.65 + float2(19.7, -13.1));

    // Secondary finer capillary ripples
    float2 gf = waterNoiseSlope(worldXZ * 4.2 - dir * (time * speed * 1.25));

    float strength = (flowSpeed > 0.01 ? 0.11 : 0.075) * clamp(scale, 0.25, 2.0);
    return (lerp(g0, g1, blend) * 0.72 + gf * 0.28) * strength;
}

// Samples the 256x256 toroidal interactive ripple heightfield and returns its XZ slope gradient.
public float2 sampleInteractiveRippleGrad(
    Sampler2D rippleTex,
    float4 rippleOriginAndInvSize,
    float2 worldXZ)
{
    float2 rel = (worldXZ - rippleOriginAndInvSize.xy) * rippleOriginAndInvSize.z;
    float2 edge = min(rel, 1.0 - rel);
    float mask = smoothstep(0.02, 0.14, min(edge.x, edge.y));
    if (mask <= 0.001)
        return float2(0.0, 0.0);

    float2 uv = worldXZ * rippleOriginAndInvSize.z;
    const float du = 1.0 / 256.0;
    float hL = rippleTex.SampleLevel(uv - float2(du, 0.0), 0.0).r;
    float hR = rippleTex.SampleLevel(uv + float2(du, 0.0), 0.0).r;
    float hD = rippleTex.SampleLevel(uv - float2(0.0, du), 0.0).r;
    float hU = rippleTex.SampleLevel(uv + float2(0.0, du), 0.0).r;
    // Height texel spacing is 0.25 m -> 2*dx = 0.5 m.
    return float2(hR - hL, hU - hD) * (2.2 * mask);
}

// Dual-layer animated underwater caustics pattern [0..1+].
public float evalWaterCaustics(float2 worldXZ, float time, float3 toSun)
{
    float2 proj = worldXZ - toSun.xz / max(toSun.y, 0.25) * 0.6;
    float2 p1 = proj * 0.68 + float2(time * 0.22, -time * 0.16);
    float2 p2 = proj * 0.92 + float2(-time * 0.19, time * 0.24) + float2(7.3, 4.1);

    float a = abs(waterNoise2(p1) * 2.0 - 1.0);
    float b = abs(waterNoise2(p2) * 2.0 - 1.0);
    float c1 = pow(saturate(1.0 - a), 3.6);
    float c2 = pow(saturate(1.0 - b), 3.6);
    return saturate((c1 + c2) * 0.85);
}

// Animated shoreline & crest foam pattern [0..1].
public float evalShoreFoam(float2 worldXZ, float2 flowDir, float flowSpeed, float time)
{
    float2 drift = length(flowDir) > 0.01 ? normalize(flowDir) * max(flowSpeed, 0.35) : float2(0.18, 0.11);
    float n1 = waterFbm3(worldXZ * 1.45 - drift * (time * 0.45));
    float n2 = waterFbm3(worldXZ * 3.60 + float2(-drift.y, drift.x) * (time * 0.32) + float2(5.2, 8.7));
    return saturate(n1 * 0.65 + n2 * 0.55);
}

// Beer-Lambert RGB extinction coefficients derived from clarity and shallow/deep palette.
public float3 waterExtinctionCoeffs(float3 shallowColor, float3 deepColor, float clarity)
{
    float c = max(clarity, 0.25);
    float3 ratio = clamp((deepColor + 0.01) / max(shallowColor + 0.04, float3(0.05)), float3(0.04), float3(0.92));
    return -log(ratio) / c;
}
