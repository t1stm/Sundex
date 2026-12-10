// GPU toroidal terrain clipmap updater (compute shader).
// Updates only the newly exposed toroidal rows/columns for a clipmap level (0..7)
// into an 8-layer 512x512 R32Float height atlas + RGBA8Unorm splat/biome atlas.
import world_terrain;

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

    float h = evalWorldHeight(p, Push.Seed);
    OutHeight[uint3(tx, tz, Push.Level)] = h;

    float normEps = max(1.0, texelSize);
    float3 n = evalWorldNormal(p, normEps, Push.Seed);
    uint surface = evalWorldSurface(p, h, n.y, Push.Seed);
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
        float dL = evalRawGrassDensity(pL, evalWorldSurface(pL, evalWorldHeight(pL, Push.Seed), evalWorldNormal(pL, 1.0, Push.Seed).y, Push.Seed), Push.Seed);
        float dR = evalRawGrassDensity(pR, evalWorldSurface(pR, evalWorldHeight(pR, Push.Seed), evalWorldNormal(pR, 1.0, Push.Seed).y, Push.Seed), Push.Seed);
        float dD = evalRawGrassDensity(pD, evalWorldSurface(pD, evalWorldHeight(pD, Push.Seed), evalWorldNormal(pD, 1.0, Push.Seed).y, Push.Seed), Push.Seed);
        float dU = evalRawGrassDensity(pU, evalWorldSurface(pU, evalWorldHeight(pU, Push.Seed), evalWorldNormal(pU, 1.0, Push.Seed).y, Push.Seed), Push.Seed);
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
    OutSplat[uint3(tx, tz, Push.Level)] = float4(saturate(density), saturate(heightMul), saturate(tint), tag);
}
