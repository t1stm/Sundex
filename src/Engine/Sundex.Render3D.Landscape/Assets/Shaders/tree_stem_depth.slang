// Camera depth prepass of GPU-generated Hermite spline stem segments.
import sundex;
import r3d_common;
import tree_common;
import tree_stems;
import tree_bark_maps;
import seasons;
import tree_occlusion;

#include "tree_stem_groups.slang"

[[vk::binding(10, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;

struct StemDepthVertex
{
    float4 Pos : SV_Position;
    nointerpolation float Weight : TEXCOORD0;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD1;
    float3 WorldPos : TEXCOORD2;
#endif
};

bool DrawsStem(uint place, uint perGroup, out uint idx)
{
    return CameraDrawsStem(Segments, Counters, TreeDraw, place, perGroup, idx);
}

uint StemPatches(uint idx)
{
    StemSegmentRecord seg = Segments[idx];
    return CameraStemPatches(seg, Species[UnpackSpecies(seg.Meta)], TreeDraw);
}

StemDepthVertex tubeVertex(StemSegmentRecord seg, StemTube tube, uint lane, bool relief, TreeSpeciesGpu species)
{
    StemPoint p = StemTubePoint(seg, tube, lane);
    float3 snow = StemSnowOffset(p, TreeDraw.Season);
    if (relief) p.Position += StemRelief(seg, tube, p, species);
    p.Position += snow;

    StemDepthVertex o;
    o.Pos = ViewClip(p.Position);
    o.Weight = float(TreeCameraCoverage(seg.Meta)) * (1.0 / 63.0);
#ifndef DEPTH_ONLY
    o.Normal = p.Normal;
    o.WorldPos = p.Position;
#endif
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, STEM_PAYLOAD
    OutputVertices<StemDepthVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
    uint patch;
    uint idx = GROUP_STEM(patch);
    if (idx == NoStem)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    StemSegmentRecord seg = Segments[idx];
    TreeSpeciesGpu species = Species[UnpackSpecies(seg.Meta)];
    bool relief = StemsHavePatches && StemHasRelief(seg, species);
    StemTube tube = CameraStemTube(seg, relief, TreeDraw);
    tube.SelectPatch(patch);
    if (StemPatchHidden(seg, tube))
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    SetMeshOutputCounts(tube.VertexCount, tube.TriangleCount);

    if (lane < tube.VertexCount) verts[lane] = tubeVertex(seg, tube, lane, relief, species);

    for (uint t = lane; t < tube.TriangleCount; t += 64u)
        tris[t] = StemTubeTriangle(tube, t);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
StemDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    StemSegmentRecord seg = Segments[DrawnStem(group)];
    StemTube tube = CameraStemTube(seg, false, TreeDraw);
    tube.FitGrid();
    return tubeVertex(seg, tube, tube.GridVertex(vertex, GridSides), false, Species[UnpackSpecies(seg.Meta)]);
}

#ifdef DEPTH_ONLY
[shader("fragment")]
uint fragmentMain(StemDepthVertex i) : SV_Coverage
{
    uint coverage = OrderedTreeSamples(i.Weight, i.Pos.xy, TreeDraw.Samples);
    if (coverage == 0u) discard;
    return coverage;
}
#else
struct DepthNormalCoverageOutput
{
    float4 NormalRoughness : SV_Target0;
    uint Coverage : SV_Coverage;
};

[shader("fragment")]
DepthNormalCoverageOutput fragmentMain(StemDepthVertex i)
{
    uint coverage = OrderedTreeSamples(i.Weight, i.Pos.xy, TreeDraw.Samples);
    if (coverage == 0u) discard;
    float3 n = normalize(i.Normal);
    float snowAmt = seasonStemSnowMask(i.WorldPos, n, TreeDraw.Season);
    DepthNormalCoverageOutput o;
    o.NormalRoughness = float4(n, lerp(0.88, 0.65, snowAmt));
    o.Coverage = coverage;
    return o;
}
#endif
