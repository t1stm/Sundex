// Copies single-sample reversed-Z depth into a standalone R32F texture so transparent passes
// (e.g. water depth & refraction) can sample scene depth cleanly even when Samples == 1.
[[vk::binding(2, 0)]] Sampler2D<float> SrcDepth;
[[vk::binding(3, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> DstDepth;

struct DepthCopyPush
{
    uint2 Size;
    uint Pad0;
    uint Pad1;
};
[[vk::push_constant]] ConstantBuffer<DepthCopyPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;
    DstDepth[tid.xy] = SrcDepth.Load(int3(int2(tid.xy), 0)).r;
}
