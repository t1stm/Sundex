// Shared live toroidal 3D airflow & turbulence volume module (64x16x64 RGBA16F, 32x16x32 m).
// Producer: turbulence_sim.slang (ping-ponged 3D textures).
// Consumers: precip_sim.slang and any future 3D volumetric/particle consumer.
module turbulence_field;

import wind_field;

public struct TurbulenceSample
{
    public float3 velocity;   // World-space 3D airflow velocity (vx, vy, vz) in m/s
    public float  turbulence; // Local eddy/turbulence energy [0..2.5]
};

// 16-byte aligned 3D turbulence volume parameters (64 bytes).
public struct Turbulence3DParams
{
    public float4 originAndTime; // xyz = snapped world origin (m), w = time (s)
    public float4 invSizeAndDt;  // xyz = (1/32, 1/16, 1/32), w = dt (s)
    public float4 sizeAndSeason; // xyz = (32, 16, 32), w = season [0, 4)
    public uint4  flagsAndSeed;  // x = flags (bit 0 = initialized/active), y = worldSeed, z = vistaFeatures, w = unused
};

// Fast 3D lattice vector hash in [-1, 1]^3 for divergence-free curl potential.
float3 turbHash33(float3 p)
{
    p = frac(p * float3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yxz + 33.33);
    return frac((p.xxy + p.yxx) * p.zyx) * 2.0 - 1.0;
}

// Single-octave analytic curl of a smooth C1 cubic-Hermite 3D vector potential (only 8 lattice corners).
// Strictly divergence-free inside every cell, giving coherent 3D swirling loops & updraft pockets.
public float3 turbCurlOctave(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0 - 2.0 * f);
    float3 du = 6.0 * f * (1.0 - f);

    float3 c000 = turbHash33(i + float3(0.0, 0.0, 0.0));
    float3 c100 = turbHash33(i + float3(1.0, 0.0, 0.0));
    float3 c010 = turbHash33(i + float3(0.0, 1.0, 0.0));
    float3 c110 = turbHash33(i + float3(1.0, 1.0, 0.0));
    float3 c001 = turbHash33(i + float3(0.0, 0.0, 1.0));
    float3 c101 = turbHash33(i + float3(1.0, 0.0, 1.0));
    float3 c011 = turbHash33(i + float3(0.0, 1.0, 1.0));
    float3 c111 = turbHash33(i + float3(1.0, 1.0, 1.0));

    float3 dPsiDx = lerp(lerp(c100 - c000, c110 - c010, u.y), lerp(c101 - c001, c111 - c011, u.y), u.z) * du.x;
    float3 dPsiDy = lerp(lerp(c010 - c000, c110 - c100, u.x), lerp(c011 - c001, c111 - c101, u.x), u.z) * du.y;
    float3 dPsiDz = lerp(lerp(c001 - c000, c101 - c100, u.x), lerp(c011 - c010, c111 - c110, u.x), u.y) * du.z;

    return float3(
        dPsiDy.z - dPsiDz.y,
        dPsiDz.x - dPsiDx.z,
        dPsiDx.y - dPsiDy.x);
}

// 2-octave advected coherent 3D curl velocity field (m/s).
public float3 evalTurbulenceCurl3D(float3 worldPos, WindFieldParams wind, float time, float gust)
{
    float baseSpeed = max(length(wind.globalWindDir), 0.35);
    float3 drift = float3(wind.globalWindDir.x, 0.0, wind.globalWindDir.y);

    // Broad looping eddies (~10.5 m) + finer swirling gusts (~4.2 m).
    float3 p0 = worldPos * 0.095 - drift * (time * 0.11) + float3(0.0, -time * 0.06, 0.0);
    float3 p1 = worldPos * 0.235 - drift * (time * 0.22) + float3(13.7, 5.1 + time * 0.11, -8.3);

    float3 curl = turbCurlOctave(p0) * 0.68 + turbCurlOctave(p1) * 0.36;
    float amp = (0.38 + 0.72 * saturate(gust)) * (0.45 + 0.28 * baseSpeed);
    return curl * amp;
}

float turbulenceVolumeWeight(float3 worldPos, Turbulence3DParams params)
{
    float3 rel = (worldPos - params.originAndTime.xyz) * params.invSizeAndDt.xyz;
    float3 edge = min(rel, 1.0 - rel);
    float m = min(min(edge.x, edge.y), edge.z);
    return smoothstep(0.02, 0.14, m);
}

// Samples the live toroidal 3D turbulence volume with smooth boundary fade into WindField + analytic 3D curl.
public TurbulenceSample sampleTurbulence3D(
    Sampler3D turbTex,
    Turbulence3DParams params,
    Sampler2D windTex0,
    Sampler2D windTex1,
    WindFieldParams wind,
    float3 worldPos)
{
    bool active = (params.flagsAndSeed.x & 1u) != 0u;
    float w = active ? turbulenceVolumeWeight(worldPos, params) : 0.0;
    if (w >= 0.999)
    {
        float4 d = turbTex.SampleLevel(worldPos * params.invSizeAndDt.xyz, 0.0);
        TurbulenceSample s;
        s.velocity = d.rgb;
        s.turbulence = max(d.a, 0.0);
        return s;
    }

    WindSample ws = sampleWindCascaded(windTex0, windTex1, wind, worldPos.xz);
    float3 curl = evalTurbulenceCurl3D(worldPos, wind, params.originAndTime.w, ws.gust);
    float4 fallback = float4(
        ws.velocity.x + curl.x,
        curl.y * 0.85,
        ws.velocity.y + curl.z,
        clamp(ws.gust * 0.65 + length(curl) * 0.32, 0.0, 2.5));

    float4 result = fallback;
    if (w > 0.001)
    {
        float4 texData = turbTex.SampleLevel(worldPos * params.invSizeAndDt.xyz, 0.0);
        result = lerp(fallback, texData, w);
    }

    TurbulenceSample outSample;
    outSample.velocity = result.rgb;
    outSample.turbulence = max(result.a, 0.0);
    return outSample;
}
