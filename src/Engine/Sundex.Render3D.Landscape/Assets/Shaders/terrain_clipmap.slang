// GPU toroidal terrain clipmap updater (compute shader).
// Updates only the newly exposed toroidal rows/columns for a clipmap level (0..7)
// into an 8-layer 512x512 R32Float height atlas + RGBA8Unorm splat/biome atlas.
import world_terrain;
import level_data;

struct ClipmapPush
{
    int2 StartTexel;
    uint CountX;
    uint CountY;
    uint Level;
    int  Seed;
};

[[vk::push_constant]] ConstantBuffer<ClipmapPush> Push;
[[vk::binding(1, 0)]] RWTexture2DArray<float>  OutHeight;
[[vk::binding(2, 0)]] RWTexture2DArray<float4> OutSplat;
[[vk::binding(21, 0)]] StructuredBuffer<uint> LevelData;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.CountX || tid.y >= Push.CountY)
        return;

    int gx = Push.StartTexel.x + int(tid.x);
    int gz = Push.StartTexel.y + int(tid.y);
    uint tx = uint(gx) & 511u;
    uint tz = uint(gz) & 511u;

    float texelSize = 0.5 * float(1u << Push.Level);
    float2 p = float2(float(gx), float(gz)) * texelSize;

    float h = evalLevelHeight(p, Push.Seed, LevelData);
    OutHeight[uint3(tx, tz, Push.Level)] = h;

    float normEps = max(1.0, texelSize);
    float3 n = evalLevelNormal(p, normEps, Push.Seed, LevelData);
    uint surface = evalLevelWorldSurface(p, h, n.y, Push.Seed, LevelData, SurfaceMaterials);
    float rawDens = evalRawGrassDensity(p, surface, Push.Seed);

    float density = rawDens;
    if (Push.Level <= 1u)
    {
        // 5-tap 0.9 m feathering matches World.GrassDensityAt so grass smoothly tapers along paths/cliffs.
        const float r = 0.9;
        float2 pL = p - float2(r, 0.0);
        float2 pR = p + float2(r, 0.0);
        float2 pD = p - float2(0.0, r);
        float2 pU = p + float2(0.0, r);
        float dL = evalRawGrassDensity(pL, evalLevelWorldSurface(pL, evalLevelHeight(pL, Push.Seed, LevelData), evalLevelNormal(pL, 1.0, Push.Seed, LevelData).y, Push.Seed, LevelData, SurfaceMaterials), Push.Seed);
        float dR = evalRawGrassDensity(pR, evalLevelWorldSurface(pR, evalLevelHeight(pR, Push.Seed, LevelData), evalLevelNormal(pR, 1.0, Push.Seed, LevelData).y, Push.Seed, LevelData, SurfaceMaterials), Push.Seed);
        float dD = evalRawGrassDensity(pD, evalLevelWorldSurface(pD, evalLevelHeight(pD, Push.Seed, LevelData), evalLevelNormal(pD, 1.0, Push.Seed, LevelData).y, Push.Seed, LevelData, SurfaceMaterials), Push.Seed);
        float dU = evalRawGrassDensity(pU, evalLevelWorldSurface(pU, evalLevelHeight(pU, Push.Seed, LevelData), evalLevelNormal(pU, 1.0, Push.Seed, LevelData).y, Push.Seed, LevelData, SurfaceMaterials), Push.Seed);
        float blurred = rawDens * 0.36 + (dL + dR + dD + dU) * 0.16;
        density = rawDens <= 0.0 ? max(0.0, (blurred - 0.20) * 1.15) : blurred;
    }

    float heightMul;
    float tag;
    if (surface == SurfaceIdGrass)
    {
        heightMul = 0.62 + 0.38 * worldFbm(p.x / 14.0, p.y / 14.0, 3, 7, Push.Seed);
        tag = SurfaceTagGrass;
    }
    else if (surface == SurfaceIdTree)
    {
        heightMul = 0.56 + 0.40 * worldFbm(p.x / 11.0, p.y / 11.0, 3, 9, Push.Seed);
        tag = SurfaceTagTree;
    }
    else if (surface == SurfaceIdDirt)
    {
        heightMul = 0.25;
        tag = SurfaceTagDirt;
    }
    else
    {
        heightMul = 0.20;
        tag = SurfaceTagStone;
    }

    float tint = worldFbm(p.x / 26.0, p.y / 26.0, 3, 10, Push.Seed);
    float waterY;
    bool underwater = levelSampleWaterSurface(LevelData, p, waterY) && (waterY - h) > 0.05;
    if (levelIsVegetationExcluded(LevelData, p) || underwater)
    {
        density = 0.0;
        heightMul = 0.0;
    }
    OutSplat[uint3(tx, tz, Push.Level)] = float4(saturate(density), saturate(heightMul), saturate(tint), tag);
}
