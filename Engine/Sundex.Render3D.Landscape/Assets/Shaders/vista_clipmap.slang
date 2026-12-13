import world_terrain;
import level_data;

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
[[vk::binding(2, 0)]] RWTexture2DArray<float4> OutMaterial;
[[vk::binding(21, 0)]] StructuredBuffer<uint> LevelData;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.CountX || tid.y >= Push.CountY)
        return;

    int2 texel = Push.StartTexel + int2(tid.xy);
    uint3 dst = uint3(uint2(texel) & 255u, Push.Level);
    float2 worldXZ = float2(texel) * float(1u << Push.Level);
    OutSurface[dst] = evalLevelVistaSurface(worldXZ, Push.Seed, Push.Features, LevelData, SurfaceMaterials);
    if (levelChunkCount(LevelData) == 0u || levelPointOutsideVoid(LevelData, worldXZ))
    {
        OutMaterial[dst] = float4(0.0);
    }
    else
    {
        int2 sampleXZ = texel << int(Push.Level);
        OutMaterial[dst] = unpackSurfaceRgba(levelSampleSurfacePackedGrid(LevelData, sampleXZ.x, sampleXZ.y));
    }
}
