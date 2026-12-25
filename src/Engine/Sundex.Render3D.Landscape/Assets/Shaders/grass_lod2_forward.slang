// AMD GPUOpen procedural mesh-shader grass — LOD2 (Far) Opaque Forward pass.
// Distance-thinned, width-compensated quads with the same placement and shading as the nearer blades.
import sundex;
import r3d_common;
import foliage_lighting;
import r3d_forward;
import wind_field;
import grass_common;
import distant_lighting;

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
// Last frame's wind, for motion vectors.
[[vk::binding(17, 0)]] ConstantBuffer<WindFieldParams> PrevWind;
[[vk::binding(18, 0)]] Sampler2D PrevWindTex0;
[[vk::binding(20, 0)]] Sampler2D PrevWindTex1;

struct GrassForwardVertex
{
    float4 Pos : SV_Position;
    centroid float3 WorldPos : TEXCOORD0;
    centroid float3 Normal : TEXCOORD1;
    centroid float2 Uv : TEXCOORD2;
    float4 CurrClip : TEXCOORD3;
    float4 PrevClip : TEXCOORD4;
    nointerpolation float4 Meta : TEXCOORD5;
    nointerpolation float4 Meta2 : TEXCOORD6;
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
                PrevWind, PrevWindTex0, PrevWindTex1, true);
    }
    return b;
}

GrassForwardVertex bladeVertex(GrassBlade b, uint corner, float budget, uint bladeSlot)
{
    float3 leanDir = normalize(b.P2 - b.P0 + float3(0.0, 0.01, 0.0));
    GrassBlade prevBlade = b;
    prevBlade.P1 = b.prevP1;
    prevBlade.P2 = b.prevP2;
    float3 worldPos = lod2BladeVertex(b, corner, budget, bladeSlot);
    float t = corner >= 2u ? 1.0 : 0.0;
    GrassForwardVertex o;
    o.Pos = ViewClip(worldPos);
    o.WorldPos = worldPos;
    o.Normal = normalize(lerp(b.groundNormal, leanDir, 0.30 * t));
    o.Uv = float2((corner & 1u) == 0u ? -1.0 : 1.0, grassShadeAlong(b, t));
    o.CurrClip = ViewClipNoJitter(worldPos);
    o.PrevClip = PrevViewClip(lod2BladeVertex(prevBlade, corner, budget, bladeSlot));
    o.Meta = float4(b.lushness, b.bladeHash, b.trample, b.camDist);
    o.Meta2 = float4(b.dryness, b.clumpAo, b.biome, b.heightRatio);
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(32, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<GrassForwardVertex, 128> verts,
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
GrassForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    uint blade = group * 32u + (vertex >> 2u);
    if (blade < Counters[GrassCount(GrassDraw.counts.x)])
    {
        float budget;
        uint slot;
        GrassBlade b = UnpackGrassBlade(Blades[GrassDraw.counts.x * GrassBucketCapacity + blade], Frame.CameraPosNear.xyz, budget, slot);
        return bladeVertex(b, vertex & 3u, budget, slot);
    }
    GrassForwardVertex o = (GrassForwardVertex)0;
    o.Pos = OutsideClip;
    return o;
}

[shader("fragment")]
ForwardOutput fragmentMain(GrassForwardVertex i, bool isFrontFace : SV_IsFrontFace)
{
    float3 n = normalize(i.Normal);

    float distantSun = distantGroundSun(WorldHeight, VistaAtlas, i.WorldPos, GrassDraw.terrainSeed, GrassDraw.vistaFeatures);
    float3 lit = ShadeGrass(n, i.Uv, i.Meta, i.Meta2, i.WorldPos, i.Pos, GrassDraw.counts.w, distantSun, GrassDraw.seasonParams.x);

    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
