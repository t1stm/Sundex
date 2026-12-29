// The normal, roughness and depth that the passes before the shading read, where custom geometry covers most of a pixel. Without
// MULTISAMPLED, most of it draws its normals there itself, which leaves what has them in the visibility buffer.
import r3d_common;
import vis_common;

#ifdef MULTISAMPLED
[[vk::binding(3, 0)]] Sampler2DMS<uint2> VisBuffer;
[[vk::binding(4, 0)]] Sampler2DMS<float> Depth;
[[vk::binding(5, 0)]] Sampler2DMS<float4> CustomNormals; // of geometry that isn't in the visibility buffer
[[vk::binding(6, 0)]] [[vk::image_format("r8ui")]] Texture2D<uint> PixelClasses;
[[vk::binding(7, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> OutDominantDepth;
#else
[[vk::binding(3, 0)]] Texture2D<uint2> VisBuffer;
[[vk::binding(4, 0)]] Texture2D<float> Depth;
#endif
[[vk::binding(15, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutNormalRoughness;

struct VisEmitPush
{
    uint2 Size;
};
[[vk::push_constant]] ConstantBuffer<VisEmitPush> EmitPush; // r3d_common has a Push

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint2 pixel : SV_DispatchThreadID)
{
    if (any(pixel >= EmitPush.Size)) return;
#ifdef MULTISAMPLED
    uint pixelClass = PixelClasses.Load(int3(int2(pixel), 0));
    if (!CustomGeometryCoversMost(pixelClass)) return;
    int s = int(VisClassSample(pixelClass));
    uint2 vis = VisBuffer.Load(int2(pixel), s);
    float depth = Depth.Load(int2(pixel), s);
    OutDominantDepth[pixel] = depth;
    if (!IsForwardPixel(vis) || !ShowsForwardPixel(vis, depth))
    {
        float4 nr = CustomNormals.Load(int2(pixel), s);
        float lengthSq = dot(nr.xyz, nr.xyz);
        OutNormalRoughness[pixel] = float4(lengthSq > 1e-8 ? nr.xyz * rsqrt(lengthSq) : float3(0.0), nr.w);
        return;
    }
#else
    uint2 vis = VisBuffer.Load(int3(int2(pixel), 0));
    if (!IsForwardPixel(vis) || !ShowsForwardPixel(vis, Depth.Load(int3(int2(pixel), 0)))) return;
#endif
    OutNormalRoughness[pixel] = ForwardPixelNormalRoughness(vis);
}
