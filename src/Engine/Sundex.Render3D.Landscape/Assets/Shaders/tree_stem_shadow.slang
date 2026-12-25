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
    return ShadowDrawsStem(seg, Push.Cascade);
}

uint StemPatches(uint idx) { return 1u; }

StemShadowVertex tubeVertex(StemSegmentRecord seg, StemTube tube, uint lane)
{
    StemPoint p = StemTubePoint(seg, tube, lane);
    if (Push.Cascade < 2u) p.Position += StemSnowOffset(p, TreeDraw.Season);

    StemShadowVertex o;
    o.Pos = mul(float4(p.Position, 1.0), Frame.CascadeVP[Push.Cascade]);
    o.Weight = float(TreeShadowCoverage(seg.Meta)) * (1.0 / 31.0);
    return o;
}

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

    if (lane < tube.VertexCount) verts[lane] = tubeVertex(seg, tube, lane);

    for (uint t = lane; t < tube.TriangleCount; t += 64u)
        tris[t] = StemTubeTriangle(tube, t);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
StemShadowVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    StemSegmentRecord seg = Segments[DrawnStem(group)];
    StemTube tube = ShadowStemTube(seg, TreeDraw, Push.Cascade);
    return tubeVertex(seg, tube, tube.GridVertex(vertex, ShadowGridSides));
}

[shader("fragment")]
void fragmentMain(StemShadowVertex i)
{
    if (i.Weight < 1.0 && OrderedTreeSamples(i.Weight, i.Pos.xy, 1u) == 0u)
        discard;
}
