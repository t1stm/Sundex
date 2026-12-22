// Sun shadow cascades of GPU-generated Hermite spline stem segments.
import sundex;
import r3d_common;
import tree_common;
import tree_stems;

#include "tree_stem_groups.slang"

struct StemShadowVertex
{
    float4 Pos : SV_Position;
    nointerpolation float Weight : TEXCOORD0;
};

bool DrawsStem(uint place, uint perGroup, out uint idx)
{
    idx = place;
    if (place >= min(Counters[CntSegments], TreeDraw.MaxSegments)) return false;
    StemSegmentRecord seg = Segments[idx];
    if ((UnpackVisMask(seg.Meta) & (1u << (Push.Cascade + 1u))) == 0u) return false;
    // Cull sub-texel twigs in far shadow cascades (C2: 5.37 cm/texel, C3: 12.7 cm/texel).
    return Push.Cascade < 2u || max(seg.R0, seg.R1) >= (Push.Cascade == 2u ? 0.022 : 0.055);
}

uint StemPatches(uint idx) { return 1u; }

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, STEM_PAYLOAD
    OutputVertices<StemShadowVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
    uint patch;
    uint idx = GROUP_STEM(patch);
    if (idx == NoStem)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    StemSegmentRecord seg = Segments[idx];
    StemTube tube = ShadowStemTube(seg, TreeDraw, Push.Cascade);
    SetMeshOutputCounts(tube.VertexCount, tube.TriangleCount);

    if (lane < tube.VertexCount)
    {
        StemPoint p = StemTubePoint(seg, tube, lane);
        if (Push.Cascade < 2u) p.Position += StemSnowOffset(p, TreeDraw.Season);

        StemShadowVertex o;
        o.Pos = mul(float4(p.Position, 1.0), Frame.CascadeVP[Push.Cascade]);
        o.Weight = float(TreeShadowCoverage(seg.Meta)) * (1.0 / 31.0);
        verts[lane] = o;
    }

    for (uint t = lane; t < tube.TriangleCount; t += 64u)
        tris[t] = StemTubeTriangle(tube, t);
}

[shader("fragment")]
void fragmentMain(StemShadowVertex i)
{
    if (i.Weight < 1.0 && OrderedTreeSamples(i.Weight, i.Pos.xy, 1u) == 0u)
        discard;
}
