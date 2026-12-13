// The nearest of each pixel's depth samples (reversed-Z: the largest), for ambient occlusion (gtao_*). The depth
// prepass resolves to the farthest sample, for Hi-Z, but in foliage the surface a lit shader shades at a pixel is
// more often the nearer one.
[[vk::binding(2, 0)]] Sampler2DMS<float> Depth;
[[vk::binding(3, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> Nearest;

struct ScreenDepthPush { uint2 Size; uint Samples; uint Pad; };
[[vk::push_constant]] ConstantBuffer<ScreenDepthPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;
    float nearest = 0.0;
    for (uint s = 0u; s < Push.Samples; s++)
        nearest = max(nearest, Depth.Load(int2(tid.xy), int(s)).r);
    Nearest[tid.xy] = nearest;
}
