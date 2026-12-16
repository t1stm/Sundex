// The finished window, encoded like an SDR one but with highlights above 1, for an HDR10 display.
[[vk::binding(2, 0)]] Sampler2D Window;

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

static const float WhiteNits = 203.0; // ITU-R BT.2408's diffuse white, which desktops show at their SDR brightness

// SMPTE ST 2084: light, as a fraction of 10,000 nits, to the signal.
float3 PqEncode(float3 light)
{
    float3 p = pow(saturate(light), 0.1593017578125);
    return pow((0.8359375 + 18.8515625 * p) / (1.0 + 18.6875 * p), 78.84375);
}

[shader("fragment")]
float4 fragmentMain(FullscreenVertex i) : SV_Target0
{
    // A 2.2 exponent, as an SDR display decodes it.
    float3 bt709 = pow(max(Window.SampleLevel(i.Uv, 0.0).rgb, 0.0), 2.2);
    const float3x3 toBt2020 = float3x3(
        0.627404, 0.329283, 0.043313,
        0.069097, 0.919540, 0.011362,
        0.016391, 0.088013, 0.895595);
    return float4(PqEncode(mul(toBt2020, bt709) * (WhiteNits / 10000.0)), 1.0);
}
