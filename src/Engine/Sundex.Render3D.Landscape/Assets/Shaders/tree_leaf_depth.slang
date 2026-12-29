// Camera depth prepass of GPU-generated twig cards (16 quads per mesh group).
import sundex;
import r3d_common;
import tree_common;
import tree_twigs;
import tree_occlusion;

#include "tree_leaf_groups.slang"

[[vk::binding(17, 0)]] Sampler2D TwigColor;

struct LeafDepthVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Meta : TEXCOORD1;
    nointerpolation float Weight : TEXCOORD2;
    float3 WorldPos : TEXCOORD3;
    nointerpolation float3 FaceNormal : TEXCOORD4;
#ifndef DEPTH_ONLY
    nointerpolation float3 CrownNormal : TEXCOORD5;
#endif
};

groupshared float3 sLeafSway[LeavesPerMeshGroup];

bool DrawsLeaf(uint place, uint perGroup, out uint idx)
{
    return CameraDrawsLeaf(Leaves, Counters, TreeDraw, place, perGroup, idx);
}

LeafDepthVertex leafVertex(LeafRecord leaf, uint corner, float3 sway)
{
    float3 dir = UnpackOct(leaf.PackedDir);
    float3 side = UnpackOct(leaf.PackedSide);
    float3 faceN = normalize(cross(side, dir));
    float2 uv = TwigCorner(corner);
    float3 worldPos = TwigPosition(leaf, dir, side, faceN, uv, sway,
        TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime);

    LeafDepthVertex o;
    o.Pos = ViewClip(worldPos);
    o.Uv = uv;
    o.Meta = leaf.Meta;
    o.Weight = LeafCameraWeight(leaf.PackedCrownNormal);
    o.WorldPos = worldPos;
    o.FaceNormal = faceN;
#ifndef DEPTH_ONLY
    o.CrownNormal = UnpackLeafCrown(leaf.PackedCrownNormal);
#endif
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, LEAF_PAYLOAD
    OutputVertices<LeafDepthVertex, 64> verts, OutputIndices<uint3, 32> tris)
{
    uint leafCount = GROUP_LEAF_COUNT;
    SetMeshOutputCounts(leafCount * 4u, leafCount * 2u);
    if (leafCount == 0u) return;

    bool hasWind = TreeDraw.WindAxisAmp.z > 1e-5;
    if (hasWind)
    {
        if (lane < leafCount)
        {
            LeafRecord leaf = Leaves[GROUP_LEAF(lane)];
            float3 unusedDeriv;
            sLeafSway[lane] = TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize),
                TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, unusedDeriv);
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (lane < leafCount * 4u)
    {
        uint localLeaf = lane >> 2u;
        verts[lane] = leafVertex(Leaves[GROUP_LEAF(localLeaf)], lane & 3u, hasWind ? sLeafSway[localLeaf] : float3(0.0));
    }

    if (lane < leafCount * 2u) tris[lane] = LeafTriangle(lane);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
LeafDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint idx;
    if (!DrawnLeaf(group * LeavesPerMeshGroup + (vertex >> 2u), idx))
    {
        LeafDepthVertex o = (LeafDepthVertex)0;
        o.Pos = OutsideClip;
        return o;
    }
    LeafRecord leaf = Leaves[idx];
    bool hasWind = TreeDraw.WindAxisAmp.z > 1e-5;
    float3 unusedDeriv;
    return leafVertex(leaf, vertex & 3u, hasWind ? TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize), TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, unusedDeriv) : float3(0.0));
}

uint LeafCoverage(LeafDepthVertex i)
{
    TwigSampleGrad grad = TwigAtlasGrad(i.Uv, i.Meta);
    float alpha = TwigColor.SampleGrad(grad.AtlasUv, grad.Ddx, grad.Ddy).a;
    float edgeFade = TwigEdgeFade(i.WorldPos, i.FaceNormal, Frame.CameraPosNear.xyz);
#ifdef SINGLE_SAMPLE
    return TwigCoverage(alpha, grad.Lod, edgeFade, i.Weight, i.Pos.xy, 1u, i.Meta);
#else
    return TwigCoverage(alpha, grad.Lod, edgeFade, i.Weight, i.Pos.xy, TreeDraw.Samples, i.Meta);
#endif
}

#ifdef DEPTH_ONLY
#ifdef SINGLE_SAMPLE
[shader("fragment")]
void fragmentMain(LeafDepthVertex i)
{
    if (LeafCoverage(i) == 0u) discard;
}
#else
[shader("fragment")]
uint fragmentMain(LeafDepthVertex i) : SV_Coverage
{
    uint coverage = LeafCoverage(i);
    if (coverage == 0u) discard;
    return coverage;
}
#endif
#else
#ifdef SINGLE_SAMPLE
[shader("fragment")]
float4 fragmentMain(LeafDepthVertex i, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    if (LeafCoverage(i) == 0u) discard;
    float3 bladeN = isFrontFace ? i.FaceNormal : -i.FaceNormal;
    float3 n = normalize(lerp(bladeN, normalize(i.CrownNormal), 0.58));
    return float4(n, 2.0 + 0.82); // +2.0 tags wind-animated foliage
}
#else
struct DepthNormalCoverageOutput
{
    float4 NormalRoughness : SV_Target0;
    uint Coverage : SV_Coverage;
};

[shader("fragment")]
DepthNormalCoverageOutput fragmentMain(LeafDepthVertex i, bool isFrontFace : SV_IsFrontFace)
{
    DepthNormalCoverageOutput o;
    o.Coverage = LeafCoverage(i);
    if (o.Coverage == 0u) discard;
    float3 bladeN = isFrontFace ? i.FaceNormal : -i.FaceNormal;
    float3 n = normalize(lerp(bladeN, normalize(i.CrownNormal), 0.58));
    o.NormalRoughness = float4(n, 2.0 + 0.82); // +2.0 tags wind-animated foliage
    return o;
}
#endif
#endif
