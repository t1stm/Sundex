// Generates a 33x33 chunk-local RtVertex heightfield for one 32x32 m terrain BLAS slot.
// Coordinates are chunk-local in XZ (0..32 m) and world-space in Y so the TLAS instance
// matrix carries only (chunkX * 32, 0, chunkZ * 32) translation for full FP32 BVH precision.
// Encodes biome/splat/meadow-blended diffuse bounce albedo (sqrt-encoded linear RGB) and
// roughness (A) into RtVertex.PackedTintAo so r3d_rt_hit.slang needs zero landscape coupling.
import world_terrain;
import level_data;
import meadow_surface;
import r3d_rt_common;
import sundex_bindless;
import seasons;

[[vk::binding(0, 0)]] RWStructuredBuffer<RtVertex> OutVertices;
[[vk::binding(21, 0)]] StructuredBuffer<uint> LevelData;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

struct TerrainRtEmitPush
{
    float2 ChunkOriginXZ;
    int    Seed;
    uint   Features;
    float  Season;
    float  ReliefDepth; // the drawn ground's relief lies this far below it at most
};
[[vk::push_constant]] ConstantBuffer<TerrainRtEmitPush> Push;

static const uint VertsPerSide = 33u;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= VertsPerSide || tid.y >= VertsPerSide) return;

    float2 localXZ = float2(float(tid.x), float(tid.y));
    float2 worldXZ = Push.ChunkOriginXZ + localXZ;
    float h = evalLevelHeight(worldXZ, Push.Seed, LevelData);
    float3 n = evalLevelNormal(worldXZ, 1.0, Push.Seed, LevelData);

    uint surface = evalLevelWorldSurface(worldXZ, h, n.y, Push.Seed, LevelData, SurfaceMaterials);
    bool geology = (Push.Features & GeologicalMaterials) != 0u;
    bool forestEdges = (Push.Features & ForestEdges) != 0u;
    float4 vista = (Push.Features & VistaPlacement) != 0u
        ? evalLevelVistaSurface(worldXZ, Push.Seed, Push.Features, LevelData, SurfaceMaterials)
        : float4(0.0);

    float lush = worldFbm(worldXZ.x / 26.0, worldXZ.y / 26.0, 3, 10, Push.Seed);
    float wStone = surface == SurfaceIdStone ? 1.0 : 0.0;
    float wDirt  = surface == SurfaceIdDirt  ? 1.0 : 0.0;
    float wTree  = surface == SurfaceIdTree  ? 1.0 : 0.0;
    float wGrass = surface == SurfaceIdGrass ? 1.0 : 0.0;

    if (geology)
    {
        wStone = vista.g;
        wDirt = vista.r;
        float vegetated = saturate(1.0 - wStone - wDirt);
        wTree *= vegetated;
        wGrass = vegetated - wTree;
        lush = lerp(lush, vista.b, 0.67);
    }
    if (forestEdges)
    {
        wGrass = (wGrass + wTree) * (1.0 - vista.a);
        wDirt *= 1.0 - vista.a;
        wTree = (1.0 - wStone) * vista.a;
    }

    float nMed = worldNoise(worldXZ.x * 0.22, worldXZ.y * 0.22, 41, Push.Seed);
    float nMacro = worldNoise(worldXZ.x * 0.035, worldXZ.y * 0.035, 42, Push.Seed);

    float season = Push.Season;
    float autumnW = seasonAutumnWeight(season);

    // Grass clearings blend soil thatch with the integrated grass-blade bounce albedo so sunlit
    // meadows bounce rich seasonal bounce onto shadowed trunks and undersides.
    float3 thatchCol = float3(0.070, 0.115, 0.028) * seasonMeadowProxyTint(season);
    float3 meadowBounce = integratedMeadowColor(lush, SurfaceTagGrass, season) * 1.15;
    float3 grassCol = lerp(thatchCol, meadowBounce, 0.85);
    if (geology)
        grassCol *= lerp(float3(1.07, 0.98, 0.84), float3(0.87, 1.06, 0.90), vista.b);

    float3 dirtCol = lerp(float3(0.115, 0.072, 0.040), float3(0.155, 0.102, 0.056), nMed);
    if (geology)
        dirtCol *= lerp(1.12, 0.64, vista.b);

    float3 stoneCol = lerp(float3(0.145, 0.140, 0.128), float3(0.225, 0.215, 0.195), nMacro);
    float alpineScree = smoothstep(180.0, 245.0, h) * smoothstep(0.74, 0.92, n.y);
    stoneCol = lerp(stoneCol, float3(0.32, 0.31, 0.29), alpineScree * 0.45);

    // Woodland litter under tree stands (warmer brown-olive humus, turning golden leaf litter in autumn).
    float3 forestFloor = forestEdges
        ? lerp(float3(0.057, 0.043, 0.023), float3(0.040, 0.031, 0.014), vista.a) * lerp(0.82, 1.14, nMed)
        : float3(0.034, 0.046, 0.017) * lerp(0.85, 1.15, nMed);
    if (autumnW > 0.001)
    {
        float coniferMix = smoothstep(30.0, 105.0, h);
        float3 fallenLeaves = lerp(float3(0.185, 0.095, 0.024), float3(0.240, 0.155, 0.032), nMed);
        forestFloor = lerp(forestFloor, fallenLeaves, autumnW * (1.0 - coniferMix * 0.75) * 0.72);
    }

    float3 linearAlbedo = (grassCol * wGrass + dirtCol * wDirt + stoneCol * wStone + forestFloor * wTree)
                        * lerp(0.90, 1.10, nMacro);
    if (!geology)
    {
        float cliffMask = smoothstep(0.84, 0.72, n.y);
        linearAlbedo = lerp(linearAlbedo, stoneCol, cliffMask * 0.85);
    }

    float canopyShelter = forestEdges ? vista.a : wTree;
    float snowMul = 1.0;
    float roughness = lerp(0.92, 0.85, wStone);

    uint packed = levelSampleSurfacePackedGrid(LevelData, int(round(worldXZ.x)), int(round(worldXZ.y)));
    uint coverByte = (packed >> 24u) & 0xFFu;
    if (coverByte > 0u)
    {
        float coverF = float(coverByte) * (1.0 / 255.0);
        float bF = float((packed >> 16u) & 0xFFu) * (1.0 / 255.0);
        SurfaceMaterialGpu mA = SurfaceMaterials[packed & 0xFFu];
        SurfaceMaterialGpu mB = SurfaceMaterials[(packed >> 8u) & 0xFFu];
        float3 colA = mA.Variant == VariantTextured && mA.AlbedoTexIdx != 0u
            ? sxTextures[NonUniformResourceIndex(mA.AlbedoTexIdx - 1u)].SampleLevel(sxSamplers[4u], worldXZ / max(mA.TileMeters, 0.1), 0.0).rgb * max(mA.HighColorGrass.rgb, float3(0.01))
            : lerp(mA.LowColorRoughness.rgb, mA.HighColorGrass.rgb, mA.Variant == VariantRock ? nMacro : nMed);
        float3 colB = mB.Variant == VariantTextured && mB.AlbedoTexIdx != 0u
            ? sxTextures[NonUniformResourceIndex(mB.AlbedoTexIdx - 1u)].SampleLevel(sxSamplers[4u], worldXZ / max(mB.TileMeters, 0.1), 0.0).rgb * max(mB.HighColorGrass.rgb, float3(0.01))
            : lerp(mB.LowColorRoughness.rgb, mB.HighColorGrass.rgb, mB.Variant == VariantRock ? nMacro : nMed);
        if (mA.Variant == VariantMeadow) colA *= seasonMeadowProxyTint(season);
        if (mB.Variant == VariantMeadow) colB *= seasonMeadowProxyTint(season);
        float3 paintAlbedo = lerp(colA, colB, bF) * (mA.Variant == VariantTextured && mB.Variant == VariantTextured ? 1.0 : lerp(0.90, 1.10, nMacro));
        float paintRough = lerp(mA.LowColorRoughness.w, mB.LowColorRoughness.w, bF);
        float paintSnow = lerp(mA.SnowResponse, mB.SnowResponse, bF);
        linearAlbedo = lerp(linearAlbedo, paintAlbedo, coverF);
        roughness = lerp(roughness, paintRough, coverF);
        snowMul = lerp(1.0, paintSnow, coverF);
    }

    float snowCover = seasonGroundSnowCover(season, h, n.y, canopyShelter, 0.65 * nMacro + 0.35 * nMed, levelSnowLine(LevelData)) * snowMul;
    if (snowCover > 0.001)
        linearAlbedo = lerp(linearAlbedo, SnowAlbedo * lerp(0.94, 1.04, nMed), snowCover);

    linearAlbedo = clamp(linearAlbedo, float3(0.0), float3(0.92));
    roughness = lerp(roughness, 0.65, snowCover);

    RtVertex v;
    v.Position = float3(localXZ.x, h - Push.ReliefDepth, localXZ.y);
    v.PackedOctNormal = PackRtOctNormal(n);
    v.PackedHalfUV = PackRtHalfUV(localXZ * (1.0 / 32.0));
    v.PackedTintAo = PackRtTintAo(float4(sqrt(saturate(linearAlbedo)), roughness));
    OutVertices[tid.y * VertsPerSide + tid.x] = v;
}
