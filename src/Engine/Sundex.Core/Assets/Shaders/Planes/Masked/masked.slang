import sundex;

#define MAX_STOPS 8

// Composites a premultiplied offscreen texture through a CSS linear or radial alpha mask.

struct DrawData
{
    float4x4 u_Model;
    float4 u_ScaleAndBorderPx; // width, height, radius, opacity
    float4 u_UvRect;
    float4 u_MaskParams;       // linear: (dirX, dirY, 0, 0); radial: (cx, cy, rx, ry)
    int u_MaskType;            // 1 = linear, 2 = radial
    int u_StopCount;
    float4 u_Stops[MAX_STOPS]; // x = position (0..1), y = alpha (0..1)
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
    [[vk::location(1)]] float2 vMaskUV : TEXCOORD1;
    [[vk::location(2)]] float2 vTexUV : TEXCOORD2;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    o.vMaskUV = input.aPosition.xy;
    o.vLocalPos = (input.aPosition.xy - 0.5) * Draw.u_ScaleAndBorderPx.xy;
    o.vTexUV = Draw.u_UvRect.xy + input.aUV * Draw.u_UvRect.zw;
    o.position = mul(mul(float4(input.aPosition, 1.0), Draw.u_Model), View.ViewProjection);
    return o;
}

float evalMaskAlpha(float t)
{
    if (Draw.u_StopCount <= 0) return 1.0;
    if (Draw.u_StopCount == 1) return Draw.u_Stops[0].y;

    t = clamp(t, 0.0, 1.0);
    if (t <= Draw.u_Stops[0].x) return Draw.u_Stops[0].y;
    if (t >= Draw.u_Stops[Draw.u_StopCount - 1].x) return Draw.u_Stops[Draw.u_StopCount - 1].y;

    for (int i = 0; i < MAX_STOPS - 1; i++)
    {
        if (i >= Draw.u_StopCount - 1) break;
        float lower = Draw.u_Stops[i].x;
        float upper = Draw.u_Stops[i + 1].x;
        if (t <= upper)
        {
            float diff = upper - lower;
            float factor = diff > 0.0 ? (t - lower) / diff : 0.0;
            return lerp(Draw.u_Stops[i].y, Draw.u_Stops[i + 1].y, factor);
        }
    }
    return Draw.u_Stops[Draw.u_StopCount - 1].y;
}

float roundedBoxSDF(float2 p, float2 b, float r)
{
    float2 d = abs(p) - b + r;
    return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0) - r;
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float4 color = uTexture.Sample(input.vTexUV);

    float t = 0.0;
    if (Draw.u_MaskType == 1)
    {
        float2 dir = Draw.u_MaskParams.xy;
        float2 size = Draw.u_ScaleAndBorderPx.xy;
        float span = abs(size.x * dir.x) + abs(size.y * dir.y);
        t = dot(input.vLocalPos, dir) / max(span, 1e-4) + 0.5;
    }
    else if (Draw.u_MaskType == 2)
    {
        float2 center = Draw.u_MaskParams.xy;
        float2 radii = max(Draw.u_MaskParams.zw, float2(1e-4));
        t = length((input.vMaskUV - center) / radii);
    }

    float alpha = evalMaskAlpha(t) * Draw.u_ScaleAndBorderPx.w;

    float borderRadius = min(Draw.u_ScaleAndBorderPx.z, min(Draw.u_ScaleAndBorderPx.x, Draw.u_ScaleAndBorderPx.y) * 0.5);
    if (borderRadius > 0.0)
    {
        float dist = roundedBoxSDF(input.vLocalPos, Draw.u_ScaleAndBorderPx.xy * 0.5, borderRadius);
        float pixel = length(float2(ddx(dist), ddy(dist)));
        alpha *= clamp(0.5 - dist / max(pixel, 1e-4), 0.0, 1.0);
    }

    // Premultiplied texture: scale all 4 channels by mask alpha.
    return color * alpha;
}
