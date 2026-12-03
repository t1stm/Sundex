// A sky gradient with a sun disc, drawn at the far plane behind everything.
import sundex;

struct SkyPush { float4x4 InvViewProj; float3 SunDir; float Pad; };
[[vk::push_constant]] ConstantBuffer<SkyPush> Push;

struct SkyVertex { float4 Pos : SV_Position; float2 Ndc : TEXCOORD0; };

[shader("vertex")]
SkyVertex vertexMain(uint vid : SV_VertexID)
{
    float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
    SkyVertex o;
    o.Pos = float4(pts[vid], 0.0, 1.0); // depth 0 is the far plane in reversed Z
    o.Ndc = pts[vid];
    return o;
}

[shader("fragment")]
float4 fragmentMain(SkyVertex i) : SV_Target0
{
    float4 nearP = mul(float4(i.Ndc, 1.0, 1.0), Push.InvViewProj);
    float4 farP = mul(float4(i.Ndc, 0.5, 1.0), Push.InvViewProj);
    float3 dir = normalize(farP.xyz / farP.w - nearP.xyz / nearP.w);

    float3 horizon = float3(0.58, 0.72, 0.88);
    float3 zenith  = float3(0.14, 0.30, 0.62);
    float3 ground  = float3(0.20, 0.19, 0.18);
    float3 sky = dir.y >= 0.0
        ? lerp(horizon, zenith, pow(saturate(dir.y), 0.6))
        : lerp(horizon, ground, saturate(-dir.y * 6.0));

    float sunDot = saturate(dot(dir, -normalize(Push.SunDir)));
    sky += float3(1.0, 0.85, 0.6) * (pow(sunDot, 1500.0) * 40.0 + pow(sunDot, 12.0) * 0.25);
    return float4(sky, 1.0);
}
