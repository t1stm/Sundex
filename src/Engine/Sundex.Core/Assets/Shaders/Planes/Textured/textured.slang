import sundex;

struct DrawData
{
    float4x4 u_Model;
    float4 u_ScaleAndBorderPx;
    float4 u_Color;
    float4 u_UvRect;
};

[[vk::binding(1)]]
ConstantBuffer<DrawData> Draw;

[[vk::binding(2)]]
Sampler2D uTexture;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
    [[vk::location(1)]] float2 aUV : TEXCOORD0;
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 vLocalPos : TEXCOORD0;
    [[vk::location(1)]] float2 vUV : TEXCOORD1;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    o.vLocalPos = (input.aPosition.xy - 0.5) * Draw.u_ScaleAndBorderPx.xy;
    o.vUV = Draw.u_UvRect.xy + input.aUV * Draw.u_UvRect.zw;
    o.position = mul(mul(float4(input.aPosition, 1.0), Draw.u_Model), View.ViewProjection);
    return o;
}

float roundedBoxSDF(float2 p, float2 b, float r)
{
    float2 d = abs(p) - b + r;
    return length(max(d, 0.0)) - r;
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float4 color = uTexture.Sample(input.vUV) * Draw.u_Color;
    // As CSS does, and box.slang: a radius past half the shorter side would flatten the ends.
    float borderRadius = min(Draw.u_ScaleAndBorderPx.z, min(Draw.u_ScaleAndBorderPx.x, Draw.u_ScaleAndBorderPx.y) * 0.5);

    if (borderRadius > 0.0)
    {
        float dist = roundedBoxSDF(input.vLocalPos, Draw.u_ScaleAndBorderPx.xy * 0.5, borderRadius);
        float pixel = length(float2(ddx(dist), ddy(dist)));
        float alpha = clamp(0.5 - dist / max(pixel, 1e-4), 0.0, 1.0);
        if (Draw.u_ScaleAndBorderPx.w > 0.5) color *= alpha;
        else color.a *= alpha;
    }

    return color;
}
