import sundex;

// ===================================================
// Reference pixel shader for the Slug algorithm.
// This code is made available under the MIT License.
// Copyright 2017, by Eric Lengyel.
// ===================================================

// Translated to Slang from SlugPixelShader.hlsl in github.com/EricLengyel/Slug at be3c13e.
// Non-zero fill only, no SLUG_WEIGHT, and no flags in glyphData. The band texture is RGBA32F
// rather than an integer format, so its texels are read as floats and converted. The derivatives
// are taken in main, before the clip discard, and passed in. Sundex.Slug.Tests/SlugReference.cs
// is the same function in C#, checked against a ground-truth rasteriser there.

#define kLogGlyphTextureWidth 12
#define kTexelsPerGlyph 3 // SlugFontData.TexelsPerGlyph
#define kLogBandTextureWidth 12

[[vk::binding(2)]]
Sampler2D uCurves;

[[vk::binding(3)]]
Sampler2D uBands;

[[vk::binding(4)]]
Sampler2D uGlyphs;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
    [[vk::location(1)]] float3 aTranslateXYZ : TRANSLATE;
    [[vk::location(2)]] float2 aScale : SCALE;
    [[vk::location(3)]] float4 aColor : COLOR0;
    [[vk::location(4)]] float4 aClipRect : CLIPRECT;
    [[vk::location(5)]] uint aGlyphIndex : GLYPHINDEX; // TextCharacter.Glyph
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 vEmCoord : TEXCOORD0;
    [[vk::location(1)]] float4 vColor : COLOR0;
    [[vk::location(2)]] float2 vUIPosition : TEXCOORD1;
    [[vk::location(3)]] nointerpolation float4 vClipRect : TEXCOORD2;
    [[vk::location(4)]] nointerpolation float4 vBanding : TEXCOORD3;
    [[vk::location(5)]] nointerpolation float4 vGlyph : TEXCOORD4;
};

float4 GlyphTexel(int texel, uint glyphIndex)
{
    int index = int(glyphIndex) * kTexelsPerGlyph + texel;
    return uGlyphs.Load(int3(index & ((1 << kLogGlyphTextureWidth) - 1), index >> kLogGlyphTextureWidth, 0));
}

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    float4 emRect = GlyphTexel(0, input.aGlyphIndex);

    float4 ui_coords = float4(input.aPosition * float3(input.aScale, 1.0) + input.aTranslateXYZ, 1.0);
    o.position = mul(ui_coords, View.ViewProjection);

    o.vUIPosition = ui_coords.xy;
    o.vClipRect = input.aClipRect;
    o.vColor = input.aColor;
    o.vBanding = GlyphTexel(1, input.aGlyphIndex);
    o.vGlyph = GlyphTexel(2, input.aGlyphIndex);

    // The unit quad's y = 0 is its top edge in the Y-down UI, and the em box's top is its
    // largest y, so y flips here. emRect is (left, bottom, right, top).
    o.vEmCoord = float2(lerp(emRect.x, emRect.z, input.aPosition.x), lerp(emRect.w, emRect.y, input.aPosition.y));
    return o;
}

uint CalcRootCode(float y1, float y2, float y3)
{
    uint i1 = asuint(y1) >> 31U;
    uint i2 = asuint(y2) >> 30U;
    uint i3 = asuint(y3) >> 29U;

    uint shift = (i2 & 2U) | (i1 & ~2U);
    shift = (i3 & 4U) | (shift & ~4U);

    return ((0x2E74U >> shift) & 0x0101U);
}

float2 SolveHorizPoly(float4 p12, float2 p3)
{
    float2 a = p12.xy - p12.zw * 2.0 + p3;
    float2 b = p12.xy - p12.zw;
    float ra = 1.0 / a.y;
    float rb = 0.5 / b.y;

    float d = sqrt(max(b.y * b.y - a.y * p12.y, 0.0));
    float t1 = (b.y - d) * ra;
    float t2 = (b.y + d) * ra;

    if (abs(a.y) < 1.0 / 65536.0) t1 = t2 = p12.y * rb;

    return float2((a.x * t1 - b.x * 2.0) * t1 + p12.x, (a.x * t2 - b.x * 2.0) * t2 + p12.x);
}

float2 SolveVertPoly(float4 p12, float2 p3)
{
    float2 a = p12.xy - p12.zw * 2.0 + p3;
    float2 b = p12.xy - p12.zw;
    float ra = 1.0 / a.x;
    float rb = 0.5 / b.x;

    float d = sqrt(max(b.x * b.x - a.x * p12.x, 0.0));
    float t1 = (b.x - d) * ra;
    float t2 = (b.x + d) * ra;

    if (abs(a.x) < 1.0 / 65536.0) t1 = t2 = p12.x * rb;

    return float2((a.y * t1 - b.y * 2.0) * t1 + p12.y, (a.y * t2 - b.y * 2.0) * t2 + p12.y);
}

int2 CalcBandLoc(int2 glyphLoc, uint offset)
{
    int2 bandLoc = int2(glyphLoc.x + int(offset), glyphLoc.y);
    bandLoc.y += bandLoc.x >> kLogBandTextureWidth;
    bandLoc.x &= (1 << kLogBandTextureWidth) - 1;
    return bandLoc;
}

float CalcCoverage(float xcov, float ycov, float xwgt, float ywgt)
{
    float coverage = max(abs(xcov * xwgt + ycov * ywgt) / max(xwgt + ywgt, 1.0 / 65536.0), min(abs(xcov), abs(ycov)));
    return clamp(coverage, 0.0, 1.0);
}

float SlugRender(float2 renderCoord, float2 pixelsPerEm, float4 bandTransform, int4 glyphData)
{
    int curveIndex;
    int2 bandMax = glyphData.zw;
    int2 bandIndex = clamp(int2(renderCoord * bandTransform.xy + bandTransform.zw), int2(0, 0), bandMax);
    int2 glyphLoc = glyphData.xy;

    float xcov = 0.0;
    float xwgt = 0.0;

    uint2 hbandData = uint2(uBands.Load(int3(glyphLoc.x + bandIndex.y, glyphLoc.y, 0)).xy);
    int2 hbandLoc = CalcBandLoc(glyphLoc, hbandData.y);

    for (curveIndex = 0; curveIndex < int(hbandData.x); curveIndex++)
    {
        int2 curveLoc = int2(uBands.Load(int3(hbandLoc.x + curveIndex, hbandLoc.y, 0)).xy);
        float4 p12 = uCurves.Load(int3(curveLoc, 0)) - float4(renderCoord, renderCoord);
        float2 p3 = uCurves.Load(int3(curveLoc.x + 1, curveLoc.y, 0)).xy - renderCoord;

        if (max(max(p12.x, p12.z), p3.x) * pixelsPerEm.x < -0.5) break;

        uint code = CalcRootCode(p12.y, p12.w, p3.y);
        if (code != 0U)
        {
            float2 r = SolveHorizPoly(p12, p3) * pixelsPerEm.x;

            if ((code & 1U) != 0U)
            {
                xcov += clamp(r.x + 0.5, 0.0, 1.0);
                xwgt = max(xwgt, clamp(1.0 - abs(r.x) * 2.0, 0.0, 1.0));
            }

            if (code > 1U)
            {
                xcov -= clamp(r.y + 0.5, 0.0, 1.0);
                xwgt = max(xwgt, clamp(1.0 - abs(r.y) * 2.0, 0.0, 1.0));
            }
        }
    }

    float ycov = 0.0;
    float ywgt = 0.0;

    uint2 vbandData = uint2(uBands.Load(int3(glyphLoc.x + bandMax.y + 1 + bandIndex.x, glyphLoc.y, 0)).xy);
    int2 vbandLoc = CalcBandLoc(glyphLoc, vbandData.y);

    for (curveIndex = 0; curveIndex < int(vbandData.x); curveIndex++)
    {
        int2 curveLoc = int2(uBands.Load(int3(vbandLoc.x + curveIndex, vbandLoc.y, 0)).xy);
        float4 p12 = uCurves.Load(int3(curveLoc, 0)) - float4(renderCoord, renderCoord);
        float2 p3 = uCurves.Load(int3(curveLoc.x + 1, curveLoc.y, 0)).xy - renderCoord;

        if (max(max(p12.y, p12.w), p3.y) * pixelsPerEm.y < -0.5) break;

        uint code = CalcRootCode(p12.x, p12.z, p3.x);
        if (code != 0U)
        {
            float2 r = SolveVertPoly(p12, p3) * pixelsPerEm.y;

            if ((code & 1U) != 0U)
            {
                ycov -= clamp(r.x + 0.5, 0.0, 1.0);
                ywgt = max(ywgt, clamp(1.0 - abs(r.x) * 2.0, 0.0, 1.0));
            }

            if (code > 1U)
            {
                ycov += clamp(r.y + 0.5, 0.0, 1.0);
                ywgt = max(ywgt, clamp(1.0 - abs(r.y) * 2.0, 0.0, 1.0));
            }
        }
    }

    return CalcCoverage(xcov, ycov, xwgt, ywgt);
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    float2 pixelsPerEm = 1.0 / fwidth(input.vEmCoord);

    if (any(input.vClipRect != float4(0.0)) &&
        (input.vUIPosition.x < input.vClipRect.x || input.vUIPosition.x > input.vClipRect.z ||
         input.vUIPosition.y < input.vClipRect.y || input.vUIPosition.y > input.vClipRect.w))
        discard;

    float coverage = SlugRender(input.vEmCoord, pixelsPerEm, input.vBanding, int4(input.vGlyph));
    return float4(input.vColor.rgb, input.vColor.a * coverage);
}
