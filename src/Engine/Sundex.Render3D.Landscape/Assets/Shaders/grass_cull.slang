// Picks the grass patches the camera sees out of the visible chunks, adds the detail patches near it, and sorts them
// into the buckets that GpuGrass draws.
import grass_common;
import r3d_occlusion;

struct GrassCullUniforms
{
    float4 Planes[6];
    float4 CameraAndFarStart; // xyz = camera, w = where the far bucket starts
    float4 LodEnds;           // LOD 0, LOD 1, LOD 2 cutoff
    float4 Detail;            // inner and outer detail fade end, detail ranks drawn
    float4 Handoff;           // GpuGrass.HandoffParameters
    float4 PatchSizes;        // patch cell size and radius, sub-cell size and radius
    float4x4 OcclusionViewProj;
    float4 OcclusionInfo;     // OcclusionHiZ's size and mip count, or zero to cull by the frustum only
};

// GrassPatch with the seed as an integer, as a float register may change its NaN bits.
struct PackedPatch
{
    float4 CenterAndRadius;
    float3 Normal;
    uint Seed;
};

struct ChunkItem
{
    uint FirstPatch;
    uint PatchCount;
};

// Bindings keep clear of the ones that r3d_common declares.
[[vk::binding(1, 0)]] ConstantBuffer<GrassCullUniforms> Cull;
[[vk::binding(11, 0)]] StructuredBuffer<PackedPatch> Pool;
[[vk::binding(12, 0)]] StructuredBuffer<ChunkItem> Chunks;
[[vk::binding(10, 0)]] RWStructuredBuffer<PackedPatch> Patches;
[[vk::binding(21, 0)]] RWStructuredBuffer<uint> Counters;
[[vk::binding(22, 0)]] Sampler2D OcclusionHiZ;

// Sub-cells in an order where any number of them spreads over the cell.
static const uint2 DetailSubCells[16] =
{
    uint2(0, 0), uint2(2, 2), uint2(0, 2), uint2(2, 0),
    uint2(1, 1), uint2(3, 3), uint2(1, 3), uint2(3, 1),
    uint2(0, 1), uint2(2, 3), uint2(2, 1), uint2(0, 3),
    uint2(1, 0), uint2(3, 2), uint2(3, 0), uint2(1, 2)
};

bool IsVisible(float3 center, float radius)
{
    for (uint i = 0u; i < 6u; i++)
        if (dot(Cull.Planes[i].xyz, center) + Cull.Planes[i].w < -radius) return false;
    return !HiZOccludesSphere(OcclusionHiZ, Cull.OcclusionInfo, Cull.OcclusionViewProj, center, radius);
}

void Append(uint bucket, PackedPatch patch)
{
    uint slot;
    InterlockedAdd(Counters[GrassCount(bucket)], 1u, slot);
    if (slot < GrassBucketCapacity) Patches[bucket * GrassBucketCapacity + slot] = patch;
}

float Jitter(uint seed, uint factor) { return float((seed * factor) >> 24) * (1.0 / 255.0) - 0.5; }

void AppendDetail(PackedPatch parent, float parentDistance)
{
    float2 corner = parent.CenterAndRadius.xz - Cull.PatchSizes.x * 0.5;
    for (uint i = 0u; i < uint(Cull.Detail.z); i++)
    {
        // Must match the fade of detail patches in evaluateGrassBlade.
        float reach = lerp(Cull.Detail.y, Cull.Detail.x, float(i) * (1.0 / 15.0)) + 2.8;
        if (parentDistance - Cull.PatchSizes.y > reach) break;

        uint2 cell = DetailSubCells[i];
        uint seed = ((parent.Seed & 0x07FFFFFFu) ^ ((cell.y * 4u + cell.x + 1u) * 0x9E3779B9u + 0x3C6EF372u)) & 0x07FFFFFFu;
        float2 jitter = float2(Jitter(seed, 747796405u), Jitter(seed ^ 0x51C39B21u, 277803737u)) * 0.55;
        float2 xz = corner + (float2(cell) + 0.5 + jitter) * Cull.PatchSizes.z;
        float3 center = float3(xz.x, parent.CenterAndRadius.y, xz.y);
        float distance = length(center - Cull.CameraAndFarStart.xyz);
        if (distance > reach || !IsVisible(center, Cull.PatchSizes.w + 0.85)) continue;

        PackedPatch patch;
        patch.CenterAndRadius = float4(center, Cull.PatchSizes.w);
        patch.Normal = parent.Normal;
        patch.Seed = ((i + 1u) << 27) | seed;
        Append(distance < Cull.LodEnds.x ? 0u : 1u, patch);
    }
}

// One row of groups per chunk.
[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    ChunkItem chunk = Chunks[groupId.y];
    uint index = groupId.x * 64u + lane;
    if (index >= chunk.PatchCount) return;

    PackedPatch patch = Pool[chunk.FirstPatch + index];
    float3 center = patch.CenterAndRadius.xyz;
    float distance = length(center - Cull.CameraAndFarStart.xyz);
    if (distance >= Cull.LodEnds.z + 4.5 || Cull.Handoff.w / max(distance, 0.5) < Cull.Handoff.z) return;
    if (!IsVisible(center, Cull.PatchSizes.y + 0.9)) return;

    Append(distance < Cull.LodEnds.x ? 0u : distance < Cull.LodEnds.y ? 1u : distance < Cull.CameraAndFarStart.w ? 2u : 3u, patch);
    if (distance < Cull.Detail.y + 3.5) AppendDetail(patch, distance);
}
