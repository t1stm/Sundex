// What the final gather's passes share: which full-resolution pixel a traced pixel stands for, and its world position.
// And how much of a mirror a surface is, which decides where reflections are traced.
module r3d_rt_gather_common;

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

// The pixel of each 2x2 block that a half-resolution frame traces.
public int2 RtGatherOffset(uint frameIndex) { return CheckerOffsets[frameIndex & 3u]; }

public int2 RtGatherFullPixel(int2 tracePx, uint frameIndex, bool halfRes, uint2 fullSize)
{
    return halfRes ? min(tracePx * 2 + RtGatherOffset(frameIndex), int2(fullSize) - 1) : tracePx;
}

public float3 RtGatherWorldPos(int2 fullPx, float depth, uint2 fullSize, float4x4 invViewProj)
{
    float2 uv = (float2(fullPx) + 0.5) / float2(fullSize);
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 wp = mul(float4(ndc, depth, 1.0), invViewProj);
    return wp.xyz / max(wp.w, 1e-7);
}
