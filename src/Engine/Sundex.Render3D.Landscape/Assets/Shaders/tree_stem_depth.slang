// Camera depth prepass of GPU-generated Hermite spline stem segments. With VIS_IDS, it also writes which triangle each sample
// shows into the visibility buffer; NO_MESH then says that the vertex stage draws them.
import sundex;
import r3d_common;
import tree_common;
import tree_stems;
import tree_bark_maps;
import tree_bark;
import seasons;
import tree_occlusion;
#ifdef VIS_IDS
import vis_work;
#endif

#include "tree_stem_groups.slang"

[[vk::binding(10, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;

struct StemDepthVertex
{
    float4 Pos : SV_Position;
    nointerpolation float Weight : TEXCOORD0;
#ifdef VIS_IDS
    nointerpolation uint Stem : TEXCOORD1; // word 0 without the kind
#endif
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD1;
    float3 WorldPos : TEXCOORD2;
    float3 Tangent : TEXCOORD3;
    float3 BarkCoord : TEXCOORD4;
    nointerpolation uint Meta : TEXCOORD5;
    nointerpolation float SeedHash : TEXCOORD6;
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
#ifdef VIS_IDS
    o.Stem = 0u;
#endif
    o.Pos = ViewClip(p.Position);
    o.Weight = float(TreeCameraCoverage(seg.Meta)) * (1.0 / 63.0);
#ifndef DEPTH_ONLY
    o.Normal = p.Normal - p.Along * p.RootSlope;
    o.WorldPos = p.Position;
    o.Tangent = cross(p.Along, p.Normal);
    o.BarkCoord = float3(p.Angle / TwoPi, lerp(seg.V0, seg.V1, p.V), TwoPi * p.Radius);
    o.Meta = seg.Meta;
    o.SeedHash = seg.SeedHash;
#endif
    return o;
}

#ifdef VIS_IDS
struct StemPrimitive
{
    uint Triangle : SV_PrimitiveID; // VisStemTriangle
};
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, STEM_PAYLOAD
    OutputVertices<StemDepthVertex, 64> verts,
#ifdef VIS_IDS
    OutputPrimitives<StemPrimitive, 124> prims,
#endif
    OutputIndices<uint3, 124> tris)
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

    if (lane < tube.VertexCount)
    {
        StemDepthVertex v = tubeVertex(seg, tube, lane, relief, species);
#ifdef VIS_IDS
        v.Stem = idx | (relief ? VisStemRelief : 0u);
#endif
        verts[lane] = v;
    }

    for (uint t = lane; t < tube.TriangleCount; t += 64u)
    {
        tris[t] = StemTubeTriangle(tube, t);
#ifdef VIS_IDS
        prims[t].Triangle = VisStemTriangle(patch, t);
#endif
    }
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
StemDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint idx = DrawnStem(group);
    StemSegmentRecord seg = Segments[idx];
    StemTube tube = CameraStemTube(seg, false, TreeDraw);
    tube.FitGrid();
    StemDepthVertex v = tubeVertex(seg, tube, tube.GridVertex(vertex, GridSides), false, Species[UnpackSpecies(seg.Meta)]);
#ifdef VIS_IDS
    v.Stem = idx | VisStemGrid;
#endif
    return v;
}

#ifdef VIS_IDS
struct VisCoverageOutput
{
    uint2 Id : SV_Target0;
    uint Coverage : SV_Coverage;
};

[shader("fragment")]
VisCoverageOutput fragmentMain(StemDepthVertex i
#ifdef NO_MESH
    , uint triangle : SV_PrimitiveID
#endif
    )
{
#ifndef NO_MESH
    uint triangle = MeshPrimitive();
#endif
    VisCoverageOutput o;
    o.Coverage = OrderedTreeSamples(i.Weight, i.Pos.xy, TreeDraw.Samples);
    if (o.Coverage == 0u) discard;
    o.Id = uint2(VisTreeStem << 28u | i.Stem, triangle);
    return o;
}
#elif defined(DEPTH_ONLY)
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
    // Before the discard and the branches: derivatives need all four pixels of the quad.
    float2 barkDx = ddx(i.BarkCoord.xy);
    float2 barkDy = ddy(i.BarkCoord.xy);
    uint coverage = OrderedTreeSamples(i.Weight, i.Pos.xy, TreeDraw.Samples);
    if (coverage == 0u) discard;
    DepthNormalCoverageOutput o;
    o.NormalRoughness = StemNormalRoughness(Species[UnpackSpecies(i.Meta)], i.Meta, i.SeedHash, i.WorldPos, i.Normal, i.Tangent,
        i.BarkCoord, barkDx, barkDy, TreeDraw.Season);
    o.Coverage = coverage;
    return o;
}
#endif
