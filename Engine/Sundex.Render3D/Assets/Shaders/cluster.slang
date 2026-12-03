// Assigns point lights to a 16x9x24 froxel grid. Slices are exponential in view depth from the near plane to
// ClusterFar; the last slice reaches to infinity.
static const uint ClusterX = 16u;
static const uint ClusterY = 9u;
static const uint ClusterZ = 24u;
static const uint MaxLightsPerCluster = 64u;

struct ClusterPush
{
    float4x4 View;
    float4 Proj;   // P00, P11, near, far
    uint LightCount;
};
[[vk::push_constant]] ConstantBuffer<ClusterPush> Push;
[[vk::binding(2, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> ClusterCounts;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> ClusterIndices;

float SliceDepth(uint slice)
{
    float near = Push.Proj.z;
    return slice >= ClusterZ ? 1e7 : near * pow(Push.Proj.w / near, float(slice) / float(ClusterZ));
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
        float4 light = LightBounds[i];
        float3 c = mul(float4(light.xyz, 1.0), Push.View).xyz;
        float3 d = c - clamp(c, boxMin, boxMax);
        if (dot(d, d) <= light.w * light.w)
        {
            ClusterIndices[cluster * MaxLightsPerCluster + written] = i;
            written++;
        }
    }
    ClusterCounts[cluster] = written;
}
