// For each 8x8 pixel tile, how far the shown picture would be off if pairs of pixels shared one color: side by side in
// x, one above the other in y. The next frame picks its shading rates from it (shading_rate.slang).
[[vk::binding(2, 0)]] Sampler2D Hdr;
[[vk::binding(3, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> Errors;

struct ShadingErrorPush { uint2 Size; float Exposure; uint Pad; };
[[vk::push_constant]] ConstantBuffer<ShadingErrorPush> Push;

// The ACES curve of tonemap.slang, encoded for the display, so that an error counts as much as the eye sees of it.
float3 Shown(uint2 pixel)
{
    float3 x = max(Hdr.Load(int3(min(pixel, Push.Size - 1u), 0)).rgb * Push.Exposure, 0.0);
    return pow(saturate((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14)), 1.0 / 2.2);
}

float Squared(float3 difference)
{
    return dot(difference * difference, float3(0.2126, 0.7152, 0.0722));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy * 8u >= Push.Size)) return;

    // Between the pixels of a 2x2 block, and between neighbouring blocks. A tile that was shaded coarsely has no
    // difference inside its blocks, but still shows new detail between them.
    float2 inside = 0.0, between = 0.0;
    float3 blocks[4][4];
    [unroll] for (uint y = 0u; y < 4u; y++)
    [unroll] for (uint x = 0u; x < 4u; x++)
    {
        uint2 p = tid.xy * 8u + uint2(x, y) * 2u;
        float3 a = Shown(p), b = Shown(p + uint2(1u, 0u)), c = Shown(p + uint2(0u, 1u)), d = Shown(p + uint2(1u, 1u));
        inside += float2(Squared(b - a) + Squared(d - c), Squared(c - a) + Squared(d - b));
        blocks[y][x] = (a + b + c + d) * 0.25;
        if (x > 0u) between.x += Squared(blocks[y][x] - blocks[y][x - 1u]);
        if (y > 0u) between.y += Squared(blocks[y][x] - blocks[y - 1u][x]);
    }
    // A pixel is off by half of its pair's difference. Blocks lie two pixels apart, so a slope shows twice there.
    Errors[tid.xy] = max(sqrt(inside / 32.0) * 0.5, sqrt(between / 12.0) * 0.25);
}
