// Puts the denoised reflections of glossy surfaces into the picture of the mirrors' (r3d_rt_reflections), at full size.
import r3d_rt_gather_common;

[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] Sampler2D GlossyTex;       // at trace size
[[vk::binding(5, 0)]] Sampler2D GlossyDepthNormalTex;
[[vk::binding(6, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Reflection; // rgb, 1 where there is one

struct GlossyResolvePush
{
    float4x4 InvViewProj;
    float4 CameraPos;
    uint2 FullSize;
    uint2 TraceSize;
    uint FrameIndex;
    uint HalfRes;
};
[[vk::push_constant]] ConstantBuffer<GlossyResolvePush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.FullSize)) return;
    float depth = DepthTex.Load(int3(tid.xy, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(tid.xy, 0));
    if (depth <= 1e-6 || dot(nr.xyz, nr.xyz) < 1e-4 || !IsGlossy(nr.w)) return;
    float4 mirror = Reflection[tid.xy];
    float share = mirror.a > 0.0 ? 1.0 - SharpWeight(nr.w) : 1.0;
    if (Push.HalfRes == 0u) // every glossy pixel has its own
    {
        Reflection[tid.xy] = float4(lerp(mirror.rgb, GlossyTex.Load(int3(tid.xy, 0)).rgb, share), 1.0);
        return;
    }
    float3 n = normalize(nr.xyz);
    float3 p = RtGatherWorldPos(int2(tid.xy), depth, Push.FullSize, Push.InvViewProj);
    float reach = max(0.02, 0.006 * length(p - Push.CameraPos.xyz));

    float2 at = (float2(tid.xy) - float2(RtGatherOffset(Push.FrameIndex))) * 0.5;
    int2 base = int2(floor(at));
    float2 f = at - float2(base);
    float4 sum = float4(0.0);
    for (uint i = 0u; i < 4u; i++)
    {
        int2 corner = int2(int(i & 1u), int(i >> 1u));
        int2 q = clamp(base + corner, int2(0), int2(Push.TraceSize) - 1);
        float4 dn = GlossyDepthNormalTex.Load(int3(q, 0));
        if (dn.w <= 1e-6) continue;
        float3 qp = RtGatherWorldPos(RtGatherFullPixel(q, Push.FrameIndex, true, Push.FullSize), dn.w,
            Push.FullSize, Push.InvViewProj);
        float w = ((corner.x == 1 ? f.x : 1.0 - f.x) * (corner.y == 1 ? f.y : 1.0 - f.y) + 0.01)
            * pow(saturate(dot(n, dn.xyz)), 32.0) * exp(-abs(dot(qp - p, n)) / reach);
        sum += float4(GlossyTex.Load(int3(q, 0)).rgb, 1.0) * w;
    }
    if (sum.w > 1e-4) Reflection[tid.xy] = float4(lerp(mirror.rgb, sum.rgb / sum.w, share), 1.0);
}
