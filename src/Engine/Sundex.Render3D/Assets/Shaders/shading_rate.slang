// Picks how many pixels share a shaded color, from last frame's error there (shading_error.slang). It decides only the
// rate; no color comes from another frame.
[[vk::binding(2, 0)]] Sampler2D Depth;
[[vk::binding(3, 0)]] Sampler2D Errors;
[[vk::binding(4, 0)]] [[vk::image_format("r8ui")]] RWTexture2D<uint> Rates;

struct ShadingRatePush
{
    float4x4 ClipToPrevClip; // this frame's unjittered clip space to last frame's
    uint2 Size;
    uint TexelSize;          // pixels along a side of a rate texel, a multiple of 8
    float MaxError;          // negative shades every pixel
    uint Frame;
    uint RefreshFrames;
};
[[vk::push_constant]] ConstantBuffer<ShadingRatePush> Push;

// log2(width) << 2 | log2(height)
static const uint RateFull = 0u;
static const uint Rate1x2 = 1u;
static const uint Rate2x1 = 4u;
static const uint Rate2x2 = 5u;

uint PickRate(uint2 texel)
{
    // Now and then every tile is shaded in full, as a coarse one hides some of the detail that would end it.
    uint turn = (texel.x & 3u) | ((texel.y & 3u) << 2u);
    if ((turn + Push.Frame) % Push.RefreshFrames == 0u) return RateFull;

    uint2 pixel = min(texel * Push.TexelSize + Push.TexelSize / 2u, Push.Size - 1u);
    float2 uv = (float2(pixel) + 0.5) / float2(Push.Size);
    float4 prev = mul(float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, Depth.Load(int3(pixel, 0)).r, 1.0), Push.ClipToPrevClip);
    if (prev.w <= 0.0) return RateFull;
    float2 prevUv = prev.xy / prev.w * float2(0.5, -0.5) + 0.5;
    if (any(prevUv < 0.0) || any(prevUv >= 1.0)) return RateFull;

    // The tiles that the texel covered last frame. A camera at rest reads only its own.
    float2 center = prevUv * float2(Push.Size);
    float reach = 0.5 * float(Push.TexelSize) - 1.0;
    int2 last = int2((Push.Size + 7u) / 8u) - 1;
    int2 from = clamp(int2(floor((center - reach) / 8.0)), 0, last);
    int2 to = clamp(int2(floor((center + reach) / 8.0)), 0, last);
    float2 error = 0.0;
    for (int y = from.y; y <= to.y; y++)
        for (int x = from.x; x <= to.x; x++)
            error = max(error, Errors.Load(int3(x, y, 0)).rg);

    if (length(error) <= Push.MaxError) return Rate2x2;
    if (min(error.x, error.y) > Push.MaxError) return RateFull;
    return error.x < error.y ? Rate2x1 : Rate1x2;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy * Push.TexelSize >= Push.Size)) return;
    Rates[tid.xy] = Push.MaxError < 0.0 ? RateFull : PickRate(tid.xy);
}
