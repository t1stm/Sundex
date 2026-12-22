// Averages the baked ground down its texture chain, a little sharpened so that it keeps its contrast further away.
[[vk::binding(2, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> SurfaceOut;
[[vk::binding(3, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> ColorOut;
[[vk::binding(4, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> SurfaceIn;
[[vk::binding(5, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> ColorIn;

struct GroundMipPush
{
    float Sharpen;
};
[[vk::push_constant]] ConstantBuffer<GroundMipPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    SurfaceOut.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h) return;
    uint2 size = uint2(w, h) * 2u;
    float4 surface = 0.0, surfaceAround = 0.0;
    float4 color = 0.0, colorAround = 0.0;
    for (uint i = 0u; i < 16u; i++)
    {
        uint2 o = uint2(i & 3u, i >> 2u);
        uint2 at = (tid.xy * 2u + o + size - 1u) % size; // the ground tiles
        bool inside = all(o >= 1u) && all(o <= 2u);
        float4 s = SurfaceIn[at];
        float4 t = ColorIn[at];
        surfaceAround += s * (1.0 / 16.0);
        colorAround += t * (1.0 / 16.0);
        if (!inside) continue;
        surface += s * 0.25;
        color += t * 0.25;
    }
    SurfaceOut[tid.xy] = saturate(surface + Push.Sharpen * (surface - surfaceAround));
    ColorOut[tid.xy] = saturate(color + Push.Sharpen * (color - colorAround));
}
