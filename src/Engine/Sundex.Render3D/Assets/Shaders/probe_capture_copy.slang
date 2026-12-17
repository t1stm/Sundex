// Copies one rendered linear-HDR probe face into a flat 6-face storage buffer (with horizontal flip to match Vulkan cubemap UV).
struct CopyPush
{
    uint Face;
    uint Size;
    uint Pad0;
    uint Pad1;
};
[[vk::push_constant]] ConstantBuffer<CopyPush> Push;
[[vk::binding(2, 0)]] Texture2D<float4> SrcFace;
[[vk::binding(3, 0)]] RWStructuredBuffer<float4> DstFaces;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.Size || tid.y >= Push.Size) return;
    int2 srcCoord = int2(int(Push.Size - 1u - tid.x), int(tid.y));
    float4 c = SrcFace.Load(int3(srcCoord, 0));
    uint dstIdx = (Push.Face * Push.Size + tid.y) * Push.Size + tid.x;
    DstFaces[dstIdx] = float4(max(c.rgb, float3(0.0)), 1.0);
}
