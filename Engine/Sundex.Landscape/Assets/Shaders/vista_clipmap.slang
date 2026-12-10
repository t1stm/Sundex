import world_terrain;

struct VistaClipmapPush
{
    int2 StartTexel;
    uint CountX;
    uint CountY;
    uint Level;
    int Seed;
    uint Features;
};

[[vk::push_constant]] ConstantBuffer<VistaClipmapPush> Push;
[[vk::binding(1, 0)]] RWTexture2DArray<float4> OutSurface;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.CountX || tid.y >= Push.CountY)
        return;

    int2 texel = Push.StartTexel + int2(tid.xy);
    float2 worldXZ = float2(texel) * float(1u << Push.Level);
    OutSurface[uint3(uint2(texel) & 255u, Push.Level)] = evalVistaSurface(worldXZ, Push.Seed, Push.Features);
}
