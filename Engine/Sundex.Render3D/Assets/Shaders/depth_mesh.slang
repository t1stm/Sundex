// Depth only on mesh shaders, for the camera's prepass (when Phase 6 normal prepass is off) and shadow cascades.
import sundex;
import r3d_common;

[SpecializationConstant] const bool AlphaMask = false;

struct DepthVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Material : TEXCOORD1;
};

groupshared TaskPayload sPayload;
groupshared uint sCount;

[shader("amplification")]
[numthreads(32, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, uint drawIndex : SV_DrawIndex)
{
    if (lane == 0u) sCount = 0u;
    GroupMemoryBarrierWithGroupSync();
    uint meshlet, instance;
    if (CullMeshlet(groupId, lane, drawIndex, meshlet, instance))
    {
        uint slot;
        InterlockedAdd(sCount, 1u, slot);
        sPayload.Meshlets[slot] = meshlet;
        sPayload.Instances[slot] = instance;
    }
    GroupMemoryBarrierWithGroupSync();
    DispatchMesh(sCount, 1, 1, sPayload);
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, in payload TaskPayload payload,
    OutputVertices<DepthVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
    Meshlet m = LoadMeshlet(payload.Meshlets[groupId.x]);
    SetMeshOutputCounts(m.VertexCount, m.TriangleCount);
    if (lane < m.VertexCount)
    {
        uint vertex = LoadMeshletVertex(m.VertexOffset + lane);
        DepthVertex o;
        o.Pos = mul(mul(float4(LoadPosition(vertex), 1.0), LoadTransform(payload.Instances[groupId.x])), CurrentViewProj());
        o.Uv = AlphaMask ? LoadAttributes(vertex).Uv : float2(0.0);
        o.Material = LoadMaterialIndex(payload.Instances[groupId.x]);
        verts[lane] = o;
    }
    for (uint t = lane; t < m.TriangleCount; t += 64u)
        tris[t] = LoadMeshletTriangle(m, t);
}

[shader("fragment")]
void fragmentMain(DepthVertex i)
{
    if (!AlphaMask) return;
    MaterialRecord mat = Materials[i.Material];
    if (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff) discard;
}
