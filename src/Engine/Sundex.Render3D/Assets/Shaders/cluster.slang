// Assigns point/spot lights, projected decals, and interior reflection/SH probes to the 16x9x24 froxel grid.
// Slices are exponential in view depth from the near plane to ClusterFar; the last slice reaches to infinity.
static const uint ClusterX = 16u;
static const uint ClusterY = 9u;
static const uint ClusterZ = 24u;
static const uint MaxLightsPerCluster = 64u;
static const uint MaxDecalsPerCluster = 16u;
static const uint MaxProbesPerCluster = 4u;

struct ClusterPush
{
    float4x4 View;
    float4 Proj;   // P00, P11, near, far
    uint LightCount;
    uint UseDepthBounds;
    uint DecalCount;
    uint ProbeCount;
};
struct ClusterExtras
{
    uint64_t DecalBoundsAddr;
    uint64_t DecalCountsAddr;
    uint64_t DecalIndicesAddr;
    uint64_t ProbeBoundsAddr;
    uint64_t ProbeCountsAddr;
    uint64_t ProbeIndicesAddr;
};
[[vk::push_constant]] ConstantBuffer<ClusterPush> Push;
[[vk::binding(2, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> ClusterCounts;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> ClusterIndices;
[[vk::binding(6, 0)]] StructuredBuffer<float2> ClusterDepthBounds;
[[vk::binding(8, 0)]] ConstantBuffer<ClusterExtras> Extras;

float SliceDepth(uint slice)
{
    float near = Push.Proj.z;
    return slice >= ClusterZ ? 1e7 : near * pow(Push.Proj.w / near, float(slice) / float(ClusterZ));
}

bool SphereIntersectsBox(float4 worldSphere, float3 boxMin, float3 boxMax)
{
    float3 c = mul(float4(worldSphere.xyz, 1.0), Push.View).xyz;
    float3 d = c - clamp(c, boxMin, boxMax);
    return dot(d, d) <= worldSphere.w * worldSphere.w;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint cluster = tid.x;
    if (cluster >= ClusterX * ClusterY * ClusterZ) return;
    uint cx = cluster % ClusterX;
    uint cy = (cluster / ClusterX) % ClusterY;
    uint cz = cluster / (ClusterX * ClusterY);

    float d0 = SliceDepth(cz);
    float d1 = SliceDepth(cz + 1u);

    // Only the far bound may cull: water, glass and particles aren't in the depth prepass, but anything visible lies
    // in front of the farthest opaque surface. A tile with no opaque depth or some sky (maxZ 0) stays unbounded.
    float tileMaxZ = Push.UseDepthBounds != 0u ? ClusterDepthBounds[cy * ClusterX + cx].y : 0.0;
    if (tileMaxZ > 0.0)
    {
        if (d0 > tileMaxZ)
        {
            ClusterCounts[cluster] = 0u;
            if (Push.DecalCount > 0u && Extras.DecalCountsAddr != 0ull)
                ((uint*)Extras.DecalCountsAddr)[cluster] = 0u;
            if (Push.ProbeCount > 0u && Extras.ProbeCountsAddr != 0ull)
                ((uint*)Extras.ProbeCountsAddr)[cluster] = 0u;
            return;
        }
        d1 = min(d1, tileMaxZ);
    }
    // NDC x grows right; tile rows count down from NDC y = +1.
    float2 ndcX = float2(-1.0 + 2.0 * float(cx) / float(ClusterX), -1.0 + 2.0 * float(cx + 1u) / float(ClusterX));
    float2 ndcY = float2(1.0 - 2.0 * float(cy + 1u) / float(ClusterY), 1.0 - 2.0 * float(cy) / float(ClusterY));
    float4 xs = float4(ndcX * d0, ndcX * d1) / Push.Proj.x;
    float4 ys = float4(ndcY * d0, ndcY * d1) / Push.Proj.y;
    float3 boxMin = float3(min(min(xs.x, xs.y), min(xs.z, xs.w)), min(min(ys.x, ys.y), min(ys.z, ys.w)), -d1);
    float3 boxMax = float3(max(max(xs.x, xs.y), max(xs.z, xs.w)), max(max(ys.x, ys.y), max(ys.z, ys.w)), -d0);

    uint written = 0u;
    for (uint i = 0u; i < Push.LightCount && written < MaxLightsPerCluster; i++)
    {
        if (SphereIntersectsBox(LightBounds[i], boxMin, boxMax))
        {
            ClusterIndices[cluster * MaxLightsPerCluster + written] = i;
            written++;
        }
    }
    ClusterCounts[cluster] = written;

    if (Push.DecalCount > 0u && Extras.DecalBoundsAddr != 0ull && Extras.DecalCountsAddr != 0ull && Extras.DecalIndicesAddr != 0ull)
    {
        float4* decalBounds = (float4*)Extras.DecalBoundsAddr;
        uint* decalCounts = (uint*)Extras.DecalCountsAddr;
        uint* decalIndices = (uint*)Extras.DecalIndicesAddr;
        uint dWritten = 0u;
        for (uint i = 0u; i < Push.DecalCount && dWritten < MaxDecalsPerCluster; i++)
        {
            if (SphereIntersectsBox(decalBounds[i], boxMin, boxMax))
            {
                decalIndices[cluster * MaxDecalsPerCluster + dWritten] = i;
                dWritten++;
            }
        }
        decalCounts[cluster] = dWritten;
    }

    if (Push.ProbeCount > 0u && Extras.ProbeBoundsAddr != 0ull && Extras.ProbeCountsAddr != 0ull && Extras.ProbeIndicesAddr != 0ull)
    {
        float4* probeBounds = (float4*)Extras.ProbeBoundsAddr;
        uint* probeCounts = (uint*)Extras.ProbeCountsAddr;
        uint* probeIndices = (uint*)Extras.ProbeIndicesAddr;
        uint pWritten = 0u;
        for (uint i = 0u; i < Push.ProbeCount && pWritten < MaxProbesPerCluster; i++)
        {
            if (SphereIntersectsBox(probeBounds[i], boxMin, boxMax))
            {
                probeIndices[cluster * MaxProbesPerCluster + pWritten] = i;
                pWritten++;
            }
        }
        probeCounts[cluster] = pWritten;
    }
}
