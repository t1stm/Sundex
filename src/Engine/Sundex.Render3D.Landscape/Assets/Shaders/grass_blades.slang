// Works out every living blade of one bucket once, for GPUs without mesh shaders: their vertex shaders would do it again for
// each of a blade's vertices, and for the dead blades too.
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
[[vk::binding(17, 0)]] ConstantBuffer<WindFieldParams> PrevWind;
[[vk::binding(18, 0)]] Sampler2D PrevWindTex0;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;
[[vk::binding(20, 0)]] Sampler2D PrevWindTex1;
[[vk::binding(21, 0)]] StructuredBuffer<uint> Counters;
[[vk::binding(23, 0)]] RWStructuredBuffer<PackedGrassBlade> Blades;
[[vk::binding(24, 0)]] RWStructuredBuffer<uint> BladeCounters;

[shader("compute")]
[numthreads(32, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint bucket = GrassDraw.counts.x;
    uint patchesPerGroup = uint(GrassDraw.seasonParams.z);
    uint bladesPerPatch = 32u / patchesPerGroup;
    uint patchIdx = groupId.x * patchesPerGroup + lane / bladesPerPatch;
    if (patchIdx >= Counters[GrassCount(bucket)]) return;

    GrassPatch patch = Patches[bucket * GrassBucketCapacity + patchIdx];
    uint slot = lane % bladesPerPatch;
    uint blade = slot;
    float budget = 32.0;
    if (GrassDraw.counts.z == 2u)
    {
        budget = lod2BladeBudget(patch, Frame.CameraPosNear.xyz, GrassDraw);
        if (slot >= uint(ceil(budget))) return;
        blade = lod2BladeIndex(slot);
    }
    GrassBlade b = evaluateGrassBlade(
        patch, blade, Frame.CameraPosNear.xyz,
        GrassDraw, Wind, WindTex0, WindTex1, TerrainSplat, WorldHeight, VistaAtlas,
        PrevWind, PrevWindTex0, PrevWindTex1, true);
    if (!b.alive) return;

    uint index;
    InterlockedAdd(BladeCounters[GrassCount(bucket)], 1u, index);
    if (index < GrassBucketCapacity) Blades[bucket * GrassBucketCapacity + index] = PackGrassBlade(b, budget, slot);
}
