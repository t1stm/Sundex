// Sun shadow cascades of GPU-generated twig cards (16 quads per mesh group).
import sundex;
import r3d_common;
import tree_common;
import tree_twigs;

#include "tree_leaf_groups.slang"

[[vk::binding(17, 0)]] Sampler2D TwigColor;

struct LeafShadowVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Meta : TEXCOORD1;
    nointerpolation float Weight : TEXCOORD2;
};

groupshared float3 sLeafSway[LeavesPerMeshGroup];
groupshared float sLeafScale[LeavesPerMeshGroup];

bool DrawsLeaf(uint place, uint perGroup, out uint idx)
{
    idx = place;
    if (place >= min(Counters[CntLeaves], TreeDraw.MaxLeaves)) return false;
    LeafRecord leaf = Leaves[idx];
    return ShadowDrawsLeaf(leaf, Push.Cascade, Frame.CameraPosNear.xyz);
}

LeafShadowVertex leafVertex(LeafRecord leaf, uint corner, float3 sway, float scale)
{
    float2 uv = TwigCorner(corner);
    float3 worldPos = TwigPosition(leaf, UnpackOct(leaf.PackedDir), UnpackOct(leaf.PackedSide),
        float3(0.0, 1.0, 0.0), uv, sway,
        TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, scale);

    LeafShadowVertex o;
    o.Pos = mul(float4(worldPos, 1.0), Frame.CascadeVP[Push.Cascade]);
    o.Uv = uv;
    o.Meta = leaf.Meta;
    o.Weight = LeafShadowWeight(leaf.PackedCrownNormal);
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, LEAF_PAYLOAD
    OutputVertices<LeafShadowVertex, 64> verts, OutputIndices<uint3, 32> tris)
{
    uint leafCount = GROUP_LEAF_COUNT;
    SetMeshOutputCounts(leafCount * 4u, leafCount * 2u);
    if (leafCount == 0u) return;

    bool hasWind = TreeDraw.WindAxisAmp.z > 1e-5;
    bool needFarScale = Push.Cascade >= 2u;
    if (hasWind || needFarScale)
    {
        if (lane < leafCount)
        {
            LeafRecord leaf = Leaves[GROUP_LEAF(lane)];
            if (hasWind)
            {
                float3 unusedDeriv;
                sLeafSway[lane] = TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize),
                    TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, unusedDeriv);
            }
            if (needFarScale)
                sLeafScale[lane] = rsqrt(max(CascadeLeafKeepRatio(leaf.Pos, Push.Cascade, Frame.CameraPosNear.xyz), 0.08));
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (lane < leafCount * 4u)
    {
        uint localLeaf = lane >> 2u;
        verts[lane] = leafVertex(Leaves[GROUP_LEAF(localLeaf)], lane & 3u, hasWind ? sLeafSway[localLeaf] : float3(0.0), needFarScale ? sLeafScale[localLeaf] : 1.0);
    }

    if (lane < leafCount * 2u) tris[lane] = LeafTriangle(lane);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
LeafShadowVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint idx;
    if (!DrawnLeaf(group * LeavesPerMeshGroup + (vertex >> 2u), idx))
    {
        LeafShadowVertex o = (LeafShadowVertex)0;
        o.Pos = OutsideClip;
        return o;
    }
    LeafRecord leaf = Leaves[idx];
    bool hasWind = TreeDraw.WindAxisAmp.z > 1e-5;
    float3 unusedDeriv;
    return leafVertex(leaf, vertex & 3u, hasWind ? TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize), TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, unusedDeriv) : float3(0.0),
        Push.Cascade >= 2u ? rsqrt(max(CascadeLeafKeepRatio(leaf.Pos, Push.Cascade, Frame.CameraPosNear.xyz), 0.08)) : 1.0);
}

[shader("fragment")]
void fragmentMain(LeafShadowVertex i)
{
    float3 location = TwigAtlasShadowLocation(i.Uv, i.Meta);
    float alpha = TwigColor.SampleLevel(location.xy, location.z).a;
    if (TwigCoverage(alpha, location.z, 1.0, i.Weight, i.Pos.xy, 1u, i.Meta) == 0u) discard;
}
