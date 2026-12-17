// Average premultiplied attributes and area coverage down the texture chain.
[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorOut;
[[vk::binding(4, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> MaterialOut;
[[vk::binding(5, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorIn;
[[vk::binding(6, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> MaterialIn;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    ColorOut.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h)
        return;

    uint2 p = tid.xy * 2u;
    uint2 x = uint2(1u, 0u);
    uint2 y = uint2(0u, 1u);
    ColorOut[tid.xy] = (ColorIn[p] + ColorIn[p + x] + ColorIn[p + y] + ColorIn[p + 1u]) * 0.25;
    MaterialOut[tid.xy] = (MaterialIn[p] + MaterialIn[p + x] + MaterialIn[p + y] + MaterialIn[p + 1u]) * 0.25;
}
