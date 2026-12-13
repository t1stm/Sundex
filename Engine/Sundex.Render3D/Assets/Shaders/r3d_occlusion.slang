// Occlusion tests against a Hi-Z pyramid: reversed-Z depth, each texel the farthest (smallest) depth it covers,
// sampled through the min-reduction sampler. Adapted from s&box's occlusion_cull_cs (MIT).
module r3d_occlusion;

// The pyramid's mip 0 width and height and its mip count, from a texture's size; a zero width means no pyramid.
public float4 HiZInfo(Sampler2D hiz)
{
    uint w, h, mips;
    hiz.GetDimensions(0u, w, h, mips);
    return float4(float(w), float(h), float(mips), 0.0);
}

// True when every point of the world box lies behind the depth the pyramid holds under its screen footprint.
// viewProj is row-vector (mul(float4(p, 1), viewProj)) with an infinite reversed-Z projection. A box that reaches
// behind the camera plane, or lies off screen, is never occluded.
public bool HiZOccludesBox(Sampler2D hiz, float4 info, float4x4 viewProj, float3 boxMin, float3 boxMax)
{
    if (info.x <= 0.0) return false;

    float2 uvMin = float2(1e30, 1e30);
    float2 uvMax = float2(-1e30, -1e30);
    float nearest = 0.0;
    [unroll]
    for (uint i = 0u; i < 8u; i++)
    {
        float3 p = float3((i & 1u) != 0u ? boxMax.x : boxMin.x,
                          (i & 2u) != 0u ? boxMax.y : boxMin.y,
                          (i & 4u) != 0u ? boxMax.z : boxMin.z);
        precise float4 clip = mul(float4(p, 1.0), viewProj);
        if (clip.w <= 1e-4) return false;
        precise float3 ndc = clip.xyz / clip.w;
        // Texel row 0 holds NDC y = +1.
        float2 uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
        uvMin = min(uvMin, uv);
        uvMax = max(uvMax, uv);
        nearest = max(nearest, ndc.z);
    }
    if (any(uvMax < 0.0) || any(uvMin > 1.0)) return false;

    // A mip 0 texel of padding covers projection jitter and the pyramid's rounding to a power of two.
    float2 pad = 1.0 / info.xy;
    uvMin = saturate(uvMin - pad);
    uvMax = saturate(uvMax + pad);
    float2 size = (uvMax - uvMin) * info.xy;
    // At this level the box spans at most one texel, so the min-reduction sampler's 2x2 footprint covers it.
    float level = min(ceil(log2(max(max(size.x, size.y), 1.0))), info.z - 1.0);
    float farthest = hiz.SampleLevel((uvMin + uvMax) * 0.5, level).r;
    return nearest < farthest;
}

public bool HiZOccludesSphere(Sampler2D hiz, float4 info, float4x4 viewProj, float3 center, float radius)
{
    return HiZOccludesBox(hiz, info, viewProj, center - radius, center + radius);
}
