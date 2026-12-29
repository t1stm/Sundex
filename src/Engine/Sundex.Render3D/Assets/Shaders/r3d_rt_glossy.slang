// Traces what opaque surfaces between smooth and rough reflect, one ray per traced pixel in a random direction of the
// surface's lobe. Smoother ones are left to r3d_rt_reflections. Appends non-empty 8x8 tiles to ActiveTiles so temporal,
// à-trous, and full-res resolve passes skip empty non-glossy tiles via DispatchIndirect.
import r3d_rt_gather_common;
import r3d_rt_reflection;

[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] RWTexture2D<float4> OutRaw;                                       // rgb, distance to the hit
[[vk::binding(5, 0)]] [[vk::image_format("rg32ui")]] RWTexture2D<uint2> OutDepthNormal; // packed oct N, depth; 0 where no ray was traced
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> ActiveTiles; // [0..2]=dispatch, [3]=count, [4..]=tileX|(tileY<<16)

struct GlossyPush
{
    float4x4 InvViewProj;
    float4 CameraPos;
    uint2 FullSize;
    uint2 TraceSize;
    uint FrameIndex;
    uint HalfRes;
};
[[vk::push_constant]] ConstantBuffer<GlossyPush> Push;

static const uint MaxTileGroupsX = 65535u;
groupshared uint sHasGlossy;

// A microfacet normal that is visible from v, with its share of what GGX shows of the surface, in the surface's frame (z is
// the normal). After Dupuy and Benyoub 2023, "Sampling Visible GGX Normals with Spherical Caps".
float3 VisibleNormal(float3 v, float alpha, float2 xi)
{
    float3 stretched = normalize(float3(v.xy * alpha, v.z));
    float phi = 2.0 * 3.14159265 * xi.x;
    float z = (1.0 - xi.y) * (1.0 + stretched.z) - stretched.z;
    float r = sqrt(saturate(1.0 - z * z));
    float3 h = float3(r * cos(phi), r * sin(phi), z) + stretched;
    return normalize(float3(h.xy * alpha, max(h.z, 1e-6)));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID, uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane == 0u) sHasGlossy = 0u;
    GroupMemoryBarrierWithGroupSync();

    bool inside = all(tid.xy < Push.TraceSize);
    bool isGlossy = false;
    int2 px = int2(0);
    float depth = 0.0;
    float4 nr = float4(0.0);

    if (inside)
    {
        px = RtGatherFullPixel(int2(tid.xy), Push.FrameIndex, Push.HalfRes != 0u, Push.FullSize);
        depth = DepthTex.Load(int3(px, 0)).r;
        nr = NormalRoughnessTex.Load(int3(px, 0));
        isGlossy = depth > 1e-6 && dot(nr.xyz, nr.xyz) >= 1e-4 && IsGlossy(nr.w);
    }

    if (WaveActiveAnyTrue(isGlossy) && WaveIsFirstLane())
        InterlockedOr(sHasGlossy, 1u);
    GroupMemoryBarrierWithGroupSync();

    if (lane == 0u && sHasGlossy != 0u)
    {
        uint slot;
        InterlockedAdd(ActiveTiles[3], 1u, slot);
        ActiveTiles[4u + slot] = groupId.x | (groupId.y << 16u);
        uint count = slot + 1u;
        InterlockedMax(ActiveTiles[0], min(count, MaxTileGroupsX));
        InterlockedMax(ActiveTiles[1], (count + MaxTileGroupsX - 1u) / MaxTileGroupsX);
    }

    if (!inside) return;
    if (!isGlossy)
    {
        OutDepthNormal[tid.xy] = uint2(0u, 0u);
        return;
    }

    float3 p = RtGatherWorldPos(px, depth, Push.FullSize, Push.InvViewProj);
    float3 toSurface = p - Push.CameraPos.xyz;
    float dist = length(toSurface);
    float3 n = normalize(nr.xyz);
    OutDepthNormal[tid.xy] = PackRtDepthNormal(n, depth);

    float3 t = normalize(abs(n.y) < 0.99 ? cross(float3(0.0, 1.0, 0.0), n) : cross(float3(1.0, 0.0, 0.0), n));
    float3 b = cross(n, t);
    float3 toEye = -toSurface / dist;
    float3 v = float3(dot(toEye, t), dot(toEye, b), max(dot(toEye, n), 0.02)); // a bumpy normal can face away
    v = normalize(v);
    float3 h = VisibleNormal(v, nr.w * nr.w, RtGatherNoise(tid.xy, Push.FrameIndex));
    float3 l = 2.0 * dot(v, h) * h - v;
    // A ray into the surface would have bounced again. Turned up, it shows about the light that this would bring.
    l.z = abs(l.z);
    float3 dir = normalize(t * l.x + b * l.y + n * max(l.z, 0.01));

    float3 radiance;
    float hitDistance;
    // One pixel stands for a part of the lobe, so the ray looks at correspondingly smaller mips.
    TraceReflection<1>(p + n * lerp(0.02, 0.08, saturate(dist / 40.0)), dir, dist, 0.25 * nr.w * nr.w, radiance, hitDistance);
    OutRaw[tid.xy] = float4(radiance, hitDistance);
}
