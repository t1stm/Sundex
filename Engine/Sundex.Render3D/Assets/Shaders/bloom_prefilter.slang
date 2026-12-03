// Keeps the HDR color above the bloom threshold, with a soft knee, at half resolution.
[[vk::binding(2, 0)]] Sampler2D Hdr;

struct BloomPush { float Threshold; float Knee; float Clamp; float Pad; };
[[vk::push_constant]] ConstantBuffer<BloomPush> Push;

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

[shader("fragment")]
float4 fragmentMain(FullscreenVertex i) : SV_Target0
{
    // A bilinear tap at a half-resolution texel center averages the 2x2 source texels.
    float3 c = min(Hdr.SampleLevel(i.Uv, 0.0).rgb, Push.Clamp);
    float brightness = max(c.r, max(c.g, c.b));
    float soft = clamp(brightness - Push.Threshold + Push.Knee, 0.0, 2.0 * Push.Knee);
    soft = soft * soft / (4.0 * Push.Knee + 1e-5);
    float contribution = max(soft, brightness - Push.Threshold) / max(brightness, 1e-5);
    return float4(c * contribution, 1.0);
}
