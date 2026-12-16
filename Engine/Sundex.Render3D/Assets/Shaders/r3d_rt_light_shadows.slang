// Ray-traced shadows for the point and spot lights. Each pixel traces a ray to every light in its cluster that reaches
// it and keeps a bit per light, in the order of the cluster's list: 1 when nothing blocks the light. The lit shaders
// read the bits with GatherLightShadows (r3d_lighting).
import sundex_bindless;
import r3d_rt_common;
import r3d_rt_hit;

static const uint ClusterX = 16u;
static const uint ClusterY = 9u;
static const uint ClusterZ = 24u;
static const uint MaxLightsPerCluster = 64u;
static const uint ShadowedLights = 32u;
static const float SelfHitReach = 0.25; // meters
static const uint ClosedMask = RT_MASK_MESH_POOL | RT_MASK_TREE_STEM_DETAIL;
static const uint LightShadowMask = ClosedMask | RT_MASK_TERRAIN | RT_MASK_TREE_LEAF_DETAIL;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] StructuredBuffer<RtLightShade> LightShades;
[[vk::binding(5, 0)]] StructuredBuffer<uint> ClusterCounts;
[[vk::binding(6, 0)]] StructuredBuffer<uint> ClusterIndices;
[[vk::binding(7, 0)]] Sampler2D DepthTex;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] RWStructuredBuffer<uint2> OutShadows; // light bits, depth they were traced for

struct LightShadowPush
{
    float4x4 InvViewProj;
    uint Width;
    uint Height;
    uint RecordCount;
    float SourceRadius;
    float MaxDistance;
    float Pad0;
    float Pad1;
    float Pad2;
};
[[vk::push_constant]] ConstantBuffer<LightShadowPush> Push;

// Must match ClusterIndex in r3d_lighting, as the bits follow that cluster's light list.
uint ClusterIndex(float2 fragCoord, float viewDepth)
{
    uint x = min(uint(fragCoord.x / Frame.ScreenProj.x * float(ClusterX)), ClusterX - 1u);
    uint y = min(uint(fragCoord.y / Frame.ScreenProj.y * float(ClusterY)), ClusterY - 1u);
    float slice = log(max(viewDepth, Frame.CameraPosNear.w) / Frame.CameraPosNear.w) * Frame.Cluster.y * float(ClusterZ);
    uint z = min(uint(max(slice, 0.0)), ClusterZ - 1u);
    return x + y * ClusterX + z * ClusterX * ClusterY;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.Width || tid.y >= Push.Height) return;
    uint pixel = tid.y * Push.Width + tid.x;

    float depth = DepthTex.Load(int3(int2(tid.xy), 0)).r;
    uint lit = ~0u;
    if (depth > 1e-6 && Push.RecordCount > 0u)
    {
        float2 fragCoord = float2(tid.xy) + 0.5;
        float2 uv = fragCoord / float2(float(Push.Width), float(Push.Height));
        float4 wp = mul(float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0), Push.InvViewProj);
        float3 worldPos = wp.xyz / max(wp.w, 1e-7);

        uint cluster = ClusterIndex(fragCoord, Frame.CameraPosNear.w / max(depth, 1e-7));
        float viewDistance = length(worldPos - Frame.CameraPosNear.xyz);
        uint count = viewDistance < Push.MaxDistance
            ? min(min(ClusterCounts[cluster], MaxLightsPerCluster), ShadowedLights) : 0u;
        float bias = lerp(0.005, 0.05, saturate(viewDistance / 40.0));
        for (uint i = 0u; i < count; i++)
        {
            uint index = ClusterIndices[cluster * MaxLightsPerCluster + i];
            float4 bounds = LightBounds[index];
            float3 toLight = bounds.xyz - worldPos;
            float d2 = dot(toLight, toLight);
            if (d2 >= bounds.w * bounds.w) continue;
            float dist = sqrt(max(d2, 1e-12));
            float3 l = toLight / dist;
            float4 spot = LightShades[index].SpotDirScale;
            if (dot(-l, spot.xyz) + spot.w <= 0.0) continue;

            // The rays stop short of the light, so the bulb and housing around it don't block it. A drawn surface can
            // lie a little inside its traced copy, whose back face it then meets first: the first ray ignores those. At
            // the foot of a trunk or wall that also lets light through it, so past the reach of such self-hits a second
            // ray takes the back faces of closed shapes too.
            float tMax = dist - Push.SourceRadius;
            float visibility = TraceRtVisibility(SceneTlas, RtRecords, Push.RecordCount, Materials,
                worldPos, l, bias, tMax, LightShadowMask, RAY_FLAG_CULL_BACK_FACING_TRIANGLES);
            if (visibility > 0.0)
                visibility = TraceRtVisibility(SceneTlas, RtRecords, Push.RecordCount, Materials,
                    worldPos, l, SelfHitReach, tMax, ClosedMask);
            if (visibility <= 0.0) lit &= ~(1u << i);
        }
    }
    OutShadows[pixel] = uint2(lit, asuint(depth));
}
