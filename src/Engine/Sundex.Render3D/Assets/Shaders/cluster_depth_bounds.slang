// Reduces single-sample reversed-Z depth into per-tile (minLinearDepth, maxLinearDepth) bounds for the
// 16x9 cluster screen grid. Sky pixels (depth == 0.0) are ignored. Tiles with any sky write 0 as the far bound, which is
// none: water, glass and lit fog in front of the sky can lie beyond the farthest opaque surface.
static const uint ClusterX = 16u;
static const uint ClusterY = 9u;

struct DepthBoundsPush
{
    uint2 Size;
    float NearPlane;
    uint Pad;
};
[[vk::push_constant]] ConstantBuffer<DepthBoundsPush> Push;
[[vk::binding(2, 0)]] Sampler2D<float> Depth;
[[vk::binding(3, 0)]] RWStructuredBuffer<float2> ClusterDepthBounds;

groupshared uint gMinZ;
groupshared uint gMaxZ;
groupshared uint gSky;

[shader("compute")]
[numthreads(16, 16, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 localId : SV_GroupThreadID, uint groupIndex : SV_GroupIndex)
{
    if (groupIndex == 0u)
    {
        gMinZ = 0x7F7FFFFFu;
        gMaxZ = 0u;
        gSky = 0u;
    }
    GroupMemoryBarrierWithGroupSync();

    uint cx = groupId.x;
    uint cy = groupId.y;
    uint x0 = (cx * Push.Size.x) / ClusterX;
    uint x1 = min(((cx + 1u) * Push.Size.x + ClusterX - 1u) / ClusterX, Push.Size.x);
    uint y0 = (cy * Push.Size.y) / ClusterY;
    uint y1 = min(((cy + 1u) * Push.Size.y + ClusterY - 1u) / ClusterY, Push.Size.y);

    float localMin = 1e30;
    float localMax = 0.0;
    bool sky = false;

    for (uint y = y0 + localId.y; y < y1; y += 16u)
    {
        for (uint x = x0 + localId.x; x < x1; x += 16u)
        {
            float d = Depth.Load(int3(int(x), int(y), 0)).r;
            if (d <= 0.0)
            {
                sky = true;
                continue;
            }
            float z = Push.NearPlane / d;
            localMin = min(localMin, z);
            localMax = max(localMax, z);
        }
    }

    if (localMax > 0.0)
    {
        // Positive finite IEEE-754 floats preserve ordering under unsigned integer comparison.
        InterlockedMin(gMinZ, asuint(localMin));
        InterlockedMax(gMaxZ, asuint(localMax));
    }
    if (sky) InterlockedOr(gSky, 1u);

    GroupMemoryBarrierWithGroupSync();

    if (groupIndex == 0u)
    {
        uint tileIdx = cy * ClusterX + cx;
        float minZ = gMaxZ == 0u ? 1e30 : asfloat(gMinZ) * 0.999;
        float maxZ = gSky != 0u ? 0.0 : asfloat(gMaxZ) * 1.001;
        ClusterDepthBounds[tileIdx] = float2(minZ, maxZ);
    }
}
