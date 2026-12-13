// The nearest and farthest caster depth in each 32x32 texel tile of a sun cascade, for the lit shaders to skip the
// shadow filter where a tile settles it (CascadeSunShadow). Adapted from s&box's borealis_shadow_tiles_cs (MIT).
// One group per tile: each of the 32 lanes gathers eight 2x2 quads.
[[vk::binding(2, 0)]] Sampler2DArray ShadowDepth;
[[vk::binding(3, 0)]] RWTexture2D<float4> RawTiles;

struct TilePush { uint Cascade; uint TilesPerSide; uint2 Pad; };
[[vk::push_constant]] ConstantBuffer<TilePush> Push;

groupshared float2 sWaveMinMax[8];

[shader("compute")]
[numthreads(8, 4, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 lane : SV_GroupThreadID, uint index : SV_GroupIndex)
{
    uint w, h, layers;
    ShadowDepth.GetDimensions(w, h, layers);
    float2 invSize = 1.0 / float2(w, h);
    int2 base = int2(groupId.xy) * 32 + int2(lane.xy) * 2;

    float2 minMax = float2(1.0, 0.0);
    [unroll]
    for (int q = 0; q < 8; q++)
    {
        int2 quad = base + int2((q & 1) * 16, (q >> 1) * 8);
        float4 d = ShadowDepth.Gather(float3(float2(quad + 1) * invSize, float(Push.Cascade)));
        minMax = float2(min(minMax.x, min(min(d.x, d.y), min(d.z, d.w))), max(minMax.y, max(max(d.x, d.y), max(d.z, d.w))));
    }

    minMax = float2(WaveActiveMin(minMax.x), WaveActiveMax(minMax.y));
    uint laneCount = WaveGetLaneCount();
    if (laneCount < 32u)
    {
        uint waveIdx = index / laneCount;
        if (WaveIsFirstLane())
            sWaveMinMax[waveIdx] = minMax;
        GroupMemoryBarrierWithGroupSync();
        if (index != 0u) return;
        uint waveCount = (32u + laneCount - 1u) / laneCount;
        for (uint i = 1u; i < waveCount; i++)
            minMax = float2(min(minMax.x, sWaveMinMax[i].x), max(minMax.y, sWaveMinMax[i].y));
    }
    else if (index != 0u)
    {
        return;
    }
    RawTiles[int2(int(Push.Cascade * Push.TilesPerSide + groupId.x), int(groupId.y))] = float4(minMax, 0.0, 0.0);
}
