// Traces what the smooth opaque surfaces in view reflect. The lit shaders blend it in (r3d_lighting's TracedReflection).
import r3d_rt_gather_common;
import r3d_rt_reflection;

[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D NormalRoughnessTex;
[[vk::binding(4, 0)]] RWTexture2D<float4> OutReflection; // rgb, 1 where a ray was traced

struct ReflectionPush
{
    float4x4 InvViewProj;
    float4 CameraPos;
    uint2 Size;
    uint Glossy; // whether r3d_rt_glossy does the rougher ones
};
[[vk::push_constant]] ConstantBuffer<ReflectionPush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;

    float depth = DepthTex.Load(int3(tid.xy, 0)).r;
    float4 nr = NormalRoughnessTex.Load(int3(tid.xy, 0));
    if (depth <= 1e-6 || dot(nr.xyz, nr.xyz) < 1e-4 || (Push.Glossy != 0u ? nr.w >= SharpEnd : MirrorWeight(nr.w) <= 0.0))
    {
        OutReflection[tid.xy] = float4(0.0);
        return;
    }

    float3 worldPos = RtGatherWorldPos(int2(tid.xy), depth, Push.Size, Push.InvViewProj);
    float3 toSurface = worldPos - Push.CameraPos.xyz;
    float dist = length(toSurface);
    float3 n = normalize(nr.xyz);
    float3 radiance;
    float3 dir = reflect(toSurface / dist, n);
    // A bumpy normal can face away, which would send the ray into the surface.
    float up = dot(dir, n);
    if (up < 0.01) dir = normalize(dir + n * (0.01 - up));
    TraceReflection(worldPos + n * lerp(0.02, 0.08, saturate(dist / 40.0)), dir, dist, 0.0, radiance);
    OutReflection[tid.xy] = float4(radiance, 1.0);
}
