// Multisampled frames with custom geometry: its motion, where it covers most of a pixel. The rest have theirs from
// vis_shade_*.
import vis_common;

[[vk::binding(3, 0)]] [[vk::image_format("r8ui")]] Texture2D<uint> PixelClasses;
[[vk::binding(4, 0)]] Sampler2DMS<float2> ForwardVelocity;
[[vk::binding(5, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> Velocity;

struct VisVelocityPush
{
    uint2 Size;
};
[[vk::push_constant]] ConstantBuffer<VisVelocityPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint2 pixel : SV_DispatchThreadID)
{
    if (any(pixel >= Push.Size)) return;
    uint pixelClass = PixelClasses.Load(int3(int2(pixel), 0));
    if (!CustomGeometryCoversMost(pixelClass)) return;
    Velocity[pixel] = ForwardVelocity.Load(int2(pixel), int(VisClassSample(pixelClass)));
}
