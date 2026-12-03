import sundex;

// A CSS box: fill, per-side border, radius, a radial glow, and optionally the frosted backdrop
// behind it. What ColoredPlane has no way to draw; a browser gets all of this from one rule.

struct DrawData
{
    float4x4 u_Model;
    float4 u_Color;
    float4 u_BorderColor;
    float4 u_Border;            // top, right, bottom, left
    float4 u_ScaleRadiusBackdrop; // width, height, radius, backdrop (negative: none)
    float4 u_GlowColor;
    float4 u_Glow;              // centre x, centre y, radius x, radius y; all fractions of the box
    float4 u_UvRect;
};

[[vk::binding(1)]]
ConstantBuffer<DrawData> Draw;

[[vk::binding(2)]]
Sampler2D uBackdrop;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 vLocalPos : TEXCOORD0;
    [[vk::location(1)]] float2 vUv : TEXCOORD1;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    o.vLocalPos = (input.aPosition.xy - 0.5) * Draw.u_ScaleRadiusBackdrop.xy;
    o.vUv = input.aPosition.xy;
    o.position = mul(mul(float4(input.aPosition, 1.0), Draw.u_Model), View.ViewProjection);
    return o;
}

float roundedBoxSDF(float2 p, float2 b, float r)
{
    float2 d = abs(p) - b + r;
    return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0) - r;
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float2 size = Draw.u_ScaleRadiusBackdrop.xy;
    float radius = min(Draw.u_ScaleRadiusBackdrop.z, min(size.x, size.y) * 0.5);

    float4 fill = Draw.u_Color;

    if (Draw.u_ScaleRadiusBackdrop.w >= 0.0)
    {
        float2 uv = Draw.u_UvRect.xy + input.vUv * Draw.u_UvRect.zw;
        float4 behind = uBackdrop.Sample(uv);
        fill = float4(lerp(behind.rgb, Draw.u_Color.rgb, Draw.u_Color.a), 1.0);
    }

    if (Draw.u_GlowColor.a > 0.0)
    {
        float2 uv = input.vUv;
        float t = length((uv - Draw.u_Glow.xy) / Draw.u_Glow.zw);
        float falloff = 1.0 - clamp(t / 0.62, 0.0, 1.0);
        fill.rgb = lerp(fill.rgb, Draw.u_GlowColor.rgb, Draw.u_GlowColor.a * falloff);
        fill.a = max(fill.a, Draw.u_GlowColor.a * falloff);
    }

    float outer = roundedBoxSDF(input.vLocalPos, size * 0.5, radius);
    float pixel = max(length(float2(ddx(input.vLocalPos.x), ddy(input.vLocalPos.y))) * 0.7071, 1e-4);

    float4 border = Draw.u_Border;
    if (border.x > 0.0 || border.y > 0.0 || border.z > 0.0 || border.w > 0.0)
    {
        float2 innerHalf = max((size - float2(border.w + border.y, border.x + border.z)) * 0.5, float2(0.0));
        float2 innerCentre = float2(border.w - border.y, border.x - border.z) * 0.5;
        float innerRadius = max(radius - max(max(border.x, border.y), max(border.z, border.w)), 0.0);
        float inner = roundedBoxSDF(input.vLocalPos - innerCentre, innerHalf, innerRadius);
        float edge = clamp(0.5 + inner / pixel, 0.0, 1.0);
        fill = lerp(fill, Draw.u_BorderColor, edge);
    }

    float4 color = fill;
    if (radius > 0.0) color.a *= clamp(0.5 - outer / pixel, 0.0, 1.0);
    return color;
}
