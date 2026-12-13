// Each shadow tile's caster depth range widened over it and its eight neighbours, so a lit shader reading one tile
// covers any filter footprint up to a tile wide. Adapted from s&box's borealis_shadow_tiles_cs (MIT).
[[vk::binding(3, 0)]] RWTexture2D<float4> RawTiles;
[[vk::binding(4, 0)]] RWTexture2D<float4> Tiles;

struct TilePush { uint Cascade; uint TilesPerSide; uint2 Pad; };
[[vk::push_constant]] ConstantBuffer<TilePush> Push;

// z is the cascade.
[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    int n = int(Push.TilesPerSide);
    if (any(tid.xy >= uint(n))) return;
    int first = int(tid.z) * n;
    float2 minMax = float2(1.0, 0.0);
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 at = clamp(int2(tid.xy) + int2(x, y), 0, n - 1);
            float2 v = RawTiles[int2(first + at.x, at.y)].xy;
            minMax = float2(min(minMax.x, v.x), max(minMax.y, v.y));
        }
    }
    Tiles[int2(first + int(tid.x), int(tid.y))] = float4(minMax, 0.0, 0.0);
}
