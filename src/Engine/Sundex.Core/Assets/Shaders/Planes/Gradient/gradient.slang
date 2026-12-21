import sundex;

#define MAX_STOPS 8
#define PI 3.14159265359

struct DrawData
{
    float4x4 u_Model;
    float4 u_ScaleAndBorderPx; // width, height, radius, opacity
    float4 u_Params;           // linear: (dirX, dirY, 0, 0); radial: (cx, cy, rx, ry)

    int u_GradientType;
    int u_GradientStopCount;

    float4 u_GradientColors[MAX_STOPS];
    float u_GradientStops[MAX_STOPS];
};

[[vk::binding(1)]]
ConstantBuffer<DrawData> Draw;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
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
    o.vUV = input.aPosition.xy;
    o.vLocalPos = (o.vUV - 0.5) * Draw.u_ScaleAndBorderPx.xy;
    o.position = mul(mul(float4(input.aPosition, 1.0), Draw.u_Model), View.ViewProjection);
    return o;
}

float4 getGradientColor(float t)
{
    if (Draw.u_GradientStopCount <= 0) return float4(0.0);
    if (Draw.u_GradientStopCount == 1) return Draw.u_GradientColors[0];

    t = clamp(t, 0.0, 1.0);

    if (t <= Draw.u_GradientStops[0]) return Draw.u_GradientColors[0];
    if (t >= Draw.u_GradientStops[Draw.u_GradientStopCount - 1]) return Draw.u_GradientColors[Draw.u_GradientStopCount - 1];

    for (int i = 0; i < MAX_STOPS - 1; i++)
    {
        if (i >= Draw.u_GradientStopCount - 1) break;

        float lower = Draw.u_GradientStops[i];
        float upper = Draw.u_GradientStops[i + 1];

        if (t <= upper)
        {
            float diff = upper - lower;
            float factor = diff > 0.0 ? (t - lower) / diff : 0.0;
            return lerp(Draw.u_GradientColors[i], Draw.u_GradientColors[i + 1], factor);
        }
    }
    return Draw.u_GradientColors[Draw.u_GradientStopCount - 1];
}

float roundedBoxSDF(float2 p, float2 b, float r)
{
    float2 d = abs(p) - b + r;
    return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0) - r;
}

/* Gradient noise from Jorge Jimenez's presentation: */
/* http://www.iryoku.com/next-generation-post-processing-in-call-of-duty-advanced-warfare */
float gradientNoise(float2 uv)
{
    return frac(52.9829189 * frac(dot(uv, float2(0.06711056, 0.00583715))));
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float t = 0.0;
    float4 color;

    if (Draw.u_GradientType == 0)
    {
        color = Draw.u_GradientColors[0];
    }
    else
    {
        if (Draw.u_GradientType == 1)
        {
            // CSS linear gradient along direction vector u_Params.xy across the box.
            float2 dir = Draw.u_Params.xy;
            float2 size = Draw.u_ScaleAndBorderPx.xy;
            float span = abs(size.x * dir.x) + abs(size.y * dir.y);
            t = dot(input.vLocalPos, dir) / max(span, 1e-4) + 0.5;
        }
        else if (Draw.u_GradientType == 2)
        {
            // CSS radial gradient with center (cx, cy) and radii (rx, ry) in box fractions.
            float2 center = Draw.u_Params.xy;
            float2 radii = max(Draw.u_Params.zw, float2(1e-4));
            t = length((input.vUV - center) / radii);
        }
        else if (Draw.u_GradientType == 3)
        {
            // conical
            t = atan2(input.vLocalPos.y, input.vLocalPos.x) / (2.0 * PI) + 0.5;
        }
        color = getGradientColor(t);
    }

    color.a *= Draw.u_ScaleAndBorderPx.w;

    float borderRadius = min(Draw.u_ScaleAndBorderPx.z, min(Draw.u_ScaleAndBorderPx.x, Draw.u_ScaleAndBorderPx.y) * 0.5);
    if (borderRadius > 0.0)
    {
        float dist = roundedBoxSDF(input.vLocalPos, Draw.u_ScaleAndBorderPx.xy * 0.5, borderRadius);
        float pixel = length(float2(ddx(dist), ddy(dist)));
        float alpha = clamp(0.5 - dist / max(pixel, 1e-4), 0.0, 1.0);
        color.a *= alpha;
    }

    float dither = (1.0 / 255.0) * gradientNoise(input.position.xy) - (0.5 / 255.0);
    color.rgb += dither;
    return color;
}
