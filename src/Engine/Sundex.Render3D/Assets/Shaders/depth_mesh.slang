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

#ifndef NO_TASK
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
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex,
#ifdef NO_TASK
    uint drawIndex : SV_DrawIndex,
#else
    in payload TaskPayload payload,
#endif
    OutputVertices<DepthVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
    uint meshlet, instance;
#ifdef NO_TASK
    if (!CullMeshletGroup(groupId, drawIndex, meshlet, instance))
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }
#else
    meshlet = payload.Meshlets[groupId.x];
    instance = payload.Instances[groupId.x];
#endif
    float morph = DrawnMorph(instance);
    instance = DrawnInstance(instance);
    Meshlet m = LoadMeshlet(meshlet);
    SetMeshOutputCounts(m.VertexCount, m.TriangleCount);
    if (lane < m.VertexCount)
    {
        MorphVertex vertex = LoadMorphVertex(m.VertexOffset + lane, morph);
        DepthVertex o;
        o.Pos = CurrentClip(mul(float4(vertex.Position(), 1.0), LoadTransform(instance)).xyz);
        o.Uv = AlphaMask ? vertex.Attributes().Uv : float2(0.0);
        o.Material = LoadMaterialIndex(instance);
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
    if (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy)) discard;
}
