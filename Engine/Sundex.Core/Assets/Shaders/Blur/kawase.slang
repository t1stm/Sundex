// One pass of the dual Kawase blur, as picom draws it (src/backend/gl/blur.c): a downsample into a
// target half the source's size, or an upsample into one twice its size.

struct DrawData
{
    float4 u_Params; // sample offset in source texels, 1 for an upsample
};

[[vk::binding(1)]]
ConstantBuffer<DrawData> Draw;

[[vk::binding(2)]]
Sampler2D uSource;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 vUv : TEXCOORD0;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    o.vUv = input.aPosition.xy;
    o.position = float4(input.aPosition.x * 2.0 - 1.0, 1.0 - input.aPosition.y * 2.0, 0.0, 1.0);
    return o;
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    uint w, h;
    uSource.GetDimensions(w, h);
    float2 offset = Draw.u_Params.x / float2(float(w), float(h));

    if (Draw.u_Params.y > 0.0)
    {
        float4 sum = uSource.Sample(input.vUv + float2(-1.0, 0.0) * offset);
        sum += uSource.Sample(input.vUv + float2(-0.5, 0.5) * offset) * 2.0;
        sum += uSource.Sample(input.vUv + float2(0.0, 1.0) * offset);
        sum += uSource.Sample(input.vUv + float2(0.5, 0.5) * offset) * 2.0;
        sum += uSource.Sample(input.vUv + float2(1.0, 0.0) * offset);
        sum += uSource.Sample(input.vUv + float2(0.5, -0.5) * offset) * 2.0;
        sum += uSource.Sample(input.vUv + float2(0.0, -1.0) * offset);
        sum += uSource.Sample(input.vUv + float2(-0.5, -0.5) * offset) * 2.0;
        return sum / 12.0;
    }

    float4 sum = uSource.Sample(input.vUv) * 4.0;
    sum += uSource.Sample(input.vUv - float2(0.5, 0.5) * offset);
    sum += uSource.Sample(input.vUv + float2(0.5, 0.5) * offset);
    sum += uSource.Sample(input.vUv + float2(0.5, -0.5) * offset);
    sum += uSource.Sample(input.vUv - float2(0.5, -0.5) * offset);
    return sum / 8.0;
}
