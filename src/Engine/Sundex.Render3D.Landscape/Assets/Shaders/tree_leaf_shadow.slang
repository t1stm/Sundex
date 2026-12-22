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

// The cards overlap so much that half of them block the sun as well, for much less overdraw.
static const float ShadowLeafKeep = 0.5;

// Area-preserving leaf thinning for far shadow cascades (C2: 5.37 cm/texel, C3: 12.7 cm/texel).
// Matches the camera-pass ContinuousLeafScale curve (startDist=18m, exp=1.15, minKeep=0.05) so
// near trees inside C0/C1 do not flood C2/C3 with excessive overlapping cards, while trees at
// >= 42m (C2) or >= 85m (C3) keep 100% of their leaves untouched.
float CascadeLeafKeepRatio(float3 worldPos, uint cascade)
{
    if (cascade < 2u) return 1.0;
    float targetDist = cascade == 2u ? 42.0 : 85.0;
    float camDist = length(worldPos - Frame.CameraPosNear.xyz);
    if (camDist >= targetDist) return 1.0;
    float keepCam = camDist <= 18.0 ? 1.0 : clamp(pow(18.0 / camDist, 1.15), 0.08, 1.0);
    float keepTarget = cascade == 2u ? 0.3776 : 0.1675; // pow(18/42, 1.15), pow(18/85, 1.15)
    return saturate(keepTarget / max(keepCam, 0.08));
}

bool DrawsLeaf(uint place, uint perGroup, out uint idx)
{
    idx = place;
    if (place >= min(Counters[CntLeaves], TreeDraw.MaxLeaves)) return false;
    LeafRecord leaf = Leaves[idx];
    if ((UnpackVisMask(leaf.Meta) & (1u << (Push.Cascade + 1u))) == 0u) return false;
    float ratio = ShadowLeafKeep * CascadeLeafKeepRatio(leaf.Pos, Push.Cascade);
    uint h = HashU32(asuint(leaf.Pos.x) ^ (asuint(leaf.Pos.z) * 0x85EBCA6Bu)
        ^ leaf.PackedDir ^ (leaf.PackedSide * 0x9E3779B1u));
    return float(h & 0xFFFFu) * (1.0 / 65536.0) < ratio;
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
                sLeafScale[lane] = rsqrt(max(CascadeLeafKeepRatio(leaf.Pos, Push.Cascade), 0.08));
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (lane < leafCount * 4u)
    {
        uint localLeaf = lane >> 2u;
        LeafRecord leaf = Leaves[GROUP_LEAF(localLeaf)];
        float2 uv = TwigCorner(lane & 3u);
        float3 worldPos = TwigPosition(leaf, UnpackOct(leaf.PackedDir), UnpackOct(leaf.PackedSide),
            float3(0.0, 1.0, 0.0), uv, hasWind ? sLeafSway[localLeaf] : float3(0.0),
            TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, needFarScale ? sLeafScale[localLeaf] : 1.0);

        LeafShadowVertex o;
        o.Pos = mul(float4(worldPos, 1.0), Frame.CascadeVP[Push.Cascade]);
        o.Uv = uv;
        o.Meta = leaf.Meta;
        o.Weight = LeafShadowWeight(leaf.PackedCrownNormal);
        verts[lane] = o;
    }

    if (lane < leafCount * 2u) tris[lane] = LeafTriangle(lane);
}

[shader("fragment")]
void fragmentMain(LeafShadowVertex i)
{
    float3 location = TwigAtlasShadowLocation(i.Uv, i.Meta);
    float alpha = TwigColor.SampleLevel(location.xy, location.z).a;
    if (TwigCoverage(alpha, location.z, 1.0, i.Weight, i.Pos.xy, 1u, i.Meta) == 0u) discard;
}
