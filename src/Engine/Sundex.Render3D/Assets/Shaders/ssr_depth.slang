// Pyramid of the nearest depths (reversed-Z: the largest) for ssr: mip 0 at half resolution, 4 more above it. The
// culling's Hi-Z keeps the farthest instead, which a ray can't be tested against.
[[vk::binding(2, 0)]] Sampler2D Depth;
[[vk::binding(3, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> Mip0;
[[vk::binding(4, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> Mip1;
[[vk::binding(5, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> Mip2;
[[vk::binding(6, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> Mip3;
[[vk::binding(7, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> Mip4;

struct DepthPush { uint2 FullSize; uint2 Pad; };
[[vk::push_constant]] ConstantBuffer<DepthPush> Push;

groupshared float Nearest[8][8];

float LoadDepth(uint2 pixel)
{
    // Mip 0 is rounded up to 16 texels, so that every level halves exactly. Past the screen there is nothing to hit.
    return any(pixel >= Push.FullSize) ? 0.0 : Depth.Load(int3(int2(pixel), 0)).r;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 local : SV_GroupThreadID)
{
    float nearest = 0.0;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        uint2 texel = tid.xy * 2u + uint2(i & 1u, i >> 1);
        uint2 pixel = texel * 2u;
        float d = max(max(LoadDepth(pixel), LoadDepth(pixel + uint2(1, 0))), max(LoadDepth(pixel + uint2(0, 1)), LoadDepth(pixel + uint2(1, 1))));
        Mip0[texel] = d;
        nearest = max(nearest, d);
    }
    Mip1[tid.xy] = nearest;
    Nearest[local.y][local.x] = nearest;
    GroupMemoryBarrierWithGroupSync();
    if (all((local.xy & 1u) == 0u))
    {
        nearest = max(max(Nearest[local.y][local.x], Nearest[local.y][local.x + 1u]), max(Nearest[local.y + 1u][local.x], Nearest[local.y + 1u][local.x + 1u]));
        Mip2[tid.xy >> 1] = nearest;
        Nearest[local.y][local.x] = nearest;
    }
    GroupMemoryBarrierWithGroupSync();
    if (all((local.xy & 3u) == 0u))
    {
        nearest = max(max(Nearest[local.y][local.x], Nearest[local.y][local.x + 2u]), max(Nearest[local.y + 2u][local.x], Nearest[local.y + 2u][local.x + 2u]));
        Mip3[tid.xy >> 2] = nearest;
        Nearest[local.y][local.x] = nearest;
    }
    GroupMemoryBarrierWithGroupSync();
    if (all((local.xy & 7u) == 0u))
        Mip4[tid.xy >> 3] = max(max(Nearest[0][0], Nearest[0][4]), max(Nearest[4][0], Nearest[4][4]));
}
