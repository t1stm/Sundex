// HDR color plus bloom, exposed, through the ACES fit, with display gamma.
[[vk::binding(2, 0)]] Sampler2D Hdr;
[[vk::binding(3, 0)]] Sampler2D Bloom;

struct TonemapPush { float Exposure; float BloomIntensity; float2 Pad; };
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

[shader("fragment")]
float4 fragmentMain(FullscreenVertex i) : SV_Target0
{
    float3 hdr = Hdr.SampleLevel(i.Uv, 0.0).rgb + Bloom.SampleLevel(i.Uv, 0.0).rgb * Push.BloomIntensity;
    return float4(pow(AcesFilm(hdr * Push.Exposure), 1.0 / 2.2), 1.0);
}
