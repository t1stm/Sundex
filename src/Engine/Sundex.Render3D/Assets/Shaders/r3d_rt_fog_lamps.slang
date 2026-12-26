// How much of the lamps' light reaches the air, traced for cells that are twice as large each way as those of the fog
// volume. volumetric_fog scales the lamps' beams by it, so none passes through a wall.
import sundex_bindless;
import r3d_rt_common;
import r3d_rt_hit;
import r3d_rt_light_changes;
import r3d_fog_slices;

static const uint ClusterX = 16u;
static const uint ClusterY = 9u;
static const uint ClusterZ = 24u;
static const uint MaxLightsPerCluster = 64u;
static const uint Rays = 4u;
static const uint LampMask = RT_MASK_MESH_POOL | RT_MASK_TREE_STEM_DETAIL | RT_MASK_TERRAIN | RT_MASK_TREE_LEAF_DETAIL; // all of LightTlas

[[vk::binding(0, 0)]] RaytracingAccelerationStructure LightTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] StructuredBuffer<RtLightShade> LightShades;
[[vk::binding(5, 0)]] StructuredBuffer<uint> ClusterCounts;
[[vk::binding(6, 0)]] StructuredBuffer<uint> ClusterIndices;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] ConstantBuffer<RtLightChanges> Changes;
struct FogLampInfo
{
    float3 Jitter; // as in volumetric_fog
    float Blend;   // how much is new each frame, 1 without history
    float DeltaTime;
    uint RecordCount;
};
[[vk::binding(10, 0)]] ConstantBuffer<FogLampInfo> Info;
[[vk::binding(11, 0)]] Sampler3D Before;
[[vk::binding(12, 0)]] [[vk::image_format("rg16f")]] RWTexture3D<float2> OutLamps; // the lamps' luminance with shadows, and without

// Must match ClusterIndex in r3d_lighting.
uint ClusterSlice(float viewDepth)
{
    float slice = log(max(viewDepth, Frame.CameraPosNear.w) / Frame.CameraPosNear.w) * Frame.Cluster.y * float(ClusterZ);
    return min(uint(max(slice, 0.0)), ClusterZ - 1u);
}

// The view depth where a slice of clusters starts.
float ClusterSliceDepth(uint slice)
{
    return Frame.CameraPosNear.w * exp(float(slice) / (float(ClusterZ) * Frame.Cluster.y));
}

// Along the ray through a place in the volume's plane, one meter of view depth long.
float3 DepthRay(float2 cell, float2 size)
{
    float2 ndc = float2(cell.x / size.x * 2.0 - 1.0, 1.0 - cell.y / size.y * 2.0);
    return mul((float3x3)Frame.ViewMatrix, float3(ndc / Frame.ScreenProj.zw, -1.0));
}

[shader("compute")]
[numthreads(4, 4, 4)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint3 cells;
    OutLamps.GetDimensions(cells.x, cells.y, cells.z);
    if (any(tid >= cells)) return;
    float2 size = float2(cells.xy);
    float slices = float(FogSlices) / float(cells.z);

    float3 camPos = Frame.CameraPosNear.xyz;
    float2 place = float2(tid.xy) + Info.Jitter.xy;
    float3 ray = DepthRay(place, size);
    float perDepth = length(ray); // meters along the ray for each meter of view depth
    ray /= perDepth;
    float near = FogSliceDepth(float(tid.z) * slices);
    float far = FogSliceDepth(float(tid.z + 1u) * slices);
    float3 p = camPos + ray * (perDepth * FogSliceDepth((float(tid.z) + Info.Jitter.z) * slices));

    // Clusters behind everything in view have no lights, so nothing is traced there. The strongest few. The others only add to the light without shadows, so what isn't traced stays dark.
    float strength[Rays] = { 0.0, 0.0, 0.0, 0.0 };
    uint lamp[Rays] = { 0u, 0u, 0u, 0u };
    float3 samplePos[Rays] = { float3(0.0), float3(0.0), float3(0.0), float3(0.0) };
    float unshadowed = 0.0;
    uint2 tile = min(uint2(place / size * float2(ClusterX, ClusterY)), uint2(ClusterX, ClusterY) - 1u);
    uint firstSlice = ClusterSlice(near);
    uint lastSlice = ClusterSlice(far);
    for (uint slice = firstSlice; slice <= lastSlice; slice++)
    {
        // The parts of the cell in different clusters don't overlap, so a lamp that is in several counts once.
        float start = perDepth * (slice == firstSlice ? near : ClusterSliceDepth(slice));
        float end = perDepth * (slice == lastSlice ? far : ClusterSliceDepth(slice + 1u));
        uint cluster = tile.x + tile.y * ClusterX + slice * ClusterX * ClusterY;
        uint count = min(ClusterCounts[cluster], MaxLightsPerCluster);
        for (uint i = 0u; i < count; i++)
        {
            uint index = ClusterIndices[cluster * MaxLightsPerCluster + i];
            float4 bounds = LightBounds[index];
            float3 toLamp = bounds.xyz - camPos;
            float closest = dot(toLamp, ray);
            float missSq = max(dot(toLamp, toLamp) - closest * closest, 0.0);
            float rSq = bounds.w * bounds.w;
            if (missSq >= rSq) continue;

            // The part within the lamp's reach, as in volumetric_fog: a single point would miss lamps smaller than a cell.
            float halfChord = sqrt(rSq - missSq);
            float a = max(start, closest - halfChord);
            float b = min(end, closest + halfChord);
            if (a >= b) continue;
            float3 fromLamp = camPos + ray * (0.5 * (a + b)) - bounds.xyz;
            float dSq = dot(fromLamp, fromLamp);
            RtLightShade shade = LightShades[index];
            float window = saturate(1.0 - (dSq * dSq) / (rSq * rSq));
            float spot = saturate(dot(fromLamp * rsqrt(max(dSq, 1e-6)), shade.SpotDirScale.xyz) + shade.SpotDirScale.w);
            float k0 = sqrt(missSq + 1.0);
            float average = (atan((b - closest) / k0) - atan((a - closest) / k0)) / (k0 * perDepth * (far - near));
            float w = RtLuminance(shade.ColorIntensity.rgb) * shade.ColorIntensity.w * window * window * spot * spot * average;
            unshadowed += w;
            float3 from = camPos + ray * lerp(a, b, Info.Jitter.z);
            for (uint k = 0u; k < Rays; k++)
            {
                if (w <= strength[k]) continue;
                float otherStrength = strength[k];
                uint otherLamp = lamp[k];
                float3 otherFrom = samplePos[k];
                strength[k] = w;
                lamp[k] = index;
                samplePos[k] = from;
                w = otherStrength;
                index = otherLamp;
                from = otherFrom;
            }
        }
    }

    float reaching = 0.0;
    for (uint k = 0u; k < Rays; k++)
    {
        if (strength[k] <= 0.0) break;
        float3 toLamp = LightBounds[lamp[k]].xyz - samplePos[k];
        float dist = length(toLamp);
        reaching += strength[k] * TraceRtVisibility(LightTlas, RtRecords, Info.RecordCount, Materials, samplePos[k],
            toLamp / max(dist, 1e-6), 0.0, dist - Frame.RtLightSourceRadius, LampMask);
    }

    float2 now = float2(reaching, unshadowed);
    // From the cell's middle. Where this frame's ray started, the light would spread a little further every frame.
    float3 middle = camPos + DepthRay(float2(tid.xy) + 0.5, size) * FogSliceDepth((float(tid.z) + 0.5) * slices);
    float4 clip = mul(float4(middle, 1.0), Frame.PrevViewProj);
    float3 at = float3(float2(clip.x, -clip.y) / max(clip.w, 1e-4) * 0.5 + 0.5, FogSliceOf(clip.w) / float(FogSlices));
    if (Info.Blend < 1.0 && clip.w > 0.0 && all(at >= 0.0) && all(at <= 1.0))
        now = lerp(Before.SampleLevel(at, 0.0).rg, now, max(Info.Blend, rcp(RtLightChangeFrames(Changes, p, 1.0, Info.DeltaTime))));
    OutLamps[tid] = min(now, 60000.0);
}
