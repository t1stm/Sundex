// The opaque forward pass of wall_relief.
import sundex;
import r3d_common;
import r3d_forward;
import wall_relief;

struct ReliefOcclusionUniforms
{
    float4x4 ViewProj;
    float4 Info;
};
[[vk::binding(13, 0)]] ConstantBuffer<ReliefOcclusionUniforms> ReliefOcclusion;
[[vk::binding(24, 0)]] Sampler2D ReliefOcclusionHiZ;

groupshared bool sReliefSkip;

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
    if (lane == 0u)
        sReliefSkip = ReliefPieceOccluded(groupId.x, ReliefOcclusionHiZ, ReliefOcclusion.ViewProj, ReliefOcclusion.Info);
    GroupMemoryBarrierWithGroupSync();
    if (sReliefSkip)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
    SetMeshOutputCounts(PieceVertices, PieceTriangles);
    if (lane < PieceVertices) verts[lane] = pieceVertex(groupId.x, lane);
    tris[lane] = reliefTriangle(lane);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
ForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    if (ReliefPieceOccluded(group, ReliefOcclusionHiZ, ReliefOcclusion.ViewProj, ReliefOcclusion.Info))
    {
        ForwardVertex o = (ForwardVertex)0;
        o.Pos = OutsideClip;
        return o;
    }
    return pieceVertex(group, reliefTriangle(vertex / 3u)[vertex % 3u]);
}

[shader("fragment")]
ForwardOutput fragmentMain(ForwardVertex i)
{
    return ShadeForward(i, false, false);
}
