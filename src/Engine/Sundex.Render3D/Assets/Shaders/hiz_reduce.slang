// Up to 5 Hi-Z levels from the source level above them in one 16x16 workgroup pass, keeping the farthest depth of each 2x2.
[[vk::binding(2, 0)]] RWTexture2D<float> Source;
[[vk::binding(3, 0)]] RWTexture2D<float> Dst0;
[[vk::binding(4, 0)]] RWTexture2D<float> Dst1;
[[vk::binding(5, 0)]] RWTexture2D<float> Dst2;
[[vk::binding(6, 0)]] RWTexture2D<float> Dst3;
[[vk::binding(7, 0)]] RWTexture2D<float> Dst4;

struct HiZPush
{
    uint2 DestinationSize;
    uint2 SourceSize;
    uint WriteCount;
};
[[vk::push_constant]] ConstantBuffer<HiZPush> Push;

groupshared float sTile0[16][16];
groupshared float sTile1[8][8];

[shader("compute")]
[numthreads(16, 16, 1)]
void computeMain(uint3 gid : SV_GroupID, uint3 lid : SV_GroupThreadID)
{
    uint2 size0 = Push.SourceSize;
    uint2 size1 = max(uint2(1u), size0 >> 1u);
    uint2 tid1 = gid.xy * 16u + lid.xy;

    float v1 = 1.0;
    if (all(tid1 < size1))
    {
        uint2 a = min(tid1 * 2u, size0 - 1u);
        uint2 b = min(tid1 * 2u + 1u, size0 - 1u);
        v1 = min(min(Source[a], Source[uint2(b.x, a.y)]), min(Source[uint2(a.x, b.y)], Source[b]));
        Dst0[tid1] = v1;
    }
    if (Push.WriteCount <= 1u) return;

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
            Dst1[dst] = v2;
            sTile1[lid.y][lid.x] = v2;
        }
    }
    if (Push.WriteCount <= 2u) return;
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
            Dst2[dst] = v3;
            sTile0[lid.y][lid.x] = v3;
        }
    }
    if (Push.WriteCount <= 3u) return;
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
            Dst3[dst] = v4;
            sTile1[lid.y][lid.x] = v4;
        }
    }
    if (Push.WriteCount <= 4u) return;
    GroupMemoryBarrierWithGroupSync();

    uint2 size5 = max(uint2(1u), size0 >> 5u);
    if (all(lid.xy == 0u) && all(gid.xy < size5))
    {
        uint2 b = min(uint2(1u), (size4 - 1u) - gid.xy * 2u);
        Dst4[gid.xy] = min(min(sTile1[0][0], sTile1[0][b.x]), min(sTile1[b.y][0], sTile1[b.y][b.x]));
    }
}
