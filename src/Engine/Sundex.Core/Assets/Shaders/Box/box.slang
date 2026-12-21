import sundex;

// A CSS box: fill, per-side border, radius, a radial glow, frosted backdrop, outer/inset box-shadow,
// and an outline focus ring with offset. Drawn in one pass via signed distance fields.

struct DrawData
{
    float4x4 u_Model;
    float4 u_Color;
    float4 u_BorderColor;
    float4 u_Border;              // top, right, bottom, left
    float4 u_ScaleRadiusBackdrop; // box width, box height, radius, backdrop (negative: none)
    float4 u_GlowColor;
    float4 u_Glow;                // centre x, centre y, radius x, radius y; all fractions of the box
    float4 u_UvRect;
    float4 u_ShadowColor;
    float4 u_ShadowParams;        // offsetX, offsetY, blur, spread
    float4 u_OutlineColor;
    float4 u_Extra;               // pad, shadowInset (>0.5), outlineWidth, outlineOffset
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
    float2 boxSize = Draw.u_ScaleRadiusBackdrop.xy;
    float pad = Draw.u_Extra.x;
    float2 quadSize = boxSize + float2(pad * 2.0, pad * 2.0);
    o.vLocalPos = (input.aPosition.xy - 0.5) * quadSize;
    o.vUv = o.vLocalPos / max(boxSize, float2(1e-4, 1e-4)) + 0.5;
    o.position = mul(mul(float4(input.aPosition, 1.0), Draw.u_Model), View.ViewProjection);
    return o;
}

float roundedBoxSDF(float2 p, float2 b, float r)
{
    float2 d = abs(p) - b + r;
    return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0) - r;
}

// Exact signed distance to an isosceles triangle filling `size`, pointing up or down (S15 scrollbar arrows).
float sdIsoTriangle(float2 p, float2 size, bool pointDown)
{
    float2 q = float2(abs(p.x), pointDown ? -p.y : p.y) + float2(0.0, size.y * 0.5);
    float2 edge = float2(size.x * 0.5, size.y);
    float2 a = q - edge * clamp(dot(q, edge) / max(dot(edge, edge), 1e-4), 0.0, 1.0);
    float2 b = q - edge * float2(clamp(q.x / max(edge.x, 1e-4), 0.0, 1.0), 1.0);
    float d = min(dot(a, a), dot(b, b));
    float s = max(q.x * edge.y - q.y * edge.x, q.y - edge.y);
    return sqrt(d) * sign(s);
}

// Fast rational erf approximation (Abramowitz & Stegun 7.1.26) for CSS Gaussian box-shadow falloff.
float approxErf(float x)
{
    float s = sign(x);
    float a = abs(x);
    float t = 1.0 / (1.0 + 0.3275911 * a);
    float y = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * exp(-a * a);
    return s * y;
}

float shadowMask(float dist, float blur, float pixel)
{
    if (blur <= 0.01) return clamp(0.5 - dist / pixel, 0.0, 1.0);
    // CSS blur radius maps to Gaussian sigma ~ blur * 0.5.
    float sigma = max(blur * 0.5, 0.5);
    return clamp(0.5 * (1.0 - approxErf(dist / (sigma * 1.41421356))), 0.0, 1.0);
}

float4 overPremul(float4 top, float4 bottom)
{
    return top + bottom * (1.0 - top.a);
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float2 size = Draw.u_ScaleRadiusBackdrop.xy;
    float radius = min(Draw.u_ScaleRadiusBackdrop.z, min(size.x, size.y) * 0.5);
    float pixel = max(length(float2(ddx(input.vLocalPos.x), ddy(input.vLocalPos.y))) * 0.7071, 1e-4);

    // Triangle mode: -2 = up arrow, -3 = down arrow.
    if (Draw.u_ScaleRadiusBackdrop.w < -1.5)
    {
        float dist = sdIsoTriangle(input.vLocalPos, size, Draw.u_ScaleRadiusBackdrop.w < -2.5);
        float alpha = Draw.u_Color.a * clamp(0.5 - dist / pixel, 0.0, 1.0);
        return float4(Draw.u_Color.rgb, alpha);
    }

    float outer = roundedBoxSDF(input.vLocalPos, size * 0.5, radius);
    float boxCoverage = radius > 0.0 || Draw.u_Extra.x > 0.0
        ? clamp(0.5 - outer / pixel, 0.0, 1.0)
        : 1.0;

    float4 accum = float4(0.0);

    // 1. Outer box-shadow (drawn behind the box, masked outside the box silhouette).
    bool isInset = Draw.u_Extra.y > 0.5;
    if (!isInset && Draw.u_ShadowColor.a > 0.0)
    {
        float2 sp = input.vLocalPos - Draw.u_ShadowParams.xy;
        float spread = Draw.u_ShadowParams.w;
        float2 shHalf = max(size * 0.5 + spread, float2(0.0));
        float shRadius = clamp(radius + spread, 0.0, min(shHalf.x, shHalf.y));
        float shDist = roundedBoxSDF(sp, shHalf, shRadius);
        float shAlpha = shadowMask(shDist, Draw.u_ShadowParams.z, pixel) * Draw.u_ShadowColor.a * (1.0 - boxCoverage);
        accum = float4(Draw.u_ShadowColor.rgb * shAlpha, shAlpha);
    }

    // 2. Box body (backdrop + fill + radial glow + inset shadow + border).
    if (boxCoverage > 0.0)
    {
        float4 fill = Draw.u_Color;

        if (Draw.u_ScaleRadiusBackdrop.w >= 0.0)
        {
            float2 uv = Draw.u_UvRect.xy + clamp(input.vUv, 0.0, 1.0) * Draw.u_UvRect.zw;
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

        if (isInset && Draw.u_ShadowColor.a > 0.0)
        {
            float2 sp = input.vLocalPos - Draw.u_ShadowParams.xy;
            float spread = Draw.u_ShadowParams.w;
            float2 inHalf = max(size * 0.5 - spread, float2(0.0));
            float inRadius = clamp(radius - spread, 0.0, min(inHalf.x, inHalf.y));
            float inDist = -roundedBoxSDF(sp, inHalf, inRadius);
            float inAlpha = shadowMask(inDist, Draw.u_ShadowParams.z, pixel) * Draw.u_ShadowColor.a;
            float4 inPremul = float4(Draw.u_ShadowColor.rgb * inAlpha, inAlpha);
            float4 fillPremul = float4(fill.rgb * fill.a, fill.a);
            float4 combined = overPremul(inPremul, fillPremul);
            fill = combined.a > 1e-4 ? float4(combined.rgb / combined.a, combined.a) : float4(0.0);
        }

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

        float a = fill.a * boxCoverage;
        accum = overPremul(float4(fill.rgb * a, a), accum);
    }

    // 3. Focus ring / outline (drawn outside or inside the border without changing layout).
    float outlineW = Draw.u_Extra.z;
    if (outlineW > 0.0 && Draw.u_OutlineColor.a > 0.0)
    {
        float offset = Draw.u_Extra.w;
        float2 innerHalf = max(size * 0.5 + offset, float2(0.0));
        float2 outerHalf = max(size * 0.5 + offset + outlineW, float2(0.0));
        float innerR = clamp(radius + offset, 0.0, min(innerHalf.x, innerHalf.y));
        float outerR = clamp(radius + offset + outlineW, 0.0, min(outerHalf.x, outerHalf.y));
        float dOuter = roundedBoxSDF(input.vLocalPos, outerHalf, outerR);
        float dInner = roundedBoxSDF(input.vLocalPos, innerHalf, innerR);
        float ring = clamp(0.5 - dOuter / pixel, 0.0, 1.0) * clamp(0.5 + dInner / pixel, 0.0, 1.0);
        float oa = Draw.u_OutlineColor.a * ring;
        accum = overPremul(float4(Draw.u_OutlineColor.rgb * oa, oa), accum);
    }

    if (accum.a <= 1e-4) return float4(0.0);
    return float4(accum.rgb / accum.a, accum.a);
}
