// Depth + world-normal/roughness prepass on mesh shaders (Phase 6 Final Gather active).
// Outputs unit 3D world normal in .rgb (clean 4x MSAA hardware average) and roughness in .a.
import sundex;
import r3d_common;

[SpecializationConstant] const bool AlphaMask = false;

struct DepthNormalVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    nointerpolation uint Material : TEXCOORD2;
    float4 Tangent : TEXCOORD3;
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
    OutputVertices<DepthNormalVertex, 64> verts, OutputIndices<uint3, 124> tris)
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
        float4x4 world = LoadTransform(instance);
        VertexAttributes attr = vertex.Attributes();
        DepthNormalVertex o;
        o.Pos = CurrentClip(mul(float4(vertex.Position(), 1.0), world).xyz);
        o.Uv = attr.Uv;
        o.Tangent = float4(TransformDirection(attr.Tangent.xyz, world), attr.Tangent.w);
        o.Normal = TransformNormal(attr.Normal, world);
        o.Material = LoadMaterialIndex(instance);
        verts[lane] = o;
    }
    for (uint t = lane; t < m.TriangleCount; t += 64u)
        tris[t] = LoadMeshletTriangle(m, t);
}

[shader("fragment")]
float4 fragmentMain(DepthNormalVertex i, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    MaterialRecord mat = Materials[i.Material];
    if (AlphaMask && (MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff || ShouldDitherDiscard(mat.DitherFade, i.Pos.xy))) discard;
    float3 n = MappedNormal(mat, i.Uv, i.Normal, i.Tangent);
    if (AlphaMask && !isFrontFace) n = -n;
    return float4(n, clamp(mat.EmissiveAndRoughness.w, 0.045, 1.0));
}
