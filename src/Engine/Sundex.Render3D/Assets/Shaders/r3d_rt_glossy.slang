// Traces what opaque surfaces between smooth and rough reflect, one ray per traced pixel in a random direction of the
// surface's lobe. Smoother ones are left to r3d_rt_reflections. r3d_rt_glossy_temporal takes the noise out.
import r3d_rt_gather_common;
import r3d_rt_reflection;

[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] RWTexture2D<float4> OutRaw;         // rgb, distance to the hit
[[vk::binding(5, 0)]] RWTexture2D<float4> OutDepthNormal; // normal, depth; 0 where no ray was traced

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
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.TraceSize)) return;
    int2 px = RtGatherFullPixel(int2(tid.xy), Push.FrameIndex, Push.HalfRes != 0u, Push.FullSize);
    float depth = DepthTex.Load(int3(px, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(px, 0));
    if (depth <= 1e-6 || dot(nr.xyz, nr.xyz) < 1e-4 || !IsGlossy(nr.w))
    {
        OutRaw[tid.xy] = float4(0.0);
        OutDepthNormal[tid.xy] = float4(0.0);
        return;
    }

    float3 p = RtGatherWorldPos(px, depth, Push.FullSize, Push.InvViewProj);
    float3 toSurface = p - Push.CameraPos.xyz;
    float dist = length(toSurface);
    float3 n = normalize(nr.xyz);
    OutDepthNormal[tid.xy] = float4(n, depth);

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
