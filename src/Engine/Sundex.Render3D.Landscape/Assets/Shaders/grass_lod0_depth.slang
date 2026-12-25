// AMD GPUOpen procedural mesh-shader grass — LOD0 Depth pass.
// 32 blades/patch and one thread per blade. LOD1 includes this file with two segments per blade instead of three.
import sundex;
import r3d_common;
import wind_field;
import grass_common;

#ifndef GRASS_SEGMENTS
#define GRASS_SEGMENTS 3
#endif
static const uint BladeVertices = GRASS_SEGMENTS * 2u + 2u;
static const uint BladeTriangles = GRASS_SEGMENTS * 2u;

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

GrassBlade groupBlade(uint patchIdx, uint blade)
{
    GrassPatch patch = Patches[GrassDraw.counts.x * GrassBucketCapacity + patchIdx];

    return evaluateGrassBlade(
        patch, blade, Frame.CameraPosNear.xyz,
        GrassDraw, Wind, WindTex0, WindTex1, TerrainSplat, WorldHeight, VistaAtlas,
        Wind, WindTex0, WindTex1, false);
}

GrassDepthVertex bladeVertex(GrassBlade b, uint localV)
{
    uint row = localV >> 1u;
    float sideSign = (localV & 1u) == 0u ? -1.0 : 1.0;

    float3 worldPos = b.P0;
    if (b.alive)
    {
        float t = float(row) * (1.0 / float(GRASS_SEGMENTS));
        float3 center, tanDir;
        evalGrassBezier(b.P0, b.P1, b.P2, t, center, tanDir);
        float halfW = grassBladeHalfWidth(b, t);
        worldPos = center + b.side * (sideSign * halfW);
    }

    GrassDepthVertex o;
    o.Pos = CurrentClip(worldPos);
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
    OutputVertices<GrassDepthVertex, 32u * BladeVertices> verts,
    OutputIndices<uint3, 32u * BladeTriangles> tris)
{
    uint patchIdx = groupId.x;
    if (patchIdx >= Counters[GrassCount(GrassDraw.counts.x)])
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    GrassBlade b = groupBlade(patchIdx, gtid);

    // Only living blades are emitted: dead ones would still cost vertex and primitive exports.
    if (gtid == 0u) sAlive = 0u;
    GroupMemoryBarrierWithGroupSync();
    if (b.alive) InterlockedOr(sAlive, 1u << gtid);
    GroupMemoryBarrierWithGroupSync();
    uint alive = countbits(sAlive);
    SetMeshOutputCounts(alive * BladeVertices, alive * BladeTriangles);
    if (!b.alive) return;
    uint slot = countbits(sAlive & ((1u << gtid) - 1u));

    for (uint localV = 0u; localV < BladeVertices; ++localV)
        verts[slot * BladeVertices + localV] = bladeVertex(b, localV);

    for (uint seg = 0u; seg < GRASS_SEGMENTS; ++seg)
    {
        uint vBase = slot * BladeVertices + seg * 2u;
        tris[slot * BladeTriangles + seg * 2u] = uint3(vBase, vBase + 1u, vBase + 3u);
        tris[slot * BladeTriangles + seg * 2u + 1u] = uint3(vBase, vBase + 3u, vBase + 2u);
    }
}

// 32 blades from grass_blades as one instance, for GPUs without mesh shaders.
[shader("vertex")]
GrassDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint blade = group * 32u + vertex / BladeVertices;
    if (blade < Counters[GrassCount(GrassDraw.counts.x)])
    {
        float budget;
        uint slot;
        return bladeVertex(UnpackGrassBlade(Blades[GrassDraw.counts.x * GrassBucketCapacity + blade], Frame.CameraPosNear.xyz, budget, slot),
            vertex % BladeVertices);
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
