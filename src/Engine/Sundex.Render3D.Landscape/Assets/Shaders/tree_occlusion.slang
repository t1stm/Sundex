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

// The record a task lane works on: in the late phase, the late list's entry; otherwise the lane's own record.
public bool TreeOcclusionRecord(uint kind, TreeDrawUniforms draw, uint linear, uint total, out uint idx)
{
    idx = linear;
    if (draw.OcclusionPhase != TreeOcclusionLate) return linear < total;
    if (linear >= LateList[6u + kind]) return false;
    idx = LateList[LateListBase(kind, draw) + linear];
    return true;
}

// Whether a record the camera sees is drawn in this phase; in the early phase a hidden one goes on the late list,
// which the late draw works through perGroup records at a time.
public bool TreeOcclusionKeep(uint kind, TreeDrawUniforms draw, uint idx, float3 boxMin, float3 boxMax, uint perGroup)
{
    if (draw.OcclusionPhase == TreeOcclusionOff) return true;
    if (!HiZOccludesBox(OcclusionHiZ, draw.OcclusionInfo, draw.OcclusionViewProj, boxMin, boxMax)) return true;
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

// Adds a task group's counts to the stats; lane 0 calls it.
public void TreeOcclusionCount(uint kind, uint phase, uint tested, uint drawn)
{
    if (phase == TreeOcclusionOff || tested == 0u) return;
    uint slot = (kind * 3u + phase - 1u) * 2u;
    InterlockedAdd(OcclusionStats[slot], tested);
    InterlockedAdd(OcclusionStats[slot + 1u], drawn);
}

// How far draw-time wind can move a point vAlongTree up its tree (TreeWindSway, and a twig's tip flutter).
public float TreeSwayReach(float vAlongTree, float4 windAxisAmp)
{
    float h = min(vAlongTree, 28.0);
    float sway = 1.0239 * windAxisAmp.z * h * h * (1.0 / (18.0 * 18.0));
    return 1.1 * sway + 1.5 * windAxisAmp.w + 0.05;
}

// A stem segment's box: the Hermite curve strays at most 0.3 of the chord from it.
public void TreeStemBox(StemSegmentRecord seg, float4 windAxisAmp, out float3 boxMin, out float3 boxMax)
{
    float reach = max(seg.R0, seg.R1) * 1.05 + 0.3 * length(seg.P1 - seg.P0)
        + TreeSwayReach(max(seg.V0, seg.V1), windAxisAmp);
    boxMin = min(seg.P0, seg.P1) - reach;
    boxMax = max(seg.P0, seg.P1) + reach;
}

// A leaf card's box: it spans size.x along its direction from its base and size.y across.
public void TreeLeafBox(LeafRecord leaf, float4 windAxisAmp, out float3 boxMin, out float3 boxMax)
{
    float2 size = UnpackSize(leaf.PackedSize);
    float3 center = leaf.Pos + UnpackOct(leaf.PackedDir) * (0.5 * size.x);
    float reach = 0.5 * length(size) + TreeSwayReach(UnpackLeafSwayV(leaf.PackedSize), windAxisAmp);
    boxMin = center - reach;
    boxMax = center + reach;
}
