// Hi-Z mips 0..5 from the depth buffer in one 16x16 workgroup pass (32x32 mip-0 tile per group):
// each texel keeps the farthest (smallest, reversed-Z) depth it covers.
[[vk::binding(2, 0)]] Sampler2D Depth;
[[vk::binding(3, 0)]] RWTexture2D<float> Dst0;
[[vk::binding(4, 0)]] RWTexture2D<float> Dst1;
[[vk::binding(5, 0)]] RWTexture2D<float> Dst2;
[[vk::binding(6, 0)]] RWTexture2D<float> Dst3;
[[vk::binding(7, 0)]] RWTexture2D<float> Dst4;
[[vk::binding(8, 0)]] RWTexture2D<float> Dst5;

struct HiZPush
{
    uint2 DestinationSize;
    uint2 SourceSize;
    uint WriteCount;
};
[[vk::push_constant]] ConstantBuffer<HiZPush> Push;

groupshared float sTile0[16][16];
groupshared float sTile1[8][8];

float ReduceDepthTexel(uint2 p, float2 scale)
{
    uint2 lo = uint2(float2(p) * scale);
    uint2 hi = min(uint2(ceil(float2(p + 1u) * scale)), Push.SourceSize) - 1u;
    float farthest = 1.0;
    for (uint y = lo.y; y <= hi.y; y++)
        for (uint x = lo.x; x <= hi.x; x++)
            farthest = min(farthest, Depth.Load(int3(int(x), int(y), 0)).r);
    return farthest;
}

[shader("compute")]
[numthreads(16, 16, 1)]
void computeMain(uint3 gid : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    uint2 size0 = Push.DestinationSize;
    float2 scale = float2(Push.SourceSize) / float2(size0);
    uint2 tid1 = gid.xy * 16u + lid.xy;
    uint2 p00 = tid1 * 2u;

    float v1 = 1.0;
    if (all(p00 < size0))
    {
        float d00 = ReduceDepthTexel(p00, scale);
        Dst0[p00] = d00;

        bool hasX = p00.x + 1u < size0.x;
        bool hasY = p00.y + 1u < size0.y;
        float d10 = hasX ? ReduceDepthTexel(uint2(p00.x + 1u, p00.y), scale) : d00;
        if (hasX) Dst0[uint2(p00.x + 1u, p00.y)] = d10;

        float d01 = hasY ? ReduceDepthTexel(uint2(p00.x, p00.y + 1u), scale) : d00;
        if (hasY) Dst0[uint2(p00.x, p00.y + 1u)] = d01;

        float d11 = (hasX && hasY) ? ReduceDepthTexel(p00 + 1u, scale) : (hasX ? d10 : d01);
        if (hasX && hasY) Dst0[p00 + 1u] = d11;

        v1 = min(min(d00, d10), min(d01, d11));
    }

    if (Push.WriteCount <= 1u) return;
    uint2 size1 = max(uint2(1u), size0 >> 1u);
    if (all(tid1 < size1)) Dst1[tid1] = v1;
    if (Push.WriteCount <= 2u) return;

    sTile0[lid.y][lid.x] = v1;
    GroupMemoryBarrierWithGroupSync();

    uint2 size2 = max(uint2(1u), size0 >> 2u);
    if (all(lid.xy < 8u))
    {
        uint2 dst = gid.xy * 8u + lid.xy;
        if (all(dst < size2))
        {
            uint2 a = lid.xy * 2u;
            uint2 b = min(a + 1u, (size1 - 1u) - gid.xy * 16u);
            float v2 = min(min(sTile0[a.y][a.x], sTile0[a.y][b.x]), min(sTile0[b.y][a.x], sTile0[b.y][b.x]));
            Dst2[dst] = v2;
            sTile1[lid.y][lid.x] = v2;
        }
    }
    if (Push.WriteCount <= 3u) return;
    GroupMemoryBarrierWithGroupSync();

    uint2 size3 = max(uint2(1u), size0 >> 3u);
    if (all(lid.xy < 4u))
    {
        uint2 dst = gid.xy * 4u + lid.xy;
        if (all(dst < size3))
        {
            uint2 a = lid.xy * 2u;
            uint2 b = min(a + 1u, (size2 - 1u) - gid.xy * 8u);
            float v3 = min(min(sTile1[a.y][a.x], sTile1[a.y][b.x]), min(sTile1[b.y][a.x], sTile1[b.y][b.x]));
            Dst3[dst] = v3;
            sTile0[lid.y][lid.x] = v3;
        }
    }
    if (Push.WriteCount <= 4u) return;
    GroupMemoryBarrierWithGroupSync();

    uint2 size4 = max(uint2(1u), size0 >> 4u);
    if (all(lid.xy < 2u))
    {
        uint2 dst = gid.xy * 2u + lid.xy;
        if (all(dst < size4))
        {
            uint2 a = lid.xy * 2u;
            uint2 b = min(a + 1u, (size3 - 1u) - gid.xy * 4u);
            float v4 = min(min(sTile0[a.y][a.x], sTile0[a.y][b.x]), min(sTile0[b.y][a.x], sTile0[b.y][b.x]));
            Dst4[dst] = v4;
            sTile1[lid.y][lid.x] = v4;
        }
    }
    if (Push.WriteCount <= 5u) return;
    GroupMemoryBarrierWithGroupSync();

    uint2 size5 = max(uint2(1u), size0 >> 5u);
    if (all(lid.xy == 0u) && all(gid.xy < size5))
    {
        uint2 b = min(uint2(1u), (size4 - 1u) - gid.xy * 2u);
        Dst5[gid.xy] = min(min(sTile1[0][0], sTile1[0][b.x]), min(sTile1[b.y][0], sTile1[b.y][b.x]));
    }
}
