// Averages the baked bark down its texture chain, a little sharpened so that furrows stay dark as they get thin.
[[vk::binding(2, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> SurfaceOut;
[[vk::binding(3, 0)]] [[vk::image_format("r8")]] RWTexture2D<float> ToneOut;
[[vk::binding(4, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> SurfaceIn;
[[vk::binding(5, 0)]] [[vk::image_format("r8")]] RWTexture2D<float> ToneIn;

struct BarkMipPush
{
    float Sharpen;
};
[[vk::push_constant]] ConstantBuffer<BarkMipPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    SurfaceOut.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h) return;
    uint2 size = uint2(w, h) * 2u;
    float4 surface = 0.0, surfaceAround = 0.0;
    float tone = 0.0, toneAround = 0.0;
    for (uint i = 0u; i < 16u; i++)
    {
        uint2 o = uint2(i & 3u, i >> 2u);
        uint2 at = (tid.xy * 2u + o + size - 1u) % size; // the bark tiles
        bool inside = all(o >= 1u) && all(o <= 2u);
        float4 s = SurfaceIn[at];
        float t = ToneIn[at];
        surfaceAround += s * (1.0 / 16.0);
        toneAround += t * (1.0 / 16.0);
        if (!inside) continue;
        surface += s * 0.25;
        tone += t * 0.25;
    }
    SurfaceOut[tid.xy] = saturate(surface + Push.Sharpen * (surface - surfaceAround));
    ToneOut[tid.xy] = saturate(tone + Push.Sharpen * (tone - toneAround));
}
