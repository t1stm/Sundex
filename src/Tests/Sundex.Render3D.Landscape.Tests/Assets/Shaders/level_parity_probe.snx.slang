import world_terrain;
import level_data;

struct ProbePush
{
    uint Count;
    int  Seed;
    uint Features;
    uint Mode; // 0 = analytic evalLevelHeight + evalLevelVistaSurface, 1 = sample HeightAtlas L0
};

struct ProbeResult
{
    float Height;
    float Soil;
    float Rock;
    float Coverage;
};

[[vk::push_constant]] ConstantBuffer<ProbePush> Push;
[[vk::binding(0, 0)]] StructuredBuffer<float2> Points;
[[vk::binding(1, 0)]] RWStructuredBuffer<ProbeResult> Results;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(21, 0)]] StructuredBuffer<uint> LevelData;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint idx = tid.x;
    if (idx >= Push.Count) return;

    float2 p = Points[idx];
    ProbeResult r;
    if (Push.Mode == 1u)
    {
        r.Height = sampleClipmapHeight(HeightAtlas, p, 0u);
        r.Soil = 0.0;
        r.Rock = 0.0;
        r.Coverage = 0.0;
    }
    else if (Push.Mode == 2u)
    {
        // Mode 2: bind SplatAtlas at slot 16 to verify GPU grass density & exclusion channel (heightMul = splat.g).
        float4 splat = sampleClipmapSplat(HeightAtlas, p, 0u);
        r.Height = splat.r;   // density
        r.Soil = splat.g;     // heightMul (0 when excluded)
        r.Rock = splat.b;     // tint
        r.Coverage = splat.a; // surface tag
    }
    else
    {
        r.Height = evalLevelHeight(p, Push.Seed, LevelData);
        float4 vista = evalLevelVistaSurface(p, Push.Seed, Push.Features, LevelData, SurfaceMaterials);
        r.Soil = vista.x;
        r.Rock = vista.y;
        r.Coverage = vista.w;
    }
    Results[idx] = r;
}
