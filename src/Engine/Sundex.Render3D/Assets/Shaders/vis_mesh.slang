// The visibility buffer on mesh shaders: task groups cull meshlets, mesh groups emit them.
import sundex;
import r3d_common;
import vis_common;

[SpecializationConstant] const bool AlphaMask = false;

struct VisVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    nointerpolation uint Material : TEXCOORD1;
    nointerpolation uint Instance : TEXCOORD2;
};

struct VisPrimitive
{
    uint Triangle : SV_PrimitiveID; // with its meshlet, as the visibility buffer holds it
};

#ifndef NO_TASK
groupshared TaskPayload sPayload;
groupshared uint sWaveCounts[8];

[shader("amplification")]
[numthreads(32, 1, 1)]
void taskMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex, uint drawIndex : SV_DrawIndex)
{
    uint meshlet, instance;
    bool visible = CullMeshlet(groupId, lane, drawIndex, meshlet, instance);
    uint slot = WavePrefixCountBits(visible);
    uint total = WaveActiveCountBits(visible);

    uint laneCount = WaveGetLaneCount();
    if (laneCount < TaskGroupSize)
    {
        uint waveIdx = lane / laneCount;
        uint waveCount = (TaskGroupSize + laneCount - 1u) / laneCount;
        if (WaveIsFirstLane()) sWaveCounts[waveIdx] = total;
        GroupMemoryBarrierWithGroupSync();
        uint baseOffset = 0u;
        total = 0u;
        for (uint w = 0u; w < waveCount; w++)
        {
            uint c = sWaveCounts[w];
            if (w < waveIdx) baseOffset += c;
            total += c;
        }
        slot += baseOffset;
    }

    if (visible)
    {
        sPayload.Meshlets[slot] = meshlet;
        sPayload.Instances[slot] = instance;
    }
    DispatchMesh(total, 1, 1, sPayload);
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
    OutputVertices<VisVertex, 64> verts, OutputPrimitives<VisPrimitive, 124> prims,
    OutputIndices<uint3, 124> tris)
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
        VisVertex o;
        o.Pos = CurrentClip(mul(float4(vertex.Position(), 1.0), LoadTransform(instance)).xyz);
        o.Uv = AlphaMask ? vertex.Attributes().Uv : float2(0.0);
        o.Material = LoadMaterialIndex(instance);
        o.Instance = instance;
        verts[lane] = o;
    }
    for (uint t = lane; t < m.TriangleCount; t += 64u)
    {
        tris[t] = LoadMeshletTriangle(m, t);
        prims[t].Triangle = meshlet << 7u | t;
    }
}

[shader("fragment")]
uint2 fragmentMain(VisVertex i, bool front : SV_IsFrontFace) : SV_Target0
{
    if (!AlphaMask) return uint2(VisGltfOpaque << 28u | VisMeshlet | i.Instance, MeshPrimitive());
    MaterialRecord mat = Materials[i.Material];
    if (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy)) discard;
    return uint2(VisGltfAlphaMask << 28u | VisMeshlet | (front ? VisFrontFace : 0u) | i.Instance, MeshPrimitive());
}
