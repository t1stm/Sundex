// Depth and shadow coverage for GPU-generated twig cards (16 quads per mesh group).
import sundex;
import r3d_common;
import tree_common;
import tree_twigs;
#ifndef SHADOW_PASS
import tree_occlusion;
#endif

[[vk::binding(11, 0)]] StructuredBuffer<LeafRecord> Leaves;
[[vk::binding(12, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(13, 0)]] ConstantBuffer<TreeDrawUniforms> TreeDraw;
[[vk::binding(17, 0)]] Sampler2D TwigColor;

struct LeafPayload
{
    uint Indices[32];
    uint Count;
};

struct LeafDepthVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Meta : TEXCOORD1;
    nointerpolation float Weight : TEXCOORD2;
#ifndef SHADOW_PASS
    float3 WorldPos : TEXCOORD3;
    nointerpolation float3 FaceNormal : TEXCOORD4;
#endif
#ifndef DEPTH_ONLY
    nointerpolation float3 CrownNormal : TEXCOORD5;
#endif
};

#ifndef DEPTH_ONLY
struct DepthNormalCoverageOutput
{
    float4 NormalRoughness : SV_Target0;
    uint Coverage : SV_Coverage;
};
#endif

groupshared LeafPayload sPayload;
groupshared uint sCount;
#ifdef NO_TASK
groupshared uint sLeafIndices[LeavesPerMeshGroup];
#endif
#ifndef SHADOW_PASS
groupshared uint sTested;
groupshared uint sKept;
#endif
groupshared float3 sLeafSway[LeavesPerMeshGroup];
#ifdef SHADOW_PASS
groupshared float sLeafScale[LeavesPerMeshGroup];

// Area-preserving leaf thinning for far shadow cascades (C2: 5.37 cm/texel, C3: 12.7 cm/texel).
// Matches the camera-pass ContinuousLeafScale curve (startDist=18m, exp=1.15, minKeep=0.08) so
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
#endif

// Whether this pass draws the record at a place in the dispatch; idx is the record, and tested says whether its
// occlusion was checked.
bool KeepLeaf(uint linear, uint perGroup, out uint idx, out bool tested)
{
    tested = false;
    uint total = min(Counters[CntLeaves], TreeDraw.MaxLeaves);
    idx = linear;
#ifdef SHADOW_PASS
    if (linear >= total) return false;
#else
    if (!TreeOcclusionRecord(TreeKindLeaf, TreeDraw, linear, total, idx)) return false;
#endif
    LeafRecord leaf = Leaves[idx];
    uint visMask = UnpackVisMask(leaf.Meta);
    uint viewBit = Push.Cascade == NoCascade ? 1u : (1u << (Push.Cascade + 1u));
    bool keep = (visMask & viewBit) != 0u;
#ifndef SHADOW_PASS
    if (keep && TreeDraw.OcclusionPhase != TreeOcclusionOff)
    {
        float3 boxMin, boxMax;
        TreeLeafBox(leaf, TreeDraw.WindAxisAmp, boxMin, boxMax);
        keep = TreeOcclusionKeep(TreeKindLeaf, TreeDraw, idx, boxMin, boxMax, perGroup);
        tested = true;
    }
#endif
#ifdef SHADOW_PASS
    if (keep && Push.Cascade >= 2u)
    {
        float ratio = CascadeLeafKeepRatio(leaf.Pos, Push.Cascade);
        if (ratio < 0.999)
        {
            uint h = HashU32(asuint(leaf.Pos.x) ^ (asuint(leaf.Pos.z) * 0x85EBCA6Bu)
                ^ leaf.PackedDir ^ (leaf.PackedSide * 0x9E3779B1u));
            float u = float(h & 0xFFFFu) * (1.0 / 65536.0);
            keep = u < ratio;
        }
    }
#endif
    return keep;
}

#ifndef NO_TASK
[shader("amplification")]
[numthreads(32, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (lane == 0u)
    {
        sCount = 0u;
#ifndef SHADOW_PASS
        sTested = 0u;
        sKept = 0u;
#endif
    }
    GroupMemoryBarrierWithGroupSync();

    uint idx;
    bool tested;
    bool keep = KeepLeaf((groupId.x + groupId.y * MaxGroupsPerDimension) * LeafTaskGroupSize + lane, LeafTaskGroupSize, idx, tested);
#ifndef SHADOW_PASS
    if (tested)
    {
        InterlockedAdd(sTested, 1u);
        if (keep) InterlockedAdd(sKept, 1u);
    }
#endif
    if (keep)
    {
        uint slot;
        InterlockedAdd(sCount, 1u, slot);
        sPayload.Indices[slot] = idx;
    }

    GroupMemoryBarrierWithGroupSync();
    if (lane == 0u)
    {
        sPayload.Count = sCount;
#ifndef SHADOW_PASS
        TreeOcclusionCount(TreeKindLeaf, TreeDraw.OcclusionPhase, sTested, sKept);
#endif
    }
    GroupMemoryBarrierWithGroupSync();
    uint meshGroups = (sCount + LeavesPerMeshGroup - 1u) / LeavesPerMeshGroup;
    DispatchMesh(meshGroups, 1, 1, sPayload);
}
#endif

// The record a mesh group draws as its n-th leaf.
#ifdef NO_TASK
#define MeshLeaf(n) sLeafIndices[n]
#else
#define MeshLeaf(n) min(payload.Indices[baseLeaf + (n)], max(TreeDraw.MaxLeaves, 1u) - 1u)
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
#ifndef NO_TASK
    in payload LeafPayload payload,
#endif
    OutputVertices<LeafDepthVertex, 64> verts, OutputIndices<uint3, 32> tris)
{
#ifdef NO_TASK
    // Each group takes LeavesPerMeshGroup records and packs the drawn ones together.
    if (lane == 0u)
    {
        sCount = 0u;
#ifndef SHADOW_PASS
        sTested = 0u;
        sKept = 0u;
#endif
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane < LeavesPerMeshGroup)
    {
        uint idx;
        bool tested;
        bool keep = KeepLeaf((groupId.x + groupId.y * MaxGroupsPerDimension) * LeavesPerMeshGroup + lane,
            LeavesPerMeshGroup, idx, tested);
#ifndef SHADOW_PASS
        if (tested)
        {
            InterlockedAdd(sTested, 1u);
            if (keep) InterlockedAdd(sKept, 1u);
        }
#endif
        if (keep)
        {
            uint slot;
            InterlockedAdd(sCount, 1u, slot);
            sLeafIndices[slot] = idx;
        }
    }
    GroupMemoryBarrierWithGroupSync();
#ifndef SHADOW_PASS
    if (lane == 0u) TreeOcclusionCount(TreeKindLeaf, TreeDraw.OcclusionPhase, sTested, sKept);
#endif
    uint leafCount = sCount;
    if (leafCount == 0u)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
#else
    uint baseLeaf = groupId.x * LeavesPerMeshGroup;
    uint safeCount = min(payload.Count, 32u);
    if (baseLeaf >= safeCount)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    uint leafCount = min(LeavesPerMeshGroup, safeCount - baseLeaf);
#endif
    SetMeshOutputCounts(leafCount * 4u, leafCount * 2u);

    bool hasWind = TreeDraw.WindAxisAmp.z > 1e-5;
#ifdef SHADOW_PASS
    bool needFarScale = Push.Cascade >= 2u;
    if (hasWind || needFarScale)
    {
        if (lane < leafCount)
        {
            uint leafIdx = MeshLeaf(lane);
            LeafRecord leaf = Leaves[leafIdx];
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
#else
    if (hasWind)
    {
        if (lane < leafCount)
        {
            uint leafIdx = MeshLeaf(lane);
            LeafRecord leaf = Leaves[leafIdx];
            float3 unusedDeriv;
            sLeafSway[lane] = TreeWindSway(leaf.Pos, UnpackLeafSwayV(leaf.PackedSize),
                TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, unusedDeriv);
        }
        GroupMemoryBarrierWithGroupSync();
    }
#endif

    float4x4 vp = CurrentViewProj();

    if (lane < leafCount * 4u)
    {
        uint localLeaf = lane >> 2u;
        uint corner = lane & 3u;
        uint leafIdx = MeshLeaf(localLeaf);
        LeafRecord leaf = Leaves[leafIdx];

        float3 dir = UnpackOct(leaf.PackedDir);
        float3 side = UnpackOct(leaf.PackedSide);
        float2 uv = TwigCorner(corner);
        float3 leafSway = hasWind ? sLeafSway[localLeaf] : float3(0.0);
#ifdef SHADOW_PASS
        float cardScale = needFarScale ? sLeafScale[localLeaf] : 1.0;
        float3 worldPos = TwigPosition(leaf, dir, side, float3(0.0, 1.0, 0.0), uv, leafSway,
            TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime, cardScale);
#else
        float3 faceN = normalize(cross(side, dir));
        float3 worldPos = TwigPosition(leaf, dir, side, faceN, uv, leafSway,
            TreeDraw.WindAxisAmp, TreeDraw.WindPhaseTime);
#endif

        LeafDepthVertex o;
        o.Pos = mul(float4(worldPos, 1.0), vp);
        o.Uv = uv;
        o.Meta = leaf.Meta;
        o.Weight = Push.Cascade == NoCascade ? LeafCameraWeight(leaf.PackedCrownNormal)
            : LeafShadowWeight(leaf.PackedCrownNormal);
#ifndef SHADOW_PASS
        o.WorldPos = worldPos;
        o.FaceNormal = faceN;
#endif
#ifndef DEPTH_ONLY
        o.CrownNormal = UnpackLeafCrown(leaf.PackedCrownNormal);
#endif
        verts[lane] = o;
    }

    if (lane < leafCount * 2u)
    {
        uint localLeaf = lane >> 1u;
        uint tri = lane & 1u;
        uint v0 = localLeaf * 4u;
        tris[lane] = tri == 0u ? uint3(v0, v0 + 1u, v0 + 2u) : uint3(v0, v0 + 2u, v0 + 3u);
    }
}

#ifdef SHADOW_PASS
[shader("fragment")]
void fragmentMain(LeafDepthVertex i)
{
    float3 location = TwigAtlasShadowLocation(i.Uv, i.Meta);
    float alpha = TwigColor.SampleLevel(location.xy, location.z).a;
    uint coverage = TwigCoverage(alpha, location.z, 1.0, i.Weight, i.Pos.xy, 1u, i.Meta);
    if (coverage == 0u) discard;
}
#elif defined(DEPTH_ONLY)
[shader("fragment")]
uint fragmentMain(LeafDepthVertex i) : SV_Coverage
{
    float alpha;
    float lod;
    float edgeFade;
    if (Push.Cascade == NoCascade)
    {
        TwigSampleGrad grad = TwigAtlasGrad(i.Uv, i.Meta);
        alpha = TwigColor.SampleGrad(grad.AtlasUv, grad.Ddx, grad.Ddy).a;
        lod = grad.Lod;
        edgeFade = TwigEdgeFade(i.WorldPos, i.FaceNormal, Frame.CameraPosNear.xyz);
    }
    else
    {
        float3 location = TwigAtlasShadowLocation(i.Uv, i.Meta);
        alpha = TwigColor.SampleLevel(location.xy, location.z).a;
        lod = location.z;
        edgeFade = 1.0;
    }
    uint coverage = TwigCoverage(alpha, lod, edgeFade, i.Weight, i.Pos.xy, TreeDraw.Samples, i.Meta);
    if (coverage == 0u) discard;
    return coverage;
}
#else
[shader("fragment")]
DepthNormalCoverageOutput fragmentMain(LeafDepthVertex i, bool isFrontFace : SV_IsFrontFace)
{
    TwigSampleGrad grad = TwigAtlasGrad(i.Uv, i.Meta);
    float alpha = TwigColor.SampleGrad(grad.AtlasUv, grad.Ddx, grad.Ddy).a;
    float edgeFade = Push.Cascade == NoCascade ? TwigEdgeFade(i.WorldPos, i.FaceNormal, Frame.CameraPosNear.xyz) : 1.0;
    uint coverage = TwigCoverage(alpha, grad.Lod, edgeFade, i.Weight, i.Pos.xy, TreeDraw.Samples, i.Meta);
    if (coverage == 0u) discard;
    float3 bladeN = isFrontFace ? i.FaceNormal : -i.FaceNormal;
    float3 n = normalize(lerp(bladeN, normalize(i.CrownNormal), 0.58));
    DepthNormalCoverageOutput o;
    o.NormalRoughness = float4(n, 2.0 + 0.82); // +2.0 tags wind-animated foliage
    o.Coverage = coverage;
    return o;
}
#endif
