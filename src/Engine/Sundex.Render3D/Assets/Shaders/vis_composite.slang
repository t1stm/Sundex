// Puts the pixels that the visibility buffer's shading made once on all samples of a multisampled target.
[[vk::binding(2, 0)]] Texture2D<float4> Shaded;

[shader("vertex")]
float4 vertexMain(uint id : SV_VertexID) : SV_Position
{
    return float4(float2((id << 1) & 2, id & 2) * 2.0 - 1.0, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target0
{
    return Shaded.Load(int3(int2(position.xy), 0));
}
