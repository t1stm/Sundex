// AMD GPUOpen procedural mesh-shader grass — LOD2 (Far) Depth pass.
// One lane per blade, with distance-thinned, width-compensated quads.
import sundex;
import r3d_common;
import wind_field;
import grass_common;

[[vk::binding(10, 0)]] StructuredBuffer<GrassPatch> Patches;
[[vk::binding(11, 0)]] ConstantBuffer<GrassDrawUniforms> GrassDraw;
[[vk::binding(12, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(13, 0)]] Sampler2D WindTex0;
[[vk::binding(14, 0)]] Sampler2D WindTex1;
[[vk::binding(15, 0)]] Sampler2DArray TerrainSplat;
[[vk::binding(16, 0)]] Sampler2DArray WorldHeight;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;
[[vk::binding(21, 0)]] StructuredBuffer<uint> Counters; // in the vertex shader, of the blades
[[vk::binding(23, 0)]] StructuredBuffer<PackedGrassBlade> Blades;

struct GrassDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
#endif
};

groupshared uint sAlive;

GrassBlade groupBlade(uint group, uint lane, out uint bladeSlot, out float budget)
{
    // Far patches need 8 blades at most, so one group draws four of them.
    uint patchesPerGroup = uint(GrassDraw.seasonParams.z);
    uint bladesPerPatch = 32u / patchesPerGroup;
    uint patchIdx = group * patchesPerGroup + lane / bladesPerPatch;
    bladeSlot = lane % bladesPerPatch;

    GrassBlade b = (GrassBlade)0;
    budget = 8.0;
    if (patchIdx < Counters[GrassCount(GrassDraw.counts.x)])
    {
        GrassPatch patch = Patches[GrassDraw.counts.x * GrassBucketCapacity + patchIdx];
        budget = lod2BladeBudget(patch, Frame.CameraPosNear.xyz, GrassDraw);
        if (bladeSlot < uint(ceil(budget)))
            b = evaluateGrassBlade(
                patch, lod2BladeIndex(bladeSlot), Frame.CameraPosNear.xyz,
                GrassDraw, Wind, WindTex0, WindTex1, TerrainSplat, WorldHeight, VistaAtlas,
                Wind, WindTex0, WindTex1, false);
    }
    return b;
}

GrassDepthVertex bladeVertex(GrassBlade b, uint corner, float budget, uint bladeSlot)
{
    GrassDepthVertex o;
    o.Pos = CurrentClip(lod2BladeVertex(b, corner, budget, bladeSlot));
#ifndef DEPTH_ONLY
    o.Normal = b.groundNormal;
#endif
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(32, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<GrassDepthVertex, 128> verts,
    OutputIndices<uint3, 64> tris)
{
    uint bladeSlot;
    float budget;
    GrassBlade b = groupBlade(groupId.x, gtid, bladeSlot, budget);

    // Only living blades are emitted: dead ones would still cost vertex and primitive exports.
    if (gtid == 0u) sAlive = 0u;
    GroupMemoryBarrierWithGroupSync();
    if (b.alive) InterlockedOr(sAlive, 1u << gtid);
    GroupMemoryBarrierWithGroupSync();
    uint alive = countbits(sAlive);
    SetMeshOutputCounts(alive * 4u, alive * 2u);
    if (!b.alive) return;
    uint slot = countbits(sAlive & ((1u << gtid) - 1u));

    uint vBase = slot * 4u;
    [unroll]
    for (uint corner = 0u; corner < 4u; ++corner) verts[vBase + corner] = bladeVertex(b, corner, budget, bladeSlot);
    tris[slot * 2u] = uint3(vBase, vBase + 1u, vBase + 3u);
    tris[slot * 2u + 1u] = uint3(vBase, vBase + 3u, vBase + 2u);
}

// 32 blades from grass_blades as one instance, for GPUs without mesh shaders.
[shader("vertex")]
GrassDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint blade = group * 32u + (vertex >> 2u);
    if (blade < Counters[GrassCount(GrassDraw.counts.x)])
    {
        float budget;
        uint slot;
        GrassBlade b = UnpackGrassBlade(Blades[GrassDraw.counts.x * GrassBucketCapacity + blade], Frame.CameraPosNear.xyz, budget, slot);
        return bladeVertex(b, vertex & 3u, budget, slot);
    }
    GrassDepthVertex o = (GrassDepthVertex)0;
    o.Pos = OutsideClip;
    return o;
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(GrassDepthVertex i)
{
}
#else
[shader("fragment")]
float4 fragmentMain(GrassDepthVertex i) : SV_Target0
{
    return float4(normalize(i.Normal), 2.0 + 0.80); // +2.0 tags wind-animated foliage
}
#endif
