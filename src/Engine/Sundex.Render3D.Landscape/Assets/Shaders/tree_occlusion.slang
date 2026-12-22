// Occlusion culling of tree records (stem segments and leaf cards) in the camera passes, after s&box's two-phase
// culling. The early depth prepass tests each record against last frame's depth and puts the hidden ones on a late
// list instead of drawing them; the late depth prepass draws those of them this frame's early depth doesn't hide; the
// forward pass skips what the finished depth hides. Each test is conservative, so only hidden records are skipped.
module tree_occlusion;

import r3d_occlusion;
import tree_common;

[[vk::binding(24, 0)]] public Sampler2D OcclusionHiZ;
// Per kind (stems, leaves) and phase (early, late, forward): records tested and records drawn.
[[vk::binding(25, 0)]] public RWStructuredBuffer<uint> OcclusionStats;
// The late list: mesh-task args for stems (0..2) and leaves (3..5), the two counts (6, 7), then stem record
// indices from LateListHeader and leaf record indices after MaxSegments of them.
[[vk::binding(26, 0)]] public RWStructuredBuffer<uint> LateList;

public static const uint TreeOcclusionOff = 0u;
public static const uint TreeOcclusionEarly = 1u;
public static const uint TreeOcclusionLate = 2u;
public static const uint TreeOcclusionFinal = 3u;

public static const uint TreeKindStem = 0u;
public static const uint TreeKindLeaf = 1u;
public static const uint LateListHeader = 8u;

uint LateListBase(uint kind, TreeDrawUniforms draw) { return LateListHeader + (kind == TreeKindLeaf ? draw.MaxSegments : 0u); }

// The record at a place in the dispatch: in the late phase, the late list's entry; otherwise the place's own record.
bool TreeOcclusionRecord(uint kind, TreeDrawUniforms draw, uint linear, uint total, out uint idx)
{
    idx = linear;
    if (draw.OcclusionPhase != TreeOcclusionLate) return linear < total;
    if (linear >= LateList[6u + kind]) return false;
    idx = LateList[LateListBase(kind, draw) + linear];
    return true;
}

// Whether a box the camera sees is drawn in this phase; in the early phase a hidden one goes on the late list,
// which the late draw works through perGroup records at a time.
bool TreeOcclusionKeep(uint kind, TreeDrawUniforms draw, uint idx, float3 boxMin, float3 boxMax, uint perGroup)
{
    uint stat = (kind * 3u + draw.OcclusionPhase - 1u) * 2u;
    InterlockedAdd(OcclusionStats[stat], 1u);
    if (!HiZOccludesBox(OcclusionHiZ, draw.OcclusionInfo, draw.OcclusionViewProj, boxMin, boxMax))
    {
        InterlockedAdd(OcclusionStats[stat + 1u], 1u);
        return true;
    }
    if (draw.OcclusionPhase == TreeOcclusionEarly)
    {
        uint slot;
        InterlockedAdd(LateList[6u + kind], 1u, slot);
        LateList[LateListBase(kind, draw) + slot] = idx;
        uint groups = slot / perGroup + 1u;
        InterlockedMax(LateList[kind * 3u], min(groups, MaxGroupsPerDimension));
        // Only groups without a task stage are small enough to need more rows.
        if (groups > MaxGroupsPerDimension)
            InterlockedMax(LateList[kind * 3u + 1u], (groups - 1u) / MaxGroupsPerDimension + 1u);
    }
    return false;
}

// How far draw-time wind can move a point vAlongTree up its tree (TreeWindSway, and a twig's tip flutter).
float TreeSwayReach(float vAlongTree, float4 windAxisAmp)
{
    float h = min(vAlongTree, 28.0);
    float sway = 1.0239 * windAxisAmp.z * h * h * (1.0 / (18.0 * 18.0));
    return 1.1 * sway + 1.5 * windAxisAmp.w + 0.05;
}

// A stem segment's box: the Hermite curve strays at most 0.3 of the chord from it.
void TreeStemBox(StemSegmentRecord seg, float4 windAxisAmp, out float3 boxMin, out float3 boxMax)
{
    float reach = max(seg.R0, seg.R1) * 1.05 + 0.3 * length(seg.P1 - seg.P0)
        + TreeSwayReach(max(seg.V0, seg.V1), windAxisAmp);
    boxMin = min(seg.P0, seg.P1) - reach;
    boxMax = max(seg.P0, seg.P1) + reach;
}

// A leaf card's box: it spans size.x along its direction from its base and size.y across.
void TreeLeafBox(LeafRecord leaf, float4 windAxisAmp, out float3 boxMin, out float3 boxMax)
{
    float2 size = UnpackSize(leaf.PackedSize);
    float3 center = leaf.Pos + UnpackOct(leaf.PackedDir) * (0.5 * size.x);
    float reach = 0.5 * length(size) + TreeSwayReach(UnpackLeafSwayV(leaf.PackedSize), windAxisAmp);
    boxMin = center - reach;
    boxMax = center + reach;
}

// Whether a camera pass draws the stem segment at a place in the dispatch; idx is the segment's record.
public bool CameraDrawsStem(StructuredBuffer<StemSegmentRecord> segments, StructuredBuffer<uint> counters,
    TreeDrawUniforms draw, uint place, uint perGroup, out uint idx)
{
    uint total = min(counters[CntSegments], draw.MaxSegments);
    if (!TreeOcclusionRecord(TreeKindStem, draw, place, total, idx)) return false;
    StemSegmentRecord seg = segments[idx];
    if ((UnpackVisMask(seg.Meta) & 1u) == 0u) return false;
    if (draw.OcclusionPhase == TreeOcclusionOff) return true;
    float3 boxMin, boxMax;
    TreeStemBox(seg, draw.WindAxisAmp, boxMin, boxMax);
    return TreeOcclusionKeep(TreeKindStem, draw, idx, boxMin, boxMax, perGroup);
}

// Whether a camera pass draws the leaf card at a place in the dispatch; idx is the card's record.
public bool CameraDrawsLeaf(StructuredBuffer<LeafRecord> leaves, StructuredBuffer<uint> counters,
    TreeDrawUniforms draw, uint place, uint perGroup, out uint idx)
{
    uint total = min(counters[CntLeaves], draw.MaxLeaves);
    if (!TreeOcclusionRecord(TreeKindLeaf, draw, place, total, idx)) return false;
    LeafRecord leaf = leaves[idx];
    if ((UnpackVisMask(leaf.Meta) & 1u) == 0u) return false;
    if (draw.OcclusionPhase == TreeOcclusionOff) return true;
    float3 boxMin, boxMax;
    TreeLeafBox(leaf, draw.WindAxisAmp, boxMin, boxMax);
    return TreeOcclusionKeep(TreeKindLeaf, draw, idx, boxMin, boxMax, perGroup);
}
