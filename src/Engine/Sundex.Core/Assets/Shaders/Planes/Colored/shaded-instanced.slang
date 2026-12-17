import sundex;

// The editor's LineBatch rects (see ShadedRect): a flat fill unless the instance carries a
// shape - rounded corners, an outline in place of the fill, and a light over it. Everything is
// measured in px from the box's own edges, so a rect looks the same wherever it sits.

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
    [[vk::location(1)]] float4 aModel0 : MODEL0;
    [[vk::location(2)]] float4 aModel1 : MODEL1;
    [[vk::location(3)]] float4 aModel2 : MODEL2;
    [[vk::location(4)]] float4 aModel3 : MODEL3;
    [[vk::location(5)]] float4 aRGBA : COLOR0;
    [[vk::location(6)]] float4 aShape : TEXCOORD0;
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] nointerpolation float4 vRGBA : COLOR0;
    [[vk::location(1)]] nointerpolation float4 vShape : TEXCOORD0;
    [[vk::location(2)]] nointerpolation float2 vSize : TEXCOORD1;
    [[vk::location(3)]] float2 vLocal : TEXCOORD2;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    float4x4 aModel = float4x4(input.aModel0, input.aModel1, input.aModel2, input.aModel3);
    o.position = mul(mul(float4(input.aPosition, 1.0), aModel), View.ViewProjection);
    o.vRGBA = input.aRGBA;
    o.vShape = input.aShape;
    // The quad's size in px is the length of the model's first two axes - SetLine rotates
    // them, Set only scales, and a length reads both.
    o.vSize = float2(length(aModel[0].xyz), length(aModel[1].xyz));
    o.vLocal = (input.aPosition.xy - 0.5) * o.vSize;
    return o;
}

// Signed distance to a rounded box, negative inside.
float roundedBoxSDF(float2 p, float2 b, float r)
{
    float2 d = abs(p) - b + r;
    return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0) - r;
}

// The band an "inset 0 dy 0" box shadow paints: inside the box, outside the same box moved
// down by dy. A positive dy is the band along the top edge, a negative one the bottom's.
float insetBand(float2 p, float2 b, float r, float dy, float pixel)
{
    return clamp(0.5 + roundedBoxSDF(p - float2(0.0, dy), b, r) / pixel, 0.0, 1.0);
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float4 color = input.vRGBA;
    // Taken before any branch: derivatives are only defined in uniform control flow.
    float2 fw = fwidth(input.vLocal);
    if (all(input.vShape == float4(0.0))) return color;

    float pixel = max(max(fw.x, fw.y), 1e-4);
    float2 halfSize = input.vSize * 0.5;
    float2 p = input.vLocal;
    // A negative outline is a reach instead: the box runs that far past the quad's left edge,
    // so the quad draws only the right-hand end of it, rounded the way the whole box is.
    if (input.vShape.z < 0.0)
    {
        halfSize.x -= input.vShape.z * 0.5;
        p.x -= input.vShape.z * 0.5;
    }

    int bits = int(input.vShape.y);
    // The quarter this fragment is in picks its corner: 1 top-left, 2 top-right,
    // 4 bottom-right, 8 bottom-left. A corner left out of the mask stays square.
    int corner = p.y < 0.0 ? (p.x < 0.0 ? 1 : 2) : (p.x < 0.0 ? 8 : 4);
    float radius = (bits & corner) != 0 ? min(input.vShape.x, min(halfSize.x, halfSize.y)) : 0.0;

    // Coverage centred on the edge, one pixel wide - the same as colored.slang's.
    float dist = roundedBoxSDF(p, halfSize, radius);
    float alpha = clamp(0.5 - dist / pixel, 0.0, 1.0);
    // An outline keeps only the band inside the edge, dist in [-width, 0].
    if (input.vShape.z > 0.0) alpha *= clamp(0.5 + (dist + input.vShape.z) / pixel, 0.0, 1.0);
    color.a *= alpha;

    float s = input.vShape.w;
    if (s <= 0.0) return color;

    float3 c = color.rgb;
    float top = p.y + halfSize.y;
    float t = top / input.vSize.y;
    int light = (bits >> 4) & 3;
    if (light == 0)
    {
        // A note: white fading out by 55 % of the height, black growing in below it, a 2 px
        // lip along the bottom of a body tall enough to spare it, and a 1 px top highlight.
        c = lerp(c, float3(1.0), 0.16 * s * clamp(1.0 - t / 0.55, 0.0, 1.0));
        c = lerp(c, float3(0.0), 0.12 * s * clamp((t - 0.55) / 0.45, 0.0, 1.0));
        if (input.vSize.y >= 8.0) c = lerp(c, float3(0.0), 0.30 * s * insetBand(p, halfSize, radius, -2.0, pixel));
        c = lerp(c, float3(1.0), 0.28 * s * insetBand(p, halfSize, radius, 1.0, pixel));
    }
    else if (light == 1)
    {
        // A keyframe marker: lifted at the top, sunk at the bottom, and the same 2 px lip.
        c = lerp(lerp(c, float3(1.0), 0.18 * s), lerp(c, float3(0.0), 0.08 * s), t);
        c = lerp(c, float3(0.0), 0.30 * s * insetBand(p, halfSize, radius, -2.0, pixel));
    }
    else if (light == 2)
    {
        // A clip's body: a 3 px lip along its bottom.
        c = lerp(c, float3(0.0), 0.30 * s * insetBand(p, halfSize, radius, -3.0, pixel));
    }
    else
    {
        // A clip's name strip: a white light fading out by 18 px, and the clip's 1 px top highlight.
        c = lerp(c, float3(1.0), 0.14 * s * clamp(1.0 - top / 18.0, 0.0, 1.0));
        c = lerp(c, float3(1.0), 0.30 * s * insetBand(p, halfSize, radius, 1.0, pixel));
    }

    color.rgb = c;
    return color;
}
