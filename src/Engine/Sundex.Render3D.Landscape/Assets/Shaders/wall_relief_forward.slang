// The opaque forward pass of wall_relief.
import sundex;
import r3d_common;
import r3d_forward;
import wall_relief;

ForwardVertex pieceVertex(uint group, uint lane)
{
    uint2 piece = ReliefPieces[group];
    ReliefPatch p = ReliefPatches[piece.x];
    ReliefVertex v = reliefVertex(p, piece.y, lane);
    ForwardVertex o;
    o.Pos = ViewClip(v.Position);
    o.WorldPos = v.Position;
    o.Normal = v.Normal;
    o.Tangent = v.Tangent;
    o.Uv = v.Uv;
    o.CurrClip = ViewClipNoJitter(v.Position);
    // ponytail: objects that move smear while they do, their last transform would have to be handed over too.
    o.PrevClip = PrevViewClip(v.Position);
    o.Material = p.Material;
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
    OutputVertices<ForwardVertex, PieceVertices> verts, OutputIndices<uint3, PieceTriangles> tris)
{
    SetMeshOutputCounts(PieceVertices, PieceTriangles);
    if (lane < PieceVertices) verts[lane] = pieceVertex(groupId.x, lane);
    tris[lane] = reliefTriangle(lane);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
ForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return pieceVertex(group, reliefTriangle(vertex / 3u)[vertex % 3u]);
}

[shader("fragment")]
ForwardOutput fragmentMain(ForwardVertex i)
{
    return ShadeForward(i, false);
}
