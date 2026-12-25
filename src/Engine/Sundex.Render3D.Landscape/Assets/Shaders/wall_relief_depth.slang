// The depth prepass of wall_relief, with the normals and roughness that the final gather reads.
import sundex;
import r3d_common;
import wall_relief;

struct ReliefDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float2 Uv : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    nointerpolation uint Material : TEXCOORD2;
    float4 Tangent : TEXCOORD3;
#endif
};

ReliefDepthVertex pieceVertex(uint group, uint lane)
{
    uint2 piece = ReliefPieces[group];
    ReliefPatch p = ReliefPatches[piece.x];
    ReliefVertex v = reliefVertex(p, piece.y, lane);
    ReliefDepthVertex o;
    o.Pos = ViewClip(v.Position);
#ifndef DEPTH_ONLY
    o.Uv = v.Uv;
    o.Normal = v.Normal;
    o.Material = p.Material;
    o.Tangent = v.Tangent;
#endif
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
    OutputVertices<ReliefDepthVertex, PieceVertices> verts, OutputIndices<uint3, PieceTriangles> tris)
{
    SetMeshOutputCounts(PieceVertices, PieceTriangles);
    if (lane < PieceVertices) verts[lane] = pieceVertex(groupId.x, lane);
    tris[lane] = reliefTriangle(lane);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
ReliefDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return pieceVertex(group, reliefTriangle(vertex / 3u)[vertex % 3u]);
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(ReliefDepthVertex i)
{
}
#else
[shader("fragment")]
float4 fragmentMain(ReliefDepthVertex i) : SV_Target0
{
    MaterialRecord mat = Materials[i.Material];
    return float4(MappedNormal(mat, i.Uv, i.Normal, i.Tangent), clamp(mat.EmissiveAndRoughness.w, 0.045, 1.0));
}
#endif
