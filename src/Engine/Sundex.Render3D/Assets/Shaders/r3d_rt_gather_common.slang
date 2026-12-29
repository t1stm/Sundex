// What the final gather's passes share: which full-resolution pixel a traced pixel stands for, and its world position.
// And how much of a mirror a surface is, which decides where reflections are traced.
module r3d_rt_gather_common;

import r3d_xegtao;

static const int2 CheckerOffsets[4] = {
    int2(0, 0), int2(1, 1), int2(1, 0), int2(0, 1)
};

public float RtGatherLuma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

// 1 on surfaces smooth enough to show a sharp reflection, 0 on those that only show the light around them.
public float MirrorWeight(float roughness)
{
    return 1.0 - smoothstep(0.1, 0.35, roughness);
}

// With glossy reflections (r3d_rt_glossy) a mirror ray goes only to the smoothest surfaces: how much of it these show, and
// which surfaces have glossy rays. Leaves (roughness above 1) have none.
public static const float SharpEnd = 0.16;
public float SharpWeight(float roughness) { return 1.0 - smoothstep(0.08, SharpEnd, roughness); }
public static const float GlossyEnd = 0.6;
public bool IsGlossy(float roughness) { return roughness > 0.08 && roughness < GlossyEnd; }
public float GlossyWeight(float roughness) { return 1.0 - smoothstep(0.45, GlossyEnd, roughness); }

// An R2 sequence over time for rapid convergence, which starts at a different point in each pixel: those of neighbours along
// a Hilbert curve follow a second R2 sequence, so that together they cover the hemisphere well in every frame too.
public float2 RtGatherNoise(uint2 px, uint frameIndex)
{
    float h = float(HilbertIndex(px.x % 64u, px.y % 64u));
    float n = float(frameIndex & 255u);
    return frac(float2(0.7548776662, 0.5698402910) * h + float2(0.5698402910, 0.7548776662) * n);
}

// The pixel of each 2x2 block that a half-resolution frame traces.
public int2 RtGatherOffset(uint frameIndex) { return CheckerOffsets[frameIndex & 3u]; }

public int2 RtGatherFullPixel(int2 tracePx, uint frameIndex, bool halfRes, uint2 fullSize)
{
    return halfRes ? min(tracePx * 2 + RtGatherOffset(frameIndex), int2(fullSize) - 1) : tracePx;
}

// Where the rays of a surface at p start.
public float3 RtGatherOrigin(float3 p, float3 n, float3 camPos, bool foliage)
{
    float viewDist = length(p - camPos);
    // Wind-animated foliage uses a slightly larger normal offset so swayed cards don't self-hit rest-pose BLASes.
    float bias = foliage
        ? lerp(0.055, 0.13, saturate(viewDist / 40.0))
        : lerp(0.02, 0.08, saturate(viewDist / 40.0));
    // Also towards the camera: in a corner the depth of one sample, taken for the whole pixel, can lie just behind the other
    // wall. A ray from there would leave through that wall's back faces and bring daylight into a closed room.
    return p + (n - (p - camPos) / max(viewDist, 1e-3)) * bias;
}

public float3 RtGatherWorldPos(int2 fullPx, float depth, uint2 fullSize, float4x4 invViewProj)
{
    float2 uv = (float2(fullPx) + 0.5) / float2(fullSize);
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 wp = mul(float4(ndc, depth, 1.0), invViewProj);
    return wp.xyz / max(wp.w, 1e-7);
}

// Packs a unit world-space normal (16x2 snorm octahedral) and float32 depth into Rg32Uint (8 bytes).
// Depth <= 1e-6 encodes as uint2(0u, 0u) ("no surface").
public uint2 PackRtDepthNormal(float3 n, float depth)
{
    if (depth <= 1e-6) return uint2(0u, 0u);
    float lenSq = dot(n, n);
    float3 v = lenSq > 1e-12 ? n * rsqrt(lenSq) : float3(0.0, 0.0, 1.0);
    float2 oct = v.xy / max(abs(v.x) + abs(v.y) + abs(v.z), 1e-7);
    if (v.z < 0.0)
        oct = (1.0 - abs(oct.yx)) * select(oct >= 0.0, float2(1.0), float2(-1.0));
    int2 q = clamp(int2(round(oct * 32767.0)), int2(-32767), int2(32767));
    uint packedN = (uint(q.x) & 0xFFFFu) | ((uint(q.y) & 0xFFFFu) << 16u);
    return uint2(packedN, asuint(depth));
}

public float3 UnpackRtNormal(uint packedN)
{
    float2 e = max(float2(float(int(packedN << 16u) >> 16), float(int(packedN) >> 16)) * (1.0 / 32767.0), -1.0);
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * select(n.xy >= 0.0, float2(1.0), float2(-1.0));
    return normalize(n);
}

public void UnpackRtDepthNormal(uint2 packed, out float3 n, out float depth)
{
    depth = asfloat(packed.y);
    n = depth > 1e-6 ? UnpackRtNormal(packed.x) : float3(0.0);
}
