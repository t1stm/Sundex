// Shadows of the point and spot lights for GPUs that don't trace rays: looks each light up in its shadow map
// (light_shadow_map) and writes the same bits per pixel as r3d_rt_light_shadows, at the same rate.
import r3d_common;
import r3d_lighting;
import r3d_light_shadow_map;

struct LightShadowInfo
{
    float4x4 InvViewProj;
    float MaxDistance;
    float NearPlane; // of the maps
    float Resolution;
    float Pad;
};
[[vk::binding(10, 0)]] ConstantBuffer<LightShadowInfo> Info;
[[vk::binding(11, 0)]] Sampler2D DepthTex;
[[vk::binding(12, 0)]] Sampler2DArrayShadow ShadowMaps; // six layers per map
[[vk::binding(13, 0)]] StructuredBuffer<uint> MapOfLight; // which map a light has, or NoMap
[[vk::binding(14, 0)]] RWStructuredBuffer<uint2> OutShadows; // light bits, depth they were looked up for

static const uint NoMap = ~0u;
// The trees in the maps stand still and only resemble the drawn ones, so what is this close to a surface doesn't shadow
// it, in meters.
static const float SelfShadowReach = 0.25;

bool LightVisible(uint map, float3 fromLight, float dist)
{
    float3 p = fromLight * max(1.0 - SelfShadowReach / dist, 0.0);
    uint face = LightShadowFace(p);
    float3 q = LightShadowFacePoint(p, face);
    if (q.z <= Info.NearPlane) return true;
    float2 uv = float2(0.5 + 0.5 * q.x / q.z, 0.5 - 0.5 * q.y / q.z);
    // Filtering stops at the face's edge, past which its map holds nothing.
    float halfTexel = 0.5 / Info.Resolution;
    uv = clamp(uv, halfTexel, 1.0 - halfTexel);
    return ShadowMaps.SampleCmpLevelZero(float3(uv, float(map * 6u + face)), Info.NearPlane / q.z) >= 0.5;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 size = uint2(Frame.ScreenProj.xy);
    uint2 px = Frame.Counts.z > 1u ? uint2(tid.x * 2u + (tid.y & 1u), tid.y) : tid.xy;
    if (any(px >= size)) return;

    float depth = DepthTex.Load(int3(int2(px), 0)).r;
    uint lit = ~0u;
    if (depth > 1e-6)
    {
        float2 fragCoord = float2(px) + 0.5;
        float2 uv = fragCoord / float2(size);
        float4 wp = mul(float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0), Info.InvViewProj);
        float3 worldPos = wp.xyz / max(wp.w, 1e-7);
        uint cluster = ClusterIndex(fragCoord, Frame.CameraPosNear.w / max(depth, 1e-7));
        uint count = length(worldPos - Frame.CameraPosNear.xyz) < Info.MaxDistance
            ? min(ClusterCounts[cluster], ShadowedLights) : 0u;
        for (uint i = 0u; i < count; i++)
        {
            uint light = ClusterIndices[cluster * MaxLightsPerCluster + i];
            uint map = MapOfLight[light];
            float4 bounds = LightBounds[light];
            float3 fromLight = worldPos - bounds.xyz;
            float d2 = dot(fromLight, fromLight);
            if (map == NoMap || d2 >= bounds.w * bounds.w) continue;
            if (!LightVisible(map, fromLight, sqrt(max(d2, 1e-6)))) lit &= ~(1u << i);
        }
    }
    OutShadows[px.y * size.x + px.x] = uint2(lit, asuint(depth));
}
