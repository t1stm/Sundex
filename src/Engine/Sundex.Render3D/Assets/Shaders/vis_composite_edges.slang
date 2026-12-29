// After vis_composite, gives the samples of edge pixels their own surfaces' colors, in the 8x8 tiles that have such pixels.
import vis_common;

[[vk::binding(3, 0)]] StructuredBuffer<uint> EdgeTiles; // vis_classify_msaa
[[vk::binding(4, 0)]] [[vk::image_format("r8ui")]] Texture2D<uint> PixelClasses;
[[vk::binding(5, 0)]] Texture2D<uint> EdgeTable;
[[vk::binding(6, 0)]] StructuredBuffer<uint2> EdgePool; // three halves

struct VisCompositePush
{
    float2 PerPixel; // 2 / the target's size
};
[[vk::push_constant]] ConstantBuffer<VisCompositePush> Push;

// The indices are those of a quad: 0 1 2, 0 2 3.
[shader("vertex")]
float4 vertexMain(uint corner : SV_VertexID, uint instance : SV_InstanceID) : SV_Position
{
    uint tile = EdgeTiles[5u + instance];
    float2 pixel = (float2(tile & 0xFFFFu, tile >> 16u) + float2(corner == 1u || corner == 2u ? 1.0 : 0.0, corner >= 2u ? 1.0 : 0.0)) * 8.0;
    return float4(pixel.x * Push.PerPixel.x - 1.0, 1.0 - pixel.y * Push.PerPixel.y, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position, uint index : SV_SampleIndex) : SV_Target0
{
    int3 pixel = int3(int2(position.xy), 0);
    uint pixelClass = PixelClasses.Load(pixel);
    // The sky and what the forward pass draws come later, and other pixels have their color.
    if ((pixelClass & VisClassEdge) == 0u || (pixelClass & (1u << index)) == 0u) discard;
    uint entry = EdgeTable.Load(pixel);
    uint2 color = EdgePool[(entry >> 8u) + VisEdgeSlot(entry, index)];
    return float4(f16tof32(color.x), f16tof32(color.x >> 16u), f16tof32(color.y), 1.0);
}
