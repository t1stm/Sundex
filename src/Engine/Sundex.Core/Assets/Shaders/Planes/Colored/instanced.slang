import sundex;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
    [[vk::location(1)]] float4 aModel0 : MODEL0;
    [[vk::location(2)]] float4 aModel1 : MODEL1;
    [[vk::location(3)]] float4 aModel2 : MODEL2;
    [[vk::location(4)]] float4 aModel3 : MODEL3;
    [[vk::location(5)]] float4 aRGBA : COLOR0;
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float4 vRGBA : COLOR0;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    float4x4 aModel = float4x4(input.aModel0, input.aModel1, input.aModel2, input.aModel3);
    o.position = mul(mul(float4(input.aPosition, 1.0), aModel), View.ViewProjection);
    o.vRGBA = input.aRGBA;
    return o;
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    return input.vRGBA;
}
