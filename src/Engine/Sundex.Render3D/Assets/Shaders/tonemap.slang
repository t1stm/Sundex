// HDR color plus bloom, exposed, through the ACES fit, AgX or Tony McMapface, for an sRGB display.
[[vk::binding(2, 0)]] Sampler2D Hdr;
[[vk::binding(3, 0)]] Sampler2D Bloom;
[[vk::binding(4, 0)]] Sampler3D TonyLut;

// Curve: 0 for the ACES fit, 1 for AgX, 2 for AgX with its Punchy look, 3 for Tony McMapface, 4 for none
// (a debug view, only encoded for the display).
// HdrHeadroom: how many times brighter than white highlights get, 1 for an SDR display.
// NightVision: scene luminances where rods start and where they take over fully; zero is off.
struct TonemapPush { float Exposure; float BloomIntensity; uint Curve; float HdrHeadroom; float2 NightVision; float2 Pad2; };
[[vk::push_constant]] ConstantBuffer<TonemapPush> Push;

struct FullscreenVertex { float4 Pos : SV_Position; float2 Uv : TEXCOORD0; };

[shader("vertex")]
FullscreenVertex vertexMain(uint vid : SV_VertexID)
{
    float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
    FullscreenVertex o;
    o.Pos = float4(pts[vid], 0.0, 1.0);
    o.Uv = float2(pts[vid].x * 0.5 + 0.5, 0.5 - pts[vid].y * 0.5);
    return o;
}

float3 AcesFilm(float3 x)
{
    return saturate((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14));
}

// Troy Sobotka's AgX "Default Contrast" curve (github.com/sobotka/AgX-S2O3, AgX.py's equation_full_curve):
// two hyperbolic halves meeting at middle grey with slope 2, power 3 in the toe and 3.25 in the shoulder.
// The scales are equation_scale's results for those parameters.
float AgXCurve(float x)
{
    const float pivot = 10.0 / 16.5;
    bool toe = x < pivot;
    float power = toe ? 3.0 : 3.25;
    float scale = toe ? -0.512277382 : 0.541464156;
    float t = 2.0 * (x - pivot) / scale;
    return scale * t / pow(1.0 + pow(t, power), 1.0 / power) + 0.5;
}

// AgX's "AgX" view for sRGB displays (github.com/sobotka/AgX, config.ocio). Its output is already
// encoded for a 2.2-exponent display.
float3 AgX(float3 rgb)
{
    // The inset pulls the primaries towards white, so bright saturated light bleaches instead of clipping.
    const float3x3 inset = float3x3(
        0.842479062253094, 0.0784335999999992, 0.0792237451477643,
        0.0423282422610123, 0.878468636469772, 0.0791661274605434,
        0.0423756549057051, 0.0784336, 0.879142973793104);
    rgb = mul(inset, max(rgb, 0.0));
    // 16.5 stops of log2, from 10 below middle grey (0.18) to 6.5 above.
    float3 t = saturate((log2(max(rgb, 1e-10)) + 12.47393) / (4.026069 + 12.47393));
    return float3(AgXCurve(t.r), AgXCurve(t.g), AgXCurve(t.b));
}

// AgX's Punchy look (config.ocio): an ASC CDL with power 1.35 and saturation 1.4 on the AgX output,
// saturating around Rec. 709 luma.
float3 AgXPunchy(float3 agx)
{
    agx = pow(max(agx, 0.0), 1.35);
    float luma = dot(agx, float3(0.2126, 0.7152, 0.0722));
    return luma + 1.4 * (agx - luma);
}

// Tony McMapface (github.com/h3r2tic/tony-mc-mapface, MIT, Copyright 2023 Tomasz Stachowiak), after its
// tony_mc_mapface.hlsl: the LUT spans stimulus / (stimulus + 1), sampled at texel centres. Its output is
// display-linear.
float3 TonyMcMapface(float3 stimulus)
{
    float3 encoded = stimulus / (stimulus + 1.0);
    float3 uvw = encoded * (47.0 / 48.0) + 0.5 / 48.0;
    return TonyLut.SampleLevel(uvw, 0.0).rgb;
}

// Rod vision after Jensen et al. 2000: the darker a pixel, the more it shows as scotopic luminance (Larson et
// al. 1997) under a blue tint, so night foliage goes grey-blue while the moon and lanterns keep their colour.
float3 NightVision(float3 rgb, float2 range)
{
    // Linear sRGB to CIE XYZ.
    float x = dot(rgb, float3(0.4124, 0.3576, 0.1805));
    float y = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    float z = dot(rgb, float3(0.0193, 0.1192, 0.9505));
    if (y <= 0.0) return rgb;
    // Divided by D65 white's factor, so white keeps its luminance.
    float scotopic = y * max(1.33 * (1.0 + (y + z) / max(x, 1e-6)) - 1.68, 0.0) / 2.5731;
    float rods = 1.0 - smoothstep(log2(range.y), log2(range.x), log2(y));
    // Luminance 1.
    const float3 blueTint = float3(0.814, 1.0175, 1.3736);
    return lerp(rgb, scotopic * blueTint, rods);
}

float3 SrgbOetf(float3 linear)
{
    return select(linear <= 0.0031308, linear * 12.92, 1.055 * pow(linear, 1.0 / 2.4) - 0.055);
}

[shader("fragment")]
float4 fragmentMain(FullscreenVertex i) : SV_Target0
{
    float3 hdr = Hdr.SampleLevel(i.Uv, 0.0).rgb + Bloom.SampleLevel(i.Uv, 0.0).rgb * Push.BloomIntensity;
    if (Push.NightVision.x > 0.0) hdr = NightVision(max(hdr, 0.0), Push.NightVision);
    float3 exposed = max(hdr * Push.Exposure, 0.0);
    float3 color;
    switch (Push.Curve)
    {
    case 1u: color = AgX(exposed); break;
    case 2u: color = AgXPunchy(AgX(exposed)); break;
    case 3u: color = SrgbOetf(TonyMcMapface(exposed)); break;
    case 4u: color = SrgbOetf(saturate(exposed)); break;
    case 5u: color = exposed; break;
    default: color = pow(AcesFilm(exposed), 1.0 / 2.2); break;
    }
    // The curves end at white. For HDR, the light they squeeze in there, from 1 to 16 exposed, scales back up towards the
    // headroom. Scaling the curve's result keeps its hues, and the encoding's exponent turns the gain into a factor.
    if (Push.HdrHeadroom > 1.0 && Push.Curve != 5u)
    {
        float brightest = max(exposed.r, max(exposed.g, exposed.b));
        float highlight = smoothstep(0.0, 4.0, log2(max(brightest, 1e-6)));
        color *= pow(lerp(1.0, Push.HdrHeadroom, highlight), 1.0 / 2.2);
    }
    return float4(color, 1.0);
}
