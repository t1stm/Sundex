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
    public uint IsFar; // it may lie a little above the water, or behind ground too coarse to show it
};

public struct WaterWaveEval
{
    public float3 Offset;
    public float3 Normal;
    public float Crest;
    public float Gusts; // gustPatches here, for evalDetailRippleGrad
};

float waterHash21(float2 p)
{
    uint2 q = uint2(int2(p)) * uint2(1597334677u, 3812015801u);
    uint n = (q.x ^ q.y) * 1597334677u;
    return float((n ^ (n >> 15u)) & 0xFFFFFFu) * (1.0 / 16777216.0);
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

// Where gusts ruffle the water and where it stays calm.
float gustPatches(float2 worldXZ, float time)
{
    return waterFbm3(worldXZ * float2(0.021, 0.034) - float2(0.82, 0.57) * (time * 0.035));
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
    res.Gusts = gustPatches(worldXZ, time);

    float ampScale = max(waveScale, 0.0) * distFade;
    if (ampScale <= 1e-4)
        return res;

    // The waves keep their direction: turning them with the wind from place to place bends them into rings.
    float windSpeed = length(windVel);
    const float2 windDir = float2(0.82, 0.57);
    const float2 windPerp = float2(-0.57, 0.82);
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

    // Small waters have no room for long waves.
    ampScale *= lerp(0.35, 1.0, smoothstep(0.28, 0.58, res.Gusts));
    float room = clamp(waveScale * 1.2, 0.3, 1.0);
    float3 offset = float3(0.0, 0.0, 0.0);
    float2 grad = float2(0.0, 0.0);
    float crest = 0.0;

    for (int i = 0; i < 6; i++)
    {
        float2 d = normalize(windDir * waves[i].x + windPerp * waves[i].y);
        float wavelength = waves[i].z * room;
        float k = 6.2831853 / wavelength;
        float c = sqrt(9.81 / k);
        float a = waves[i].w * ampScale * windMul * sqrt(room);
        float steep = min(0.32, k * a * 2.4);
        float phase = k * (dot(d, worldXZ) - c * time) + float(i) * 1.37
                    // Keeps the crests from running on in straight lines.
                    + 6.0 * waterNoise2(worldXZ * 0.062 + float2(17.3, 9.1) * float(i));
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

// The slope of the small waves at a point. Waves too short for the pixel's footprint only add to the lost variance.
float2 rippleSlope(float2 p, float time, float footprint, inout float variance)
{
    // Direction, wave number and frequency.
    static const float4 ripples[12] = {
        float4(0.6694, 0.7429, 2.027, 4.459),
        float4(0.3648, 0.9311, 2.656, 5.105),
        float4(0.4386, 0.8987, 3.415, 5.788),
        float4(0.8993, -0.4374, 4.398, 6.569),
        float4(-0.0891, 0.9960, 5.923, 7.624),
        float4(-0.0384, 0.9993, 7.834, 8.768),
        float4(0.8649, 0.5019, 10.938, 10.363),
        float4(0.7469, 0.6649, 15.064, 12.167),
        float4(0.7019, -0.7123, 20.071, 14.053),
        float4(0.9985, -0.0545, 27.727, 16.540),
        float4(0.1330, 0.9911, 35.730, 18.811),
        float4(-0.0019, 1.0000, 49.650, 22.271)
    };
    float2 slope = float2(0.0);
    // Keeps the crests from running on in straight lines.
    p += 2.2 * float2(waterNoise2(p * 0.17), waterNoise2(p * 0.17 + 31.7));
    for (int i = 0; i < 12; i++)
    {
        float4 r = ripples[i];
        float seen = 1.0 - smoothstep(0.9, 2.6, footprint * r.z);
        variance += 0.0004 * (1.0 - seen);
        if (seen <= 0.0) continue;
        float phase = r.z * dot(r.xy, p) - r.w * time + float(i) * 2.4;
        // Narrow crests and wide troughs.
        float push = exp(sin(phase) - 1.0) * cos(phase);
        slope += r.xy * (push * seen);
        // Each wave bunches up the shorter ones that ride on it.
        p -= r.xy * (push * 0.32 / r.z);
    }
    return slope * 0.05;
}

// The slope of ripples that the wind raises on lakes and that rivers carry along.
public float2 evalDetailRippleGrad(
    float2 worldXZ,
    float2 flowDir,
    float flowSpeed,
    float2 windVel,
    float time,
    float waveScale,
    float gusts,
    float footprint,
    out float variance)
{
    variance = 0.0;
    float2 slope;
    float strength;
    if (flowSpeed > 0.01 && dot(flowDir, flowDir) > 1e-4)
    {
        // Dual-phase flowmap advection (two half-cycle offset layers prevent stretching or popping).
        float2 dir = normalize(flowDir);
        const float cycle = 2.4;
        float p0 = frac(time / cycle);
        float p1 = frac(time / cycle + 0.5);
        float unused = 0.0;
        float2 s0 = rippleSlope(worldXZ - dir * (p0 * flowSpeed * cycle), time * 0.35, footprint, variance);
        float2 s1 = rippleSlope(worldXZ - dir * (p1 * flowSpeed * cycle) + float2(19.7, -13.1), time * 0.35, footprint, unused);
        slope = lerp(s0, s1, abs(2.0 * p0 - 1.0));
        // Fast water is rough in some places and smooth in others, where the bed below it is.
        float rough = waterFbm3(worldXZ * 0.55 - dir * (time * 0.08));
        strength = clamp(0.35 + 0.65 * flowSpeed, 0.4, 2.2) * lerp(0.35, 1.7, smoothstep(0.25, 0.65, rough));
    }
    else
    {
        slope = rippleSlope(worldXZ, time, footprint, variance);
        // Gusts ruffle the surface in patches, with calm water between them.
        float wind = saturate(length(windVel) * 0.16);
        strength = clamp(0.30 + 0.75 * waveScale, 0.30, 1.6) * (0.65 + 0.6 * wind)
                 * lerp(0.22, 1.25, smoothstep(0.28, 0.58, gusts));
    }
    variance *= strength * strength;
    return slope * strength;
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

float causticLayer(float2 p, float time)
{
    const float tau = 6.2831853;
    float2 at = p - tau * floor(p / tau) - 250.0;
    float2 bent = at;
    float c = 1.0;
    const float width = 0.005;
    for (int n = 0; n < 4; n++)
    {
        float t = time * (1.0 - 3.5 / float(n + 1));
        bent = at + float2(cos(t - bent.x) + sin(t + bent.y), sin(t - bent.y) + cos(t + bent.x));
        // 1 / length(at * width / float2(sx, cy)), without dividing by a sine that crosses zero.
        float sx = sin(bent.x + t);
        float cy = cos(bent.y + t);
        c += abs(sx * cy) / max(width * length(float2(at.x * cy, at.y * sx)), 1e-6);
    }
    c = 1.17 - pow(c * 0.25, 1.4);
    float c2 = c * c;
    return saturate(c2 * c2 * c2 * c2);
}

// Light that the waves focus onto the bed, in thin bright lines [0..1].
public float evalWaterCaustics(float2 worldXZ, float time, float3 toSun)
{
    float2 p = worldXZ - toSun.xz / max(toSun.y, 0.25) * 0.6;
    const float2x2 turned = float2x2(0.80, -0.60, 0.60, 0.80);
    float a = causticLayer(p * 4.6, time * 0.55 + 23.0);
    float b = causticLayer(mul(turned, p) * 2.9 + 3.1, time * 0.45 + 51.0);
    return saturate(0.65 * (a + b));
}

// Animated shoreline & crest foam pattern [0..1].
public float evalShoreFoam(float2 worldXZ, float2 flowDir, float flowSpeed, float time)
{
    float2 drift = length(flowDir) > 0.01 ? normalize(flowDir) * max(flowSpeed, 0.35) : float2(0.18, 0.11);
    float n1 = waterFbm3(worldXZ * 1.45 - drift * (time * 0.45));
    float n2 = waterFbm3(worldXZ * 7.0 - drift * (time * 0.9) + float2(5.2, 8.7));
    float bubbles = waterNoise2(worldXZ * 38.0 - drift * (time * 6.0));
    return saturate(n1 * 0.75 + n2 * 0.55 + (bubbles - 0.5) * 0.22);
}

// Beer-Lambert RGB extinction coefficients derived from clarity and shallow/deep palette.
public float3 waterExtinctionCoeffs(float3 shallowColor, float3 deepColor, float clarity)
{
    float c = max(clarity, 0.25);
    float3 ratio = clamp((deepColor + 0.01) / max(shallowColor + 0.04, float3(0.05)), float3(0.04), float3(0.92));
    return -log(ratio) / c;
}
