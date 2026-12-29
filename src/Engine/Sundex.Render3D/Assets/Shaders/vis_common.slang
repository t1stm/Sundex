// The visibility buffer: which triangle each pixel shows, in two words, and how to get from there back to its vertices.
//
// word 0: [31:28] who drew it (Vis*), [27] whether word 1 names a meshlet, [26] whether an alpha-masked triangle shows its
//         front, [23:0] the instance
// word 1: a meshlet's index << 7 | its triangle, or without mesh shaders the triangle of the drawn mesh
//
// Both are 0 where nothing drew, and where only custom geometry did, which writes just depth. Custom geometry may instead
// hand over its normal there (vis_forward).
module vis_common;

import r3d_common;
__exported import vis_forward; // VisForwardFallback
__exported import vis_work;    // the kinds of pixels and their worklists

public static const uint VisMeshlet = 1u << 27u;
public static const uint VisFrontFace = 1u << 26u;

// The counters of vis_classify: pixels by kind, then surfaces of edge pixels by kind, and the rest one by one.
public static const uint VisEdgeCounts = 16u;
public static const uint VisPoolCount = 24u; // room for edge surfaces that the frame asked for
public static const uint VisEdgePixelCount = 25u;
public static const uint VisOverflowCount = 26u;
public static const uint VisSeamCount = 27u;

// What vis_classify_msaa says of a pixel: [7] an edge, whose samples show more than one surface.
// An edge:     [3:0] the samples to shade in compute.
// Other ones:  [3:0] the kind to shade it as, or 0, [6] with one sample's surface only, as there was no room for all.
// Both:        [5:4] a sample of the surface that covers most of it. If custom geometry does, an edge has [6] and the other
//              pixels have kind 0 and [6].
public static const uint VisClassEdge = 1u << 7u;
public static const uint VisClassSpecial = 1u << 6u;
public uint VisClassSample(uint pixelClass) { return (pixelClass >> 4u) & 3u; }
public bool CustomGeometryCoversMost(uint pixelClass)
{
    bool shadedInFull = (pixelClass & VisClassEdge) == 0u && (pixelClass & 0xFu) != 0u;
    return !shadedInFull && (pixelClass & VisClassSpecial) != 0u;
}

// Which surface of an edge pixel a sample shows, in [7:0] of its entry in the edge table; [31:8] is the place of the first
// one in the pool of shaded surfaces.
public uint VisEdgeSlot(uint entry, uint index) { return (entry >> (index * 2u)) & 3u; }

public struct VisGeometryData
{
    public float4x4 ViewProj; // sundex.View's, which is only there in render passes
    public uint64_t Indices;
    public uint64_t VertexTemplate;    // SceneBatches.VertexTemplate
    public uint64_t InstanceFrameMeta; // CullingPipeline3D.InstanceFrameMeta
    public uint64_t Pad;
};
[[vk::binding(10, 0)]] public ConstantBuffer<VisGeometryData> VisGeo;

public struct VisTriangle
{
    public uint Instance;
    public uint Material;
    public MorphVertex Vertices[3];
};

public VisTriangle LoadVisTriangle(uint2 vis)
{
    VisTriangle t;
    t.Instance = vis.x & 0xFFFFFFu;
    uint meta = ((uint*)VisGeo.InstanceFrameMeta)[t.Instance];
    if ((vis.x & VisMeshlet) != 0u)
    {
        Meshlet m = LoadMeshlet(vis.y >> 7u);
        uint3 corners = LoadMeshletTriangle(m, vis.y & 0x7Fu);
        float morph = float(meta & 0xFFu) / 255.0;
        for (uint i = 0u; i < 3u; i++) t.Vertices[i] = LoadMorphVertex(m.VertexOffset + corners[i], morph);
        t.Material = LoadMaterialIndex(t.Instance);
        return t;
    }

    // Indexed draws don't morph.
    uint* draw = (uint*)VisGeo.VertexTemplate + (meta >> 8u) * 5u;
    uint* indices = (uint*)VisGeo.Indices + draw[2] + vis.y * 3u;
    for (uint i = 0u; i < 3u; i++) t.Vertices[i] = WholeVertex(indices[i] + draw[3]);
    // The first corner is the one whose flat attributes a fragment shader gets.
    t.Material = LoadMaterialIndex(t.Instance, t.Vertices[0].From);
    return t;
}
