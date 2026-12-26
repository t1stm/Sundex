// The finished opaque frame at half resolution with 4 smaller mips, for the next frame's screen-space lighting (ssgi) and
// reflections (ssr). rgb is scene radiance, a the view depth in meters it belongs to.
[[vk::binding(2, 0)]] Sampler2D Hdr;
[[vk::binding(3, 0)]] Sampler2D Depth;
[[vk::binding(4, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Mip0;
[[vk::binding(5, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Mip1;
[[vk::binding(6, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Mip2;
[[vk::binding(7, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Mip3;
[[vk::binding(8, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Mip4;

struct HistoryPush
{
    uint2 FullSize;
    uint2 HalfSize; // (FullSize + 1) / 2, of mip 0
    float Near;
    float MaxLuminance; // what one pixel may add to the light around it
    uint2 Pad;
};
[[vk::push_constant]] ConstantBuffer<HistoryPush> Push;

groupshared float4 Texels[8][8]; // one for each 2x2 of mip 0

float Luminance(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float4 LoadPixel(uint2 pixel)
{
    int3 p = int3(int2(min(pixel, Push.FullSize - 1u)), 0);
    float3 color = Hdr.Load(p).rgb;
    color = any(isnan(color)) || any(isinf(color)) ? float3(0.0) : max(color, float3(0.0));
    color *= min(1.0, Push.MaxLuminance / max(Luminance(color), 1e-6));
    return float4(color, min(Push.Near / max(Depth.Load(p).r, 1e-7), 60000.0));
}

// Radiance averages; the depth is the nearest, as that surface is the one other pixels see.
float4 Merge(float4 a, float4 b, float4 c, float4 d)
{
    return float4((a.rgb + b.rgb + c.rgb + d.rgb) * 0.25, min(min(a.a, b.a), min(c.a, d.a)));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 local : SV_GroupThreadID)
{
    float4 quad[4];
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        uint2 texel = tid.xy * 2u + uint2(i & 1u, i >> 1);
        uint2 pixel = texel * 2u;
        quad[i] = Merge(LoadPixel(pixel), LoadPixel(pixel + uint2(1, 0)), LoadPixel(pixel + uint2(0, 1)), LoadPixel(pixel + uint2(1, 1)));
        if (all(texel < Push.HalfSize)) Mip0[texel] = quad[i];
    }
    float4 merged = Merge(quad[0], quad[1], quad[2], quad[3]);
    Mip1[tid.xy] = merged; // writes outside a mip do nothing
    Texels[local.y][local.x] = merged;
    GroupMemoryBarrierWithGroupSync();
    if (all((local.xy & 1u) == 0u))
    {
        merged = Merge(Texels[local.y][local.x], Texels[local.y][local.x + 1u], Texels[local.y + 1u][local.x], Texels[local.y + 1u][local.x + 1u]);
        Mip2[tid.xy >> 1] = merged;
        Texels[local.y][local.x] = merged;
    }
    GroupMemoryBarrierWithGroupSync();
    if (all((local.xy & 3u) == 0u))
    {
        merged = Merge(Texels[local.y][local.x], Texels[local.y][local.x + 2u], Texels[local.y + 2u][local.x], Texels[local.y + 2u][local.x + 2u]);
        Mip3[tid.xy >> 2] = merged;
        Texels[local.y][local.x] = merged;
    }
    GroupMemoryBarrierWithGroupSync();
    if (all((local.xy & 7u) == 0u))
        Mip4[tid.xy >> 3] = Merge(Texels[0][0], Texels[0][4], Texels[4][0], Texels[4][4]);
}
