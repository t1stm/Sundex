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
    OutputVertices<DepthNormalVertex, 64> verts, OutputIndices<uint3, 124> tris)
{
    Meshlet m = LoadMeshlet(payload.Meshlets[groupId.x]);
    SetMeshOutputCounts(m.VertexCount, m.TriangleCount);
    if (lane < m.VertexCount)
    {
        uint instance = payload.Instances[groupId.x];
        uint vertex = LoadMeshletVertex(m.VertexOffset + lane);
        float4x4 world = LoadTransform(instance);
        VertexAttributes attr = LoadAttributes(vertex);
        DepthNormalVertex o;
        o.Pos = mul(mul(float4(LoadPosition(vertex), 1.0), world), CurrentViewProj());
        o.Uv = AlphaMask ? attr.Uv : float2(0.0);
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
    if (AlphaMask && MaterialAlpha(mat, i.Uv) < mat.AlphaCutoff) discard;
    float3 n = normalize(i.Normal);
    if (AlphaMask && !isFrontFace) n = -n;
    return float4(n, clamp(mat.EmissiveAndRoughness.w, 0.045, 1.0));
}
