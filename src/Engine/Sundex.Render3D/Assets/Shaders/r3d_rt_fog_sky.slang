// How much of the sky the air sees, traced for cells that are twice as large each way as those of the fog volume, so that
// volumetric_fog doesn't light the haze in rooms as if they had no roof.
import sundex_bindless;
import r3d_rt_common;
import r3d_rt_hit;
import r3d_rt_gather_common;
import r3d_fog_slices;

static const uint FirstRays = 8u;
static const float SkyRayReach = 60.0;
// Trees let enough light through that the haze below them keeps its own.
static const uint SkyMask = RT_MASK_MESH_POOL | RT_MASK_TERRAIN;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
struct FogSkyInfo
{
    float Blend; // how much is new each frame, 1 without history
    uint RecordCount;
    uint FrameIndex;
};
[[vk::push_constant]] ConstantBuffer<FogSkyInfo> Info;
[[vk::binding(11, 0)]] Sampler3D Before;
[[vk::binding(12, 0)]] [[vk::image_format("r16f")]] RWTexture3D<float> OutSky;

[shader("compute")]
[numthreads(4, 4, 4)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint3 cells;
    OutSky.GetDimensions(cells.x, cells.y, cells.z);
    if (any(tid >= cells)) return;
    float3 at = (float3(tid) + 0.5) / float3(cells);
    float2 ndc = float2(at.x * 2.0 - 1.0, 1.0 - at.y * 2.0);
    float3 p = Frame.CameraPosNear.xyz
        + mul((float3x3)Frame.ViewMatrix, float3(ndc / Frame.ScreenProj.zw, -1.0)) * FogSliceDepth(at.z * float(FogSlices));

    float4 clip = mul(float4(p, 1.0), Frame.PrevViewProj);
    float3 before = float3(float2(clip.x, -clip.y) / max(clip.w, 1e-4) * 0.5 + 0.5, FogSliceOf(clip.w) / float(FogSlices));
    bool known = Info.Blend < 1.0 && clip.w > 0.0 && all(before >= 0.0) && all(before <= 1.0);
    uint rays = known ? 1u : FirstRays;
    float sky = 0.0;
    for (uint i = 0u; i < rays; i++)
    {
        // Evenly over the upper half of all directions, as air has no side that faces up.
        float2 xi = RtGatherNoise(tid.xy + tid.z * uint2(17u, 29u), Info.FrameIndex * FirstRays + i);
        float r = sqrt(max(1.0 - xi.x * xi.x, 0.0));
        float3 dir = float3(r * cos(2.0 * RtPi * xi.y), xi.x, r * sin(2.0 * RtPi * xi.y));
        sky += TraceRtVisibility(SceneTlas, RtRecords, Info.RecordCount, Materials, p, dir, 0.0, SkyRayReach, SkyMask);
    }
    sky /= float(rays);
    OutSky[tid] = known ? lerp(Before.SampleLevel(before, 0.0).r, sky, Info.Blend) : sky;
}
