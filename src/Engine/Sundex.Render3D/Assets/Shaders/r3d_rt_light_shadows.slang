// Ray-traced shadows for the point and spot lights. Each pixel traces a ray to every light in its cluster that reaches
// it and keeps a bit per light, in the order of the cluster's list: 1 when nothing blocks the light. The lit shaders
// read the bits with GatherLightShadows (r3d_lighting). At a Frame.Counts.z of 2 only every other pixel is traced, in a
// checkerboard, and the others stay unwritten.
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
    float MaxDistance;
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

// The ray stops short of the light, so the bulb and housing around it don't block it. A drawn surface can lie a little
// inside its traced copy, whose back face it then meets first, so back faces within reach of such self-hits don't count.
// Past that reach the back faces of closed shapes do, or light would come through at the foot of a trunk or wall.
bool LightVisible(float3 origin, float3 dir, float tMin, float tMax)
{
    if (tMax <= tMin) return true;

    // Most rays end with the first try, which takes any face: either nothing is in the way or what is counts. Only after
    // a back face that doesn't count do the other two look for front faces and for the closed shapes past the reach.
    uint flags = RAY_FLAG_NONE;
    uint mask = LightShadowMask;
    [loop]
    for (uint attempt = 0u; attempt < 3u; attempt++)
    {
        RayDesc ray;
        ray.Origin = origin;
        ray.Direction = dir;
        ray.TMin = tMin;
        ray.TMax = tMax;
        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
        q.TraceRayInline(SceneTlas, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | flags, mask, ray);
        while (q.Proceed())
        {
            if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && EvaluateRtAlphaCandidate(
                    RtRecords, Push.RecordCount, Materials, q.CandidateInstanceID() + q.CandidateGeometryIndex(),
                    q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics()))
                q.CommitNonOpaqueTriangleHit();
        }

        bool blocked = q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
        if (attempt == 0u)
        {
            if (!blocked) return true;
            if (q.CommittedTriangleFrontFace()) return false;
            uint index = q.CommittedInstanceID() + q.CommittedGeometryIndex();
            if (index >= Push.RecordCount) return false;
            RtGeometryRecord rec = RtRecords[index];
            uint kind = RtRecordKind(rec);
            bool closed = kind == RT_KIND_MESH_POOL || kind == RT_KIND_TREE_STEM;
            if (RtRecordHasFlag(rec, RT_FLAG_DOUBLE_SIDED) || (closed && q.CommittedRayT() >= SelfHitReach)) return false;
            flags = RAY_FLAG_CULL_BACK_FACING_TRIANGLES;
        }
        else
        {
            if (blocked) return false;
            flags = RAY_FLAG_NONE;
            mask = ClosedMask;
            tMin = SelfHitReach;
            if (tMax <= tMin) return true;
        }
    }
    return true;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 px = Frame.Counts.z > 1u ? uint2(tid.x * 2u + (tid.y & 1u), tid.y) : tid.xy;
    if (px.x >= Push.Width || px.y >= Push.Height) return;
    uint pixel = px.y * Push.Width + px.x;

    float depth = DepthTex.Load(int3(int2(px), 0)).r;
    uint lit = ~0u;
    if (depth > 1e-6 && Push.RecordCount > 0u)
    {
        float2 fragCoord = float2(px) + 0.5;
        float2 uv = fragCoord / float2(float(Push.Width), float(Push.Height));
        float4 wp = mul(float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0), Push.InvViewProj);
        float3 worldPos = wp.xyz / max(wp.w, 1e-7);

        uint cluster = ClusterIndex(fragCoord, Frame.CameraPosNear.w / max(depth, 1e-7));
        float viewDistance = length(worldPos - Frame.CameraPosNear.xyz);
        uint count = viewDistance < Push.MaxDistance
            ? min(min(ClusterCounts[cluster], MaxLightsPerCluster), ShadowedLights) : 0u;
        float bias = lerp(0.005, 0.05, saturate(viewDistance / 40.0));
        // Leaves and grass let light through, and a pixel of mixed normals (an MSAA edge) can face any way.
        float3 normal = float3(0.0);
        if ((Frame.RtGiFlags & 2u) != 0u)
        {
            float4 nr = sxTextures[Frame.RtNormalRoughnessTex].Load(int3(int2(px), 0));
            if (nr.a <= 1.1 && dot(nr.rgb, nr.rgb) > 0.95) normal = nr.rgb;
        }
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

            // A light behind the surface can't light it, which the margin leaves to the ray at grazing angles.
            if (dot(normal, l) < -0.1 || !LightVisible(worldPos, l, bias, dist - Frame.RtLightSourceRadius))
                lit &= ~(1u << i);
        }
    }
    OutShadows[pixel] = uint2(lit, asuint(depth));
}
