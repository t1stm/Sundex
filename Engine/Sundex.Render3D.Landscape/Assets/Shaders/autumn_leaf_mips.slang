// Alpha-weighted box mipmap downsampling for the premultiplied RGBA16F autumn single-leaf atlas.
[[vk::binding(2, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> AtlasOut;
[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> AtlasIn;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    AtlasOut.GetDimensions(w, h);
    if (tid.x >= w || tid.y >= h)
        return;

    uint2 p = tid.xy * 2u;
    AtlasOut[tid.xy] = (
        AtlasIn[p] +
        AtlasIn[p + uint2(1u, 0u)] +
        AtlasIn[p + uint2(0u, 1u)] +
        AtlasIn[p + uint2(1u, 1u)]) * 0.25;
}
