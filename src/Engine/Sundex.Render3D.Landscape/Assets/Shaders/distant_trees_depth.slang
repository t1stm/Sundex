// GPU procedural distant tree impostors — Depth prepass (440 m .. 3,800 m).
// Each mesh workgroup scatters up to 64 upright view-aligned tree billboards (256 verts, 128 tris)
// directly from the toroidal TerrainClipmap with zero CPU tree list overhead.
import sundex;
import r3d_common;
import distant_tree_scatter;
import forest_crown;

[[vk::binding(10, 0)]] StructuredBuffer<DistantTreeSurvivorGpu> Survivors;
[[vk::binding(11, 0)]] ConstantBuffer<DistantTreeUniforms> DrawInfo;
[[vk::binding(12, 0)]] StructuredBuffer<uint> IndirectArgs;

struct DistantTreeDepthVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;          // x in [-1, 1], y in [0, 1]
    nointerpolation float4 Meta : TEXCOORD1; // species, seedHash, stand coverage, mesh coverage
#ifndef DEPTH_ONLY
    nointerpolation float3 Normal : TEXCOORD2;
#endif
};

#ifndef DEPTH_ONLY
struct DepthNormalCoverageOutput
{
    float4 NormalRoughness : SV_Target0;
    uint Coverage : SV_Coverage;
};
#endif

groupshared DistantTreeSurvivorGpu sTrees[64];

DistantTreeDepthVertex treeVertex(DistantTreeSurvivorGpu rec, uint corner)
{
    float3 basePos = rec.BaseHeight.xyz;
    float height = rec.BaseHeight.w;
    float2 rightXZ = rec.RightHalfWidth.xy;
    float halfWidth = rec.RightHalfWidth.z;
    float3 right = float3(rightXZ.x, 0.0, rightXZ.y);
#ifndef DEPTH_ONLY
    float3 toCam = float3(rightXZ.y, 0.0, -rightXZ.x);
#endif

    float sideSign = (corner & 1u) == 0u ? -1.0 : 1.0;
    float topFrac = (corner >= 2u) ? 1.0 : 0.0;

    float3 worldPos = basePos + right * (sideSign * halfWidth) + float3(0.0, topFrac * height, 0.0);

    DistantTreeDepthVertex o;
    o.Pos = ViewClip(worldPos);
    o.Uv = float2(sideSign, topFrac);
    o.Meta = rec.Meta;
#ifndef DEPTH_ONLY
    o.Normal = normalize(toCam * 0.7 + float3(0.0, 0.7, 0.0));
#endif
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<DistantTreeDepthVertex, 256> verts,
    OutputIndices<uint3, 128> tris)
{
    uint total = min(IndirectArgs[3], DrawInfo.MaxSurvivors);
    uint baseTree = groupId.x * 64u;
    if (baseTree >= total)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    uint treeCount = min(64u, total - baseTree);
    SetMeshOutputCounts(treeCount * 4u, treeCount * 2u);

    if (gtid < treeCount)
        sTrees[gtid] = Survivors[baseTree + gtid];
    GroupMemoryBarrierWithGroupSync();

    uint vertCount = treeCount * 4u;
    for (uint v = gtid; v < vertCount; v += 128u) verts[v] = treeVertex(sTrees[v >> 2u], v & 3u);

    if (gtid < treeCount * 2u)
    {
        uint treeIdxT = gtid >> 1u;
        uint baseV = treeIdxT * 4u;
        tris[gtid] = (gtid & 1u) == 0u
            ? uint3(baseV, baseV + 1u, baseV + 2u)
            : uint3(baseV + 1u, baseV + 3u, baseV + 2u);
    }
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
DistantTreeDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint tree = group * 64u + (vertex >> 2u);
    if (tree < min(IndirectArgs[3], DrawInfo.MaxSurvivors)) return treeVertex(Survivors[tree], vertex & 3u);
    DistantTreeDepthVertex o = (DistantTreeDepthVertex)0;
    o.Pos = OutsideClip;
    return o;
}

#ifdef DEPTH_ONLY
[shader("fragment")]
uint fragmentMain(DistantTreeDepthVertex i) : SV_Coverage
{
    uint coverage = ImpostorSamples(i.Meta.w, i.Pos.xy, DrawInfo.Samples);
    if (coverage == 0u) discard;
    bool isTrunk;
    uint species = uint(i.Meta.x + 0.5);
    float edge = edgeCrownWeight(species, i.Meta.z);
    if (evalImpostorMask(i.Uv, species, i.Meta.y, edge, DrawInfo.SeasonParams.x, isTrunk) < 0.5)
        discard;
    return coverage;
}
#else
[shader("fragment")]
DepthNormalCoverageOutput fragmentMain(DistantTreeDepthVertex i)
{
    uint coverage = ImpostorSamples(i.Meta.w, i.Pos.xy, DrawInfo.Samples);
    if (coverage == 0u) discard;
    bool isTrunk;
    uint species = uint(i.Meta.x + 0.5);
    float edge = edgeCrownWeight(species, i.Meta.z);
    if (evalImpostorMask(i.Uv, species, i.Meta.y, edge, DrawInfo.SeasonParams.x, isTrunk) < 0.5)
        discard;
    DepthNormalCoverageOutput o;
    o.NormalRoughness = float4(normalize(i.Normal), 0.90);
    o.Coverage = coverage;
    return o;
}
#endif
