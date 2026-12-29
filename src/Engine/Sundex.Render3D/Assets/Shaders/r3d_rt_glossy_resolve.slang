// Puts the denoised reflections of glossy surfaces into the picture of the mirrors' (r3d_rt_reflections), at full size.
import r3d_rt_gather_common;

[SpecializationConstant] const bool IndirectTiles = false;

[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] Sampler2D GlossyTex;               // at trace size
[[vk::binding(5, 0)]] Texture2D<uint2> GlossyDepthNormalTex;
[[vk::binding(6, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Reflection; // rgb, 1 where there is one
[[vk::binding(7, 0)]] StructuredBuffer<uint> ActiveTiles; // [0..2]=dispatch, [3]=count, [4..]=tileX|(tileY<<16)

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

static const uint MaxTileGroupsX = 65535u;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 groupId : SV_GroupID, uint3 gtid : SV_GroupThreadID)
{
    uint2 px;
    if (IndirectTiles)
    {
        uint tileIdx = groupId.y * MaxTileGroupsX + groupId.x;
        if (tileIdx >= ActiveTiles[3]) return;
        uint packedTile = ActiveTiles[4u + tileIdx];
        px = uint2(packedTile & 0xFFFFu, packedTile >> 16u) * 8u + gtid.xy;
    }
    else
    {
        if (ActiveTiles[3] == 0u) return;
        px = tid.xy;
    }

    if (any(px >= Push.FullSize)) return;
    float depth = DepthTex.Load(int3(px, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(px, 0));
    if (depth <= 1e-6 || dot(nr.xyz, nr.xyz) < 1e-4 || !IsGlossy(nr.w)) return;
    float4 mirror = Reflection[px];
    float share = mirror.a > 0.0 ? 1.0 - SharpWeight(nr.w) : 1.0;
    if (Push.HalfRes == 0u) // every glossy pixel has its own
    {
        Reflection[px] = float4(lerp(mirror.rgb, GlossyTex.Load(int3(px, 0)).rgb, share), 1.0);
        return;
    }
    float3 n = normalize(nr.xyz);
    float3 p = RtGatherWorldPos(int2(px), depth, Push.FullSize, Push.InvViewProj);
    float reach = max(0.02, 0.006 * length(p - Push.CameraPos.xyz));

    float2 at = (float2(px) - float2(RtGatherOffset(Push.FrameIndex))) * 0.5;
    int2 base = int2(floor(at));
    float2 f = at - float2(base);
    float4 sum = float4(0.0);
    for (uint i = 0u; i < 4u; i++)
    {
        int2 corner = int2(int(i & 1u), int(i >> 1u));
        int2 q = clamp(base + corner, int2(0), int2(Push.TraceSize) - 1);
        uint2 dn = GlossyDepthNormalTex.Load(int3(q, 0));
        float qDepth = asfloat(dn.y);
        if (qDepth <= 1e-6) continue;
        float3 qp = RtGatherWorldPos(RtGatherFullPixel(q, Push.FrameIndex, true, Push.FullSize), qDepth,
            Push.FullSize, Push.InvViewProj);
        float w = ((corner.x == 1 ? f.x : 1.0 - f.x) * (corner.y == 1 ? f.y : 1.0 - f.y) + 0.01)
            * pow(saturate(dot(n, UnpackRtNormal(dn.x))), 32.0) * exp(-abs(dot(qp - p, n)) / reach);
        sum += float4(GlossyTex.Load(int3(q, 0)).rgb, 1.0) * w;
    }
    if (sum.w > 1e-4) Reflection[px] = float4(lerp(mirror.rgb, sum.rgb / sum.w, share), 1.0);
}
