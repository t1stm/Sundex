// Nested GPU clipmap terrain — Opaque Forward pass.
// Exact vertex parity with terrain_depth.slang + multi-scale procedural surface shading from
// 0 m earthy thatch/dirt/stratified cliffs out to 14+ km wooded ridges and alpine peaks.
import sundex;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import world_terrain;
import surface_noise;
import surface_materials;
import meadow_surface;
import phase3_lighting;
import meadow_lighting;
import wind_field;
import forest_crown;
import seasons;

public struct TerrainTileGpu
{
    public float4 originStepLevel;  // xy = tile world origin XZ, z = meshStep (1<<L), w = float(level)
    public float4 ringOriginExtent; // xy = ringOrigin_L, z = halfExtent_L, w = 0
};

public struct TerrainDrawUniforms
{
    public uint TileCount;
    public int  Seed;
    public uint Features;
    public float Season;
    public float4 GrassHandoff;
};

[[vk::binding(10, 0)]] StructuredBuffer<TerrainTileGpu> Tiles;
[[vk::binding(11, 0)]] ConstantBuffer<TerrainDrawUniforms> DrawInfo;
[[vk::binding(12, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(13, 0)]] Sampler2D WindTex0;
[[vk::binding(14, 0)]] Sampler2D WindTex1;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(17, 0)]] Sampler2DArray SplatAtlas;
[[vk::binding(18, 0)]] ConstantBuffer<SurfaceMaterialSettings> GroundMaterial;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct TerrainForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float4 CurrClip : TEXCOORD2;
    float4 PrevClip : TEXCOORD3;
    nointerpolation uint Level : TEXCOORD4;
    float Morph : TEXCOORD5;
};

static const uint TileCells = 8u;
static const uint TileVertsSide = 9u;

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<TerrainForwardVertex, 81> verts,
    OutputIndices<uint3, 128> tris)
{
    uint localIdx = groupId.x;
    if (localIdx >= DrawInfo.TileCount)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    SetMeshOutputCounts(81u, 128u);
    TerrainTileGpu tile = Tiles[Push.FirstBatch + localIdx];
    float2 tileOrigin = tile.originStepLevel.xy;
    float step = tile.originStepLevel.z;
    uint level = uint(tile.originStepLevel.w + 0.5);
    float2 ringOrigin = tile.ringOriginExtent.xy;
    float halfExtent = tile.ringOriginExtent.z;

    if (gtid < 81u)
    {
        uint lx = gtid % TileVertsSide;
        uint lz = gtid / TileVertsSide;
        float2 worldXZ = tileOrigin + float2(float(lx), float(lz)) * step;
        int ix = int(round(tileOrigin.x / step)) + int(lx);
        int iz = int(round(tileOrigin.y / step)) + int(lz);

        float morph = terrainRingMorph(worldXZ, ringOrigin, halfExtent, level);
        float h = terrainVertexHeight(HeightAtlas, worldXZ, int2(ix, iz), step, level, morph);
        float3 nFine = sampleClipmapNormal(HeightAtlas, worldXZ, level);
        float3 n = nFine;
        if (morph > 0.001 && level < ClipmapLevels - 1u)
        {
            float3 nCoarse = sampleClipmapNormal(HeightAtlas, worldXZ, level + 1u);
            n = normalize(lerp(nFine, nCoarse, morph));
        }

        float3 worldPos = float3(worldXZ.x, h, worldXZ.y);
        TerrainForwardVertex o;
        o.Pos = mul(float4(worldPos, 1.0), View.ViewProjection);
        o.WorldPos = worldPos;
        o.Normal = n;
        o.CurrClip = mul(float4(worldPos, 1.0), Frame.ViewProjNoJitter);
        o.PrevClip = mul(float4(worldPos, 1.0), Frame.PrevViewProj);
        o.Level = level;
        o.Morph = morph;
        verts[gtid] = o;
    }

    uint quad = gtid >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    uint a = qz * TileVertsSide + qx;
    uint b = a + 1u;
    uint c = a + TileVertsSide;
    uint d = c + 1u;
    tris[gtid] = (gtid & 1u) == 0u ? uint3(c, d, b) : uint3(c, b, a);
}

float hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float valueNoise2D(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + float2(1.0, 0.0));
    float c = hash21(i + float2(0.0, 1.0));
    float d = hash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

[shader("fragment")]
ForwardOutput fragmentMain(TerrainForwardVertex i)
{
    uint level = min(i.Level, ClipmapLevels - 1u);
    float4 splat = sampleClipmapSplat(SplatAtlas, i.WorldPos.xz, level, i.Morph);
    bool geology = (DrawInfo.Features & GeologicalMaterials) != 0u;
    bool forestEdges = (DrawInfo.Features & ForestEdges) != 0u;
    float4 vista = (DrawInfo.Features & VistaPlacement) != 0u
        ? sampleVistaSurface(VistaAtlas, i.WorldPos.xz, level, i.Morph) : float4(0.0);

    // Recompute crisp fragment normal from the heightmap so hills stay sharp even at coarse clipmap levels.
    float3 N = normalize(i.Normal);
    if (level <= 4u)
    {
        float3 nHi = sampleClipmapNormal(HeightAtlas, i.WorldPos.xz, level);
        N = normalize(lerp(N, nHi, 0.65));
    }

    float3 toCamera = Frame.CameraPosNear.xyz - i.WorldPos;
    float dist = length(toCamera);
    float height = i.WorldPos.y;
    float tag = splat.a;        // 0.00 Stone, 0.25 Dirt, 0.55 Tree, 1.00 Grass
    float lush = splat.b;
    float heightFactor = splat.g;

    // Smooth surface weights from bilinear-filtered (splat.r, splat.a).
    // Gate wTree by splat.r (real forest has r >= 0.78, while a Grass<->Dirt border passes through a=0.55 at r~0.40)
    // so dirt patch borders blend cleanly into grass with zero dark humus outline!
    float wStone = 1.0 - smoothstep(0.06, 0.20, tag);
    float wDirt  = (1.0 - smoothstep(0.28, 0.68, splat.r)) * smoothstep(0.08, 0.22, tag);
    float wTree  = smoothstep(0.36, 0.50, tag) * (1.0 - smoothstep(0.64, 0.84, tag)) * smoothstep(0.62, 0.78, splat.r);
    float wGrass = smoothstep(0.62, 0.86, tag) * smoothstep(0.30, 0.65, splat.r);
    float wSum = max(wStone + wDirt + wTree + wGrass, 1e-4);
    wStone /= wSum; wDirt /= wSum; wTree /= wSum; wGrass /= wSum;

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

    // Distance-filtered procedural multi-scale texture (eliminates plastic smooth hills at every range!).
    float2 pFine = i.WorldPos.xz * 1.6;
    float fineFade = 1.0 - smoothstep(0.35, 1.75, length(fwidth(pFine)));
    float nFine = valueNoise2D(pFine);

    float2 pMed = i.WorldPos.xz * 0.22;
    float medFade = 1.0 - smoothstep(0.4, 2.0, length(fwidth(pMed)));
    float nMed = valueNoise2D(pMed);

    float nMacro = valueNoise2D(i.WorldPos.xz * 0.035);
    float nUltra = valueNoise2D(i.WorldPos.xz * 0.008);

    float detailMod = lerp(1.0, 0.80 + 0.40 * nFine, fineFade * 0.75)
                    * lerp(1.0, 0.84 + 0.32 * nMed, medFade * 0.85)
                    * (0.86 + 0.28 * nMacro);

    float season = DrawInfo.Season;
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float snowW = seasonSnowWeight(season);
    float frostW = seasonFrostWeight(season);

    // 1. Grass: close earthy thatch (under blades) smoothly transitioning to shaded meadow color past 100 m.
    float farMeadowT = smoothstep(75.0, 260.0, dist);
    float3 nearThatch = float3(0.070, 0.115, 0.028) * seasonMeadowProxyTint(season);
    float3 meadowGreen = lerp(float3(0.070, 0.116, 0.025), float3(0.104, 0.128, 0.032), lush) * seasonMeadowProxyTint(season);
    float3 strawTone = float3(0.155, 0.126, 0.048);
    float3 farMeadow = lerp(meadowGreen, strawTone, saturate(0.16 + max(0.0, lush - 0.48) * 0.14 + autumnW * 0.25 + snowW * 0.55))
                     * (0.60 + 0.14 * heightFactor);
    float3 grassCol = lerp(nearThatch, farMeadow, farMeadowT);

    // 2. Dirt: warm damp rural soil with pebble/clay variation.
    float3 dirtCol = lerp(float3(0.115, 0.072, 0.040), float3(0.155, 0.102, 0.056), nMed);

    if (geology)
    {
        dirtCol *= lerp(1.12, 0.64, vista.b);
        grassCol *= lerp(float3(1.07, 0.98, 0.84), float3(0.87, 1.06, 0.90), vista.b);
    }

    // 3. Stone / alpine rock: horizontal strata + lichen tint + subtle sunlit scree on high peaks (>175 m).
    float2 strataP = float2(height * 0.35 + nMacro * 3.0, i.WorldPos.x * 0.04 + i.WorldPos.z * 0.04);
    float strataNoise = valueNoise2D(strataP);
    float strata = 0.84 + 0.32 * strataNoise;
    float strataFilter = geology ? frequencyFade(max(length(ddx(strataP)), length(ddy(strataP)))) : 1.0;
    float3 rockBase = lerp(float3(0.145, 0.140, 0.128), float3(0.225, 0.215, 0.195), nMacro)
                    * (geology ? lerp(1.0, strata, strataFilter) : strata);
    // Slight alpine dust/mineral lightness on gentler upper ridges above 185 m.
    float alpineScree = smoothstep(180.0, 245.0, height) * smoothstep(0.74, 0.92, N.y);
    float3 stoneCol = lerp(rockBase, float3(0.32, 0.31, 0.29), alpineScree * 0.45);

    // 4. Forest floor -> distant mottled tree canopy color past 350 m (fuses with distant tree impostors!).
    float farCanopyT = smoothstep(260.0, 650.0, dist);
    float3 forestFloor = float3(0.034, 0.046, 0.017);
    float crownMottle = 0.72 + 0.56 * valueNoise2D(i.WorldPos.xz * 0.065);
    float canopyVar = (nMacro - 0.5) * 1.6;
    float3 spruceCanopy = seasonFoliageColor(float3(0.028, 0.052, 0.022), 2u, season, 0.0);
    if (frostW > 0.001)
        spruceCanopy = lerp(spruceCanopy, SnowAlbedo * 0.72, frostW * (0.28 + 0.26 * nMed));
    float3 oakCanopy = seasonFoliageColor(float3(0.046, 0.078, 0.026), 0u, season, canopyVar);
    float3 birchCanopy = seasonFoliageColor(float3(0.068, 0.112, 0.028), 1u, seasonEffective(season, -0.18, canopyVar), canopyVar);
    float3 decidCanopy = lerp(oakCanopy, birchCanopy, smoothstep(0.35, 0.65, nMed));
    if (snowW > 0.001)
    {
        // Bare winter deciduous hills read as dark grey-brown timber over snowy ground.
        float3 bareDecid = lerp(float3(0.088, 0.078, 0.068), SnowAlbedo * 0.68, 0.42);
        decidCanopy = lerp(decidCanopy, bareDecid, snowW * 0.92);
    }
    float coniferMix = smoothstep(30.0, 105.0, height);
    float3 farCanopy = lerp(decidCanopy, spruceCanopy, coniferMix) * crownMottle;
    if (forestEdges)
    {
        float litter = lerp(0.76, 1.14, nFine * fineFade + nMed * (1.0 - fineFade));
        forestFloor = lerp(float3(0.057, 0.043, 0.023), float3(0.040, 0.031, 0.014), vista.a) * litter;
    }
    if (autumnW > 0.001)
    {
        // Golden/russet fallen deciduous leaf litter under stands in autumn.
        float3 fallenLeaves = lerp(float3(0.185, 0.095, 0.024), float3(0.240, 0.155, 0.032), nFine * fineFade + nMed * (1.0 - fineFade));
        forestFloor = lerp(forestFloor, fallenLeaves, autumnW * (1.0 - coniferMix * 0.75) * 0.72);
    }
    float3 treeCol = lerp(forestFloor, farCanopy, farCanopyT);

    float3 baseColor = (grassCol * wGrass + dirtCol * wDirt + stoneCol * wStone + treeCol * wTree) * detailMod;
    // Subtle regional warmth/coolness variation across multi-km vistas.
    baseColor *= lerp(0.90, 1.12, nUltra);

    // Steep rocky slopes show exposed stone regardless of bilinear splat bleed.
    float cliffMask = geology ? 0.0 : smoothstep(0.84, 0.72, N.y);
    baseColor = lerp(baseColor, stoneCol * detailMod, cliffMask * 0.85);

    Surface s;
    s.BaseColor = baseColor;
    s.Alpha = 1.0;
    s.Normal = N;
    s.Metallic = 0.0;
    s.Roughness = lerp(0.95, 0.88, wStone * 0.5 + cliffMask * 0.5);
    s.Emissive = 0.0;

    float ao = 1.0;
    float footprint = max(length(ddx(i.WorldPos.xz)), length(ddy(i.WorldPos.xz)));
    if (geology)
    {
        // Strata bump runs along the tangent component of world up on exposed slopes.
        float3 uphill = float3(0.0, 1.0, 0.0) - N * N.y;
        float stratified = (valueNoise2D(strataP + float2(0.18, 0.0)) - strataNoise) * strataFilter;
        float2 grainP = i.WorldPos.xz * 0.68;
        float grain = surfacePerlin(grainP);
        float2 grainSlope = float2(surfacePerlin(grainP + float2(0.19, 0.0)),
                                  surfacePerlin(grainP + float2(0.0, 0.19))) - grain;
        float grainFade = frequencyFade(footprint * 0.68);
        s.Normal = normalize(s.Normal - uphill * (0.32 * stratified * wStone)
                             - float3(grainSlope.x, 0.0, grainSlope.y) * (0.20 * grainFade * wDirt));
        s.Roughness = clamp(s.Roughness + (strata - 1.0) * strataFilter * wStone * 0.33
                           + ((grain - 0.5) * grainFade * 0.26 - vista.b * 0.15) * wDirt, 0.65, 0.98);
    }

    float materialWeight = (1.0 - wStone) * (1.0 - cliffMask * 0.85) * (1.0 - smoothstep(16.0, 46.0, dist));
    if (materialWeight > 0.0)
    {
        float understory = saturate((wGrass + wTree) / max(1.0 - wStone, 1e-4));
        ProceduralSurface ground = evaluateGroundSurface(i.WorldPos.xz, footprint, N, toCamera / max(dist, 1e-4),
            dist, GroundMaterial, DrawInfo.Seed, understory);
        float3 nearColor = ground.Lighting.BaseColor * lerp(1.0, 0.68, wTree);
        nearColor = lerp(nearColor, nearColor * seasonMeadowProxyTint(season), wGrass * 0.75);
        if (geology) nearColor *= lerp(1.0, lerp(1.08, 0.72, vista.b), wDirt);
        if (forestEdges) nearColor = lerp(nearColor, forestFloor, wTree);
        s.BaseColor = lerp(s.BaseColor, nearColor, materialWeight);
        s.Normal = normalize(lerp(s.Normal, ground.Lighting.Normal, materialWeight));
        s.Roughness = lerp(s.Roughness, ground.Lighting.Roughness, materialWeight);
        ao = lerp(1.0, ground.AmbientOcclusion, materialWeight);
    }

    float meadowMatch = 0.0;
    float meadowWeight = 0.0;
    float uncovered = 1.0 - meadowGrassCoverage(dist, DrawInfo.GrassHandoff, DrawInfo.Features);
    meadowWeight = wGrass * (1.0 - cliffMask * 0.85) * uncovered;
    if ((DrawInfo.Features & MeadowColorMatch) != 0u)
    {
        meadowMatch = meadowWeight;
        s.BaseColor = max(0.0, s.BaseColor
            + meadowMatch * (integratedMeadowColor(lush, SurfaceTagGrass, season)
                            - grassCol * detailMod * lerp(0.90, 1.12, nUltra)));
        s.Roughness = lerp(s.Roughness, 0.83, meadowMatch);
        ao = lerp(ao, 0.96, meadowMatch);
    }

    float canopyShelter = forestEdges ? vista.a : wTree;
    float snowNoise = 0.65 * nMacro + 0.35 * nMed;
    float snowCover = seasonGroundSnowCover(season, height, N.y, canopyShelter, snowNoise);
    // Distant conifer slopes keep partial dark canopy contrast poking through winter snow.
    snowCover *= 1.0 - farCanopyT * wTree * coniferMix * 0.58;

    if ((DrawInfo.Features & MeadowDetail) != 0u)
    {
        MeadowDetailSample detail = sampleMeadowDetail(i.WorldPos.xz, footprint);
        float detailW = meadowWeight * (1.0 - snowCover * 0.85);
        s.BaseColor *= lerp(float3(1.0), detail.Tint, detailW);
        s.Normal = normalize(s.Normal + detail.NormalOffset * detailW);
    }

    if (snowCover > 0.001)
    {
        float3 snowCol = SnowAlbedo * lerp(0.93, 1.06, nFine * fineFade + nMed * (1.0 - fineFade));
        s.BaseColor = lerp(s.BaseColor, snowCol, snowCover);
        s.Roughness = lerp(s.Roughness, 0.65, snowCover);
        ao = lerp(ao, 1.0, snowCover * 0.35);
    }

    {
        float rtGiWeight = ((Frame.RtGiFlags & 1u) != 0u) ? (1.0 - smoothstep(95.0, 125.0, dist)) : 0.0;
        float coverage = canopyShelter * (1.0 - snowW * (1.0 - coniferMix) * 0.55);
        ao *= lerp(understorySkyVisibility(coverage), 1.0, max(rtGiWeight, 0.55 * smoothstep(450.0, 1700.0, dist)));
    }
    ao *= terrainSkyVisibility(HeightAtlas, i.WorldPos, N, DrawInfo.Seed);
    float distantSun = distantGroundSun(HeightAtlas, VistaAtlas, i.WorldPos, DrawInfo.Seed, DrawInfo.Features);
    float3 v = normalize(toCamera);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    float sunVisibility = 1.0 - 0.07 * meadowMatch * (1.0 - snowCover);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    applyDistantMeadow(s, direct, sunVisibility, i.WorldPos.xz, N, v, sunL, footprint,
        meadowWeight * (1.0 - snowCover), geology ? vista.b : lush, vista.a, Wind, WindTex0, WindTex1);
    float3 lit = ShadeWithDirectLighting(s, i.WorldPos, i.Pos, v, sunL, direct, ao, 1.0, sunVisibility, distantSun);
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
