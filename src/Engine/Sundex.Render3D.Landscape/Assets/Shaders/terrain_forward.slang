// Nested GPU clipmap terrain — Opaque Forward pass.
// Exact vertex parity with terrain_depth.slang + multi-scale procedural surface shading from
// 0 m earthy thatch/dirt/stratified cliffs out to 14+ km wooded ridges and alpine peaks.
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import world_terrain;
import level_data;
import surface_noise;
import surface_materials;
import ground_maps;
import meadow_surface;
import distant_lighting;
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
    public float4 LevelBounds; // minX, minZ, maxX, maxZ
    public float4 BrushParams; // xy = center XZ, z = radius (<= 0 disabled), w = flags
    public float4 BrushParams2; // x = innerHardnessRadius, y = contourIntervalMeters, z = maxTerrainHeight, w = brushColorMode
    public float4 RampLine;     // xy = start XZ, zw = end XZ
    public uint LevelFlags;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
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
[[vk::binding(21, 0)]] StructuredBuffer<uint> LevelData;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;
[[vk::binding(23, 0)]] Sampler2DArray MaterialAtlas;

static const float BareGroundEdge = 9.0; // how sharply bare ground's relief cuts into what lies next to it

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
        float2 rawXZ = tileOrigin + float2(float(lx), float(lz)) * step;
        int ix = int(round(tileOrigin.x / step)) + int(lx);
        int iz = int(round(tileOrigin.y / step)) + int(lz);

        float2 worldXZ = (DrawInfo.LevelFlags & LevelFlagVoidOutside) != 0u
            ? clamp(rawXZ, DrawInfo.LevelBounds.xy, DrawInfo.LevelBounds.zw)
            : rawXZ;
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

float2 hash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

// Stochastic hex-tiling texture lookup using analytic screen-space derivatives (zero mip seams at cell borders).
float4 sampleHexTiled(uint texIdx, float2 uv, float2 dx, float2 dy)
{
    float2 skewed = float2(uv.x - uv.y * 0.57735027, uv.y * 1.15470054);
    float2 cell = floor(skewed);
    float2 f = frac(skewed);
    float2 v1, v2, v3;
    float w1, w2, w3;
    if (f.x + f.y < 1.0)
    {
        v1 = cell;
        v2 = cell + float2(1.0, 0.0);
        v3 = cell + float2(0.0, 1.0);
        w1 = 1.0 - f.x - f.y;
        w2 = f.x;
        w3 = f.y;
    }
    else
    {
        v1 = cell + float2(1.0, 1.0);
        v2 = cell + float2(1.0, 0.0);
        v3 = cell + float2(0.0, 1.0);
        w1 = f.x + f.y - 1.0;
        w2 = 1.0 - f.y;
        w3 = 1.0 - f.x;
    }
    float3 w = pow(max(float3(w1, w2, w3), 1e-4), 4.0);
    w /= (w.x + w.y + w.z);
    float2 o1 = hash22(v1);
    float2 o2 = hash22(v2);
    float2 o3 = hash22(v3);
    let tex = sxTextures[NonUniformResourceIndex(texIdx - 1u)];
    let samp = sxSamplers[RepeatSampler];
    return tex.SampleGrad(samp, uv + o1, dx, dy) * w.x
         + tex.SampleGrad(samp, uv + o2, dx, dy) * w.y
         + tex.SampleGrad(samp, uv + o3, dx, dy) * w.z;
}

float4 sampleTriplanarHex(uint texIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N, float invTile)
{
    float3 an = abs(N);
    if (an.y > 0.92)
        return sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile);

    float3 w = pow(an, 4.0);
    w /= max(w.x + w.y + w.z, 1e-4);
    float4 c = float4(0.0);
    if (w.x > 0.01) c += sampleHexTiled(texIdx, worldPos.zy * invTile, dpdx.zy * invTile, dpdy.zy * invTile) * w.x;
    if (w.y > 0.01) c += sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile) * w.y;
    if (w.z > 0.01) c += sampleHexTiled(texIdx, worldPos.xy * invTile, dpdx.xy * invTile, dpdy.xy * invTile) * w.z;
    return c;
}

float3 sampleTriplanarNormal(uint texIdx, float3 worldPos, float3 dpdx, float3 dpdy, float3 N, float invTile, float strength)
{
    float3 an = abs(N);
    float3 w = pow(an, 4.0);
    w /= max(w.x + w.y + w.z, 1e-4);
    float3 blended = float3(0.0);
    if (w.y > 0.01)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.xz * invTile, dpdx.xz * invTile, dpdy.xz * invTile).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        blended += float3(t.x, nz * sign(N.y), t.y) * w.y;
    }
    if (w.x > 0.01)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.zy * invTile, dpdx.zy * invTile, dpdy.zy * invTile).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        blended += float3(nz * sign(N.x), t.y, t.x) * w.x;
    }
    if (w.z > 0.01)
    {
        float2 t = (sampleHexTiled(texIdx, worldPos.xy * invTile, dpdx.xy * invTile, dpdy.xy * invTile).xy * 2.0 - 1.0) * strength;
        float nz = sqrt(saturate(1.0 - dot(t, t)));
        blended += float3(t.x, t.y, nz * sign(N.z)) * w.z;
    }
    return normalize(lerp(N, normalize(blended), saturate(strength)));
}

// Moss and litter lie in the soil's hollows first, and its lumps and stones stick out.
float coverOver(float cover, BareGround soil)
{
    return smoothstep(0.32, 0.68, cover + 1.6 * (0.5 - soil.Height) * saturate(4.0 * cover * (1.0 - cover) + 0.35));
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

void addMaterialWeight(inout uint ids[3], inout float weights[3], uint id, float w)
{
    if (w <= 0.0005) return;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        if (ids[k] == id && weights[k] > 0.0)
        {
            weights[k] += w;
            return;
        }
    }
    int minIdx = 0;
    if (weights[1] < weights[minIdx]) minIdx = 1;
    if (weights[2] < weights[minIdx]) minIdx = 2;
    if (w > weights[minIdx])
    {
        ids[minIdx] = id;
        weights[minIdx] = w;
    }
}

void sampleMaterialAtlasLevel(
    float2 worldXZ,
    uint level,
    float levelWeight,
    inout uint ids[3],
    inout float weights[3],
    inout float totalPaint)
{
    float texelSize = float(1u << level);
    float2 g = worldXZ / texelSize;
    float2 f0 = floor(g);
    int2 i0 = int2(f0);
    float2 f = g - f0;

    float4 t00 = MaterialAtlas.Load(int4(uint2(i0) & 255u, level, 0));
    float4 t10 = MaterialAtlas.Load(int4(uint2(i0 + int2(1, 0)) & 255u, level, 0));
    float4 t01 = MaterialAtlas.Load(int4(uint2(i0 + int2(0, 1)) & 255u, level, 0));
    float4 t11 = MaterialAtlas.Load(int4(uint2(i0 + int2(1, 1)) & 255u, level, 0));
    if (max(max(t00.a, t10.a), max(t01.a, t11.a)) <= 0.0005) return;

    float4 taps[4] = { t00, t10, t01, t11 };
    float tapW[4] = {
        (1.0 - f.x) * (1.0 - f.y) * levelWeight,
        f.x * (1.0 - f.y) * levelWeight,
        (1.0 - f.x) * f.y * levelWeight,
        f.x * f.y * levelWeight
    };

    [unroll]
    for (int t = 0; t < 4; t++)
    {
        float cov = taps[t].a;
        if (cov <= 0.0005) continue;
        float w = tapW[t] * cov;
        totalPaint += w;
        uint matA = uint(round(taps[t].r * 255.0));
        uint matB = uint(round(taps[t].g * 255.0));
        float bF = taps[t].b;
        addMaterialWeight(ids, weights, matA, w * (1.0 - bF));
        addMaterialWeight(ids, weights, matB, w * bF);
    }
}

float3 shadeMaterialMacro(
    SurfaceMaterialGpu mat,
    float lush,
    float heightFactor,
    float nFine,
    float fineFade,
    float nMed,
    float nMacro,
    float strata,
    float strataFilter,
    float alpineScree,
    float farMeadowT,
    float farCanopyT,
    float3 farCanopy,
    float season,
    float autumnW,
    float snowW,
    float coniferMix,
    bool geology,
    bool forestEdges,
    float4 vista,
    out float roughness)
{
    roughness = mat.LowColorRoughness.w;
    if (mat.Variant == VariantMeadow)
    {
        float3 nearThatch = mat.SecondaryColorRoughnessHigh.rgb * seasonMeadowProxyTint(season);
        float3 meadowCol = lerp(mat.LowColorRoughness.rgb, mat.HighColorGrass.rgb, lush) * seasonMeadowProxyTint(season);
        float3 farMeadow = lerp(meadowCol, mat.AccentColorTrees.rgb,
            saturate(0.16 + max(0.0, lush - 0.48) * 0.14 + autumnW * 0.25 + snowW * 0.55)) * (0.60 + 0.14 * heightFactor);
        float3 col = lerp(nearThatch, farMeadow, farMeadowT);
        if (geology)
            col *= lerp(float3(1.07, 0.98, 0.84), float3(0.87, 1.06, 0.90), vista.b);
        return col;
    }
    if (mat.Variant == VariantRock)
    {
        float3 rockBase = lerp(mat.LowColorRoughness.rgb, mat.HighColorGrass.rgb, nMacro)
                        * (geology ? lerp(1.0, strata, strataFilter) : strata);
        roughness = clamp(mat.LowColorRoughness.w + (strata - 1.0) * strataFilter * 0.33, 0.65, 0.98);
        return lerp(rockBase, mat.AccentColorTrees.rgb, alpineScree * 0.45);
    }
    if (mat.Variant == VariantForestFloor)
    {
        float litter = lerp(0.76, 1.14, nFine * fineFade + nMed * (1.0 - fineFade));
        float3 floorCol = forestEdges
            ? lerp(mat.HighColorGrass.rgb, mat.LowColorRoughness.rgb, vista.a) * litter
            : mat.SecondaryColorRoughnessHigh.rgb * litter;
        if (autumnW > 0.001)
        {
            float3 fallen = lerp(mat.AccentColorTrees.rgb, mat.AccentColorTrees.rgb * 1.35, nFine * fineFade + nMed * (1.0 - fineFade));
            floorCol = lerp(floorCol, fallen, autumnW * (1.0 - coniferMix * 0.75) * 0.72);
        }
        return lerp(floorCol, farCanopy, farCanopyT * mat.AccentColorTrees.w);
    }
    // VariantSoil (and fallback)
    float3 soilCol = lerp(mat.LowColorRoughness.rgb, mat.HighColorGrass.rgb, nMed);
    if (geology)
        soilCol *= lerp(1.12, 0.64, vista.b);
    return soilCol;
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

    // Sample MaterialAtlas (4 nearest texels across level & level+1). When untouched, keep Forest's path unchanged.
    uint paintIds[3] = { 0u, 0u, 0u };
    float paintWeights[3] = { 0.0, 0.0, 0.0 };
    float totalPaint = 0.0;
    if (i.Morph > 0.01 && level < ClipmapLevels - 1u)
    {
        sampleMaterialAtlasLevel(i.WorldPos.xz, level, 1.0 - i.Morph, paintIds, paintWeights, totalPaint);
        sampleMaterialAtlasLevel(i.WorldPos.xz, level + 1u, i.Morph, paintIds, paintWeights, totalPaint);
    }
    else
    {
        sampleMaterialAtlasLevel(i.WorldPos.xz, level, 1.0, paintIds, paintWeights, totalPaint);
    }
    totalPaint = saturate(totalPaint);

    float3 dpdxW = ddx(i.WorldPos);
    float3 dpdyW = ddy(i.WorldPos);
    float footprint = max(length(dpdxW.xz), length(dpdyW.xz));
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);

    // Steep rocky slopes show exposed stone regardless of bilinear splat bleed.
    float cliffMask = geology ? 0.0 : smoothstep(0.84, 0.72, N.y);

    // Bare soil and rock, wherever there is any. Where they meet something else, their high points stay uncovered longest.
    float soilShare = wDirt * (1.0 - totalPaint);
    float rockShare = max(wStone, cliffMask) * (1.0 - totalPaint);
    for (int k = 0; k < 3; k++)
    {
        uint variant = SurfaceMaterials[paintIds[k]].Variant;
        if (variant == VariantSoil) soilShare += paintWeights[k];
        else if (variant == VariantRock) rockShare += paintWeights[k];
    }
    BareGround soil = FlatGround();
    BareGround rock = FlatGround();
    // Soil also shows between moss and litter close by.
    float nearFade = 1.0 - smoothstep(16.0, 46.0, dist);
    if (max(soilShare, nearFade) > 0.004)
        soil = SampleSoil(i.WorldPos, dpdxW, dpdyW, N, toCamera / max(dist, 1e-4), sunL, dist);
    if (rockShare > 0.004)
        rock = SampleRock(i.WorldPos, dpdxW, dpdyW, N, toCamera / max(dist, 1e-4), sunL, dist);
    float soilRise = exp2(BareGroundEdge * (soil.Height - 0.5));
    float rockRise = exp2(BareGroundEdge * (rock.Height - 0.5));
    wDirt *= soilRise;
    wStone *= rockRise;
    wSum = max(wStone + wDirt + wTree + wGrass, 1e-4);
    wStone /= wSum; wDirt /= wSum; wTree /= wSum; wGrass /= wSum;
    if (totalPaint > 0.0005)
    {
        float before = paintWeights[0] + paintWeights[1] + paintWeights[2];
        float after = 0.0;
        for (int k = 0; k < 3; k++)
        {
            uint variant = SurfaceMaterials[paintIds[k]].Variant;
            if (variant == VariantSoil) paintWeights[k] *= soilRise;
            else if (variant == VariantRock) paintWeights[k] *= rockRise;
            after += paintWeights[k];
        }
        totalPaint = saturate(after / max(after + max(before / max(totalPaint, 1e-4) - before, 0.0), 1e-4));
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
    float bareMod = (0.90 + 0.20 * nMed) * (0.86 + 0.28 * nMacro);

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

    dirtCol *= soil.Tint * bareMod;
    stoneCol *= rock.Tint * bareMod;
    float3 baseColor = (grassCol * wGrass + treeCol * wTree) * detailMod + dirtCol * wDirt + stoneCol * wStone;
    // Subtle regional warmth/coolness variation across multi-km vistas.
    baseColor *= lerp(0.90, 1.12, nUltra);

    baseColor = lerp(baseColor, stoneCol, cliffMask * 0.85);

    Surface s;
    s.BaseColor = baseColor;
    s.Alpha = 1.0;
    s.Normal = N;
    s.Metallic = 0.0;
    s.Roughness = lerp(0.95, 0.88, wStone * 0.5 + cliffMask * 0.5);
    s.Emissive = 0.0;

    float ao = 1.0;
    float paintSnowMul = 1.0;
    float paintRockW = 0.0;
    float paintSoilW = 0.0;
    float paintTexturedW = 0.0;
    float soilBetween = 0.0;
    float soilUnder = 0.0;
    float3 paintTexNormal = N;
    float paintTexAo = 1.0;
    float paintTexMetallic = 0.0;
    if (totalPaint > 0.0005)
    {
        float wTopSum = max(paintWeights[0] + paintWeights[1] + paintWeights[2], 1e-4);
        float3 paintCol = float3(0.0);
        float paintRough = 0.0;
        float snowAccum = 0.0;
        float3 texNormAccum = float3(0.0);
        float texAoAccum = 0.0;
        float texMetalAccum = 0.0;
        uint strongestCoveredId = 0u;
        float strongestCoveredW = 0.0;
        [unroll]
        for (int k = 0; k < 3; k++)
        {
            float wk = paintWeights[k] / wTopSum;
            if (wk <= 0.0005) continue;
            SurfaceMaterialGpu m = SurfaceMaterials[paintIds[k]];
            float mRough;
            float3 mCol;
            if (m.Variant == VariantTextured)
            {
                float invTile = 1.0 / max(m.TileMeters, 0.1);
                float3 tint = max(m.HighColorGrass.rgb, float3(0.01));
                mCol = m.AlbedoTexIdx != NoTexture
                    ? sampleTriplanarHex(m.AlbedoTexIdx, i.WorldPos, dpdxW, dpdyW, N, invTile).rgb * tint
                    : lerp(m.LowColorRoughness.rgb, m.HighColorGrass.rgb, nMed) * detailMod;
                mRough = m.LowColorRoughness.w;
                float mAo = 1.0;
                float mMetal = 0.0;
                if (m.OrmTexIdx != NoTexture)
                {
                    float4 orm = sampleTriplanarHex(m.OrmTexIdx, i.WorldPos, dpdxW, dpdyW, N, invTile);
                    mAo = orm.r;
                    mRough = clamp(mRough * orm.g, 0.05, 1.0);
                    mMetal = saturate(orm.b);
                }
                float3 mNorm = m.NormalTexIdx != NoTexture
                    ? sampleTriplanarNormal(m.NormalTexIdx, i.WorldPos, dpdxW, dpdyW, N, invTile, clamp(m.NormalIntensity * 12.0, 0.1, 2.0))
                    : N;
                paintTexturedW += wk;
                texNormAccum += mNorm * wk;
                texAoAccum += mAo * wk;
                texMetalAccum += mMetal * wk;
            }
            else
            {
                mCol = shadeMaterialMacro(m, lush, heightFactor, nFine, fineFade, nMed, nMacro,
                    strata, strataFilter, alpineScree, farMeadowT, farCanopyT, farCanopy,
                    season, autumnW, snowW, coniferMix, geology, forestEdges, vista, mRough);
                mCol *= lerp(0.90, 1.12, nUltra);
                if (m.Variant == VariantRock)
                {
                    mCol *= rock.Tint * bareMod;
                    paintRockW += wk;
                }
                else if (m.Variant == VariantSoil)
                {
                    mCol *= soil.Tint * bareMod;
                    paintSoilW += wk;
                }
                else
                {
                    mCol *= detailMod;
                    if (wk > strongestCoveredW)
                    {
                        strongestCoveredW = wk;
                        strongestCoveredId = paintIds[k];
                    }
                }
            }
            paintCol += mCol * wk;
            paintRough += mRough * wk;
            snowAccum += m.SnowResponse * wk;
        }
        paintSnowMul = snowAccum;

        if (geology)
        {
            float3 uphill = float3(0.0, 1.0, 0.0) - N * N.y;
            float stratified = (valueNoise2D(strataP + float2(0.18, 0.0)) - strataNoise) * strataFilter;
            float effStone = lerp(wStone, paintRockW, totalPaint);
            float effDirt = lerp(wDirt, paintSoilW, totalPaint);
            s.Normal = normalize(s.Normal - uphill * (0.32 * stratified * effStone));
            s.Roughness = clamp(lerp(s.Roughness, paintRough, totalPaint)
                               + (strata - 1.0) * strataFilter * effStone * 0.33
                               - vista.b * 0.15 * effDirt, 0.05, 0.98);
        }
        else
        {
            s.Roughness = lerp(s.Roughness, paintRough, totalPaint);
        }

        s.BaseColor = lerp(s.BaseColor, paintCol, totalPaint);

        if (paintTexturedW > 0.001)
        {
            float texBlend = totalPaint * paintTexturedW;
            paintTexNormal = normalize(texNormAccum / paintTexturedW);
            paintTexAo = texAoAccum / paintTexturedW;
            paintTexMetallic = texMetalAccum / paintTexturedW;
            s.Normal = normalize(lerp(s.Normal, paintTexNormal, texBlend));
            ao = lerp(ao, paintTexAo, texBlend);
            s.Metallic = lerp(s.Metallic, paintTexMetallic, texBlend);
        }

        // Near procedural ground detail for painted grass and forest floors.
        float nearPaintW = totalPaint * (1.0 - paintRockW - paintSoilW - paintTexturedW) * nearFade;
        if (nearPaintW > 0.01 && strongestCoveredW > 0.05)
        {
            SurfaceMaterialGpu dom = SurfaceMaterials[strongestCoveredId];
            float domUnder = saturate(dom.HighColorGrass.w + dom.AccentColorTrees.w);
            ProceduralSurface pGround = evaluateGroundSurfaceRecord(i.WorldPos.xz, footprint, N,
                toCamera / max(dist, 1e-4), dist, dom, DrawInfo.Seed, domUnder);
            float3 pNear = pGround.Lighting.BaseColor;
            if (dom.Variant == VariantMeadow)
                pNear = lerp(pNear, pNear * seasonMeadowProxyTint(season), 0.75);
            pGround.Cover = coverOver(pGround.Cover, soil);
            float pBare = nearPaintW * (1.0 - pGround.Cover);
            soilBetween += pBare;
            s.BaseColor = lerp(s.BaseColor, dirtCol, pBare);
            nearPaintW *= pGround.Cover;
            soilUnder += nearPaintW;
            pNear *= lerp(1.0, soil.Tint.g, 0.6);
            s.BaseColor = lerp(s.BaseColor, pNear, nearPaintW * 0.75);
            s.Normal = normalize(lerp(s.Normal, pGround.Lighting.Normal, nearPaintW));
            s.Roughness = lerp(s.Roughness, pGround.Lighting.Roughness, nearPaintW);
            ao = lerp(ao, pGround.AmbientOcclusion, nearPaintW);
        }
    }
    else if (geology)
    {
        // Strata bump runs along the tangent component of world up on exposed slopes.
        float3 uphill = float3(0.0, 1.0, 0.0) - N * N.y;
        float stratified = (valueNoise2D(strataP + float2(0.18, 0.0)) - strataNoise) * strataFilter;
        s.Normal = normalize(s.Normal - uphill * (0.32 * stratified * wStone));
        s.Roughness = clamp(s.Roughness + (strata - 1.0) * strataFilter * wStone * 0.33
                           - vista.b * 0.15 * wDirt, 0.65, 0.98);
    }

    float baseDetailMask = 1.0 - totalPaint;
    float materialWeight = baseDetailMask * (wGrass + wTree) * (1.0 - cliffMask * 0.85) * nearFade;
    if (materialWeight > 0.0)
    {
        ProceduralSurface ground = evaluateGroundSurface(i.WorldPos.xz, footprint, N, toCamera / max(dist, 1e-4),
            dist, GroundMaterial, DrawInfo.Seed, 1.0);
        float3 nearColor = ground.Lighting.BaseColor * lerp(1.0, 0.68, wTree);
        nearColor = lerp(nearColor, nearColor * seasonMeadowProxyTint(season), wGrass * 0.75);
        if (forestEdges) nearColor = lerp(nearColor, forestFloor, wTree);
        ground.Cover = coverOver(ground.Cover, soil);
        float bare = materialWeight * (1.0 - ground.Cover) * (forestEdges ? 1.0 - wTree : 1.0);
        soilBetween += bare;
        s.BaseColor = lerp(s.BaseColor, dirtCol, bare);
        materialWeight *= ground.Cover;
        soilUnder += materialWeight;
        nearColor *= lerp(1.0, soil.Tint.g, 0.6);
        s.BaseColor = lerp(s.BaseColor, nearColor, materialWeight);
        s.Normal = normalize(lerp(s.Normal, ground.Lighting.Normal, materialWeight));
        s.Roughness = lerp(s.Roughness, ground.Lighting.Roughness, materialWeight);
        ao = lerp(ao, ground.AmbientOcclusion, materialWeight);
    }

    // Mud and gravel along the water, and silt over the bed further down.
    float shoreWaterY;
    float fromWater;
    float aboveWater = 1e3;
    if (levelSampleWaterNear(LevelData, i.WorldPos.xz, 3.0, shoreWaterY, fromWater))
    {
        aboveWater = i.WorldPos.y - shoreWaterY;
        // Lower ground just outside of the water is behind whatever holds the water in.
        if (aboveWater < 0.0 && fromWater > 0.0) aboveWater = 1e3;
        aboveWater += 0.8 * smoothstep(0.8, 3.0, fromWater + 1.2 * (nMed - 0.5));
    }
    float shoreW = 0.0;
    if (aboveWater < 1.0)
    {
        shoreW = 1.0 - smoothstep(0.12, 0.55, aboveWater + 0.55 * (nMed - 0.5) + 0.25 * (nFine - 0.5) - 0.22 * (soil.Height - 0.5));
        shoreW *= (1.0 - totalPaint * saturate(paintRockW + paintSoilW + paintTexturedW))
                * (1.0 - lerp(wStone, 1.0, cliffMask * 0.85) * (1.0 - totalPaint));
        float3 shoreCol = lerp(float3(0.092, 0.074, 0.050), float3(0.190, 0.165, 0.122), smoothstep(0.3, 0.7, nMacro));
        shoreCol = lerp(shoreCol, float3(0.135, 0.087, 0.048), totalPaint);
        float silt = smoothstep(0.1, 1.6, -aboveWater + 0.6 * (nMed - 0.5));
        shoreCol = lerp(shoreCol, float3(0.070, 0.066, 0.038), 0.8 * silt);
        s.BaseColor = lerp(s.BaseColor, shoreCol * soil.Tint * bareMod, shoreW);
        s.Normal = normalize(lerp(s.Normal, N, shoreW));
        s.Roughness = lerp(s.Roughness, 0.92, shoreW);
        ao = lerp(ao, 1.0, shoreW);
    }

    float bareSoil = saturate(lerp(wDirt * (1.0 - cliffMask * 0.85), paintSoilW, totalPaint) + soilBetween + shoreW);
    float soilRelief = saturate(bareSoil + 0.6 * soilUnder); // thin moss follows the soil below it
    float bareRock = lerp(lerp(wStone, 1.0, cliffMask * 0.85), paintRockW, totalPaint);
    ao *= lerp(1.0, soil.Occlusion, soilRelief) * lerp(1.0, rock.Occlusion, bareRock);
    s.Roughness = clamp(s.Roughness + soil.Roughness * bareSoil + rock.Roughness * bareRock, 0.05, 1.0);

    float meadowMatch = 0.0;
    float meadowWeight = 0.0;
    float uncovered = 1.0 - meadowGrassCoverage(dist, DrawInfo.GrassHandoff, DrawInfo.Features);
    meadowWeight = wGrass * (1.0 - cliffMask * 0.85) * uncovered;
    if ((DrawInfo.Features & MeadowColorMatch) != 0u && totalPaint < 0.999)
    {
        meadowMatch = meadowWeight * (1.0 - totalPaint);
        s.BaseColor = max(0.0, s.BaseColor
            + meadowMatch * (integratedMeadowColor(lush, SurfaceTagGrass, season)
                            - grassCol * detailMod * lerp(0.90, 1.12, nUltra)));
        s.Roughness = lerp(s.Roughness, 0.83, meadowMatch);
        ao = lerp(ao, 0.96, meadowMatch);
    }

    // Wet ground is darker and shines where water fills the gaps between its grains.
    if (aboveWater < 0.6)
    {
        float wetness = 1.0 - smoothstep(-0.02, 0.30, aboveWater + 0.16 * (nMed - 0.5) + 0.12 * (soil.Height - 0.5));
        s.BaseColor *= lerp(1.0, 0.50, wetness);
        s.Roughness = lerp(s.Roughness, lerp(0.22, 0.45, soil.Height), wetness * 0.9 * smoothstep(-0.10, 0.0, aboveWater));
    }

    float canopyShelter = forestEdges ? vista.a : wTree;
    float snowNoise = 0.65 * nMacro + 0.35 * nMed;
    float snowCover = seasonGroundSnowCover(season, height, N.y, canopyShelter, snowNoise)
                    * lerp(1.0, paintSnowMul, totalPaint);
    snowCover *= smoothstep(-0.02, 0.10, aboveWater + 0.08 * (nMed - 0.5)); // it melts in the water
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

    // Snow fills in the relief below it.
    float bareRelief = 1.0 - 0.75 * snowCover;
    s.Normal = normalize(s.Normal + (soil.Normal * soilRelief + rock.Normal * bareRock) * bareRelief);

    {
        float rtGiWeight = ((Frame.RtGiFlags & 1u) != 0u) ? (1.0 - smoothstep(95.0, 125.0, dist)) : 0.0;
        float coverage = canopyShelter * (1.0 - snowW * (1.0 - coniferMix) * 0.55);
        ao *= lerp(understorySkyVisibility(coverage), 1.0, max(rtGiWeight, 0.55 * smoothstep(450.0, 1700.0, dist)));
    }
    ao *= terrainSkyVisibility(HeightAtlas, i.WorldPos, N, DrawInfo.Seed, DrawInfo.LevelFlags, DrawInfo.LevelBounds);
    float distantSun = distantGroundSun(HeightAtlas, VistaAtlas, i.WorldPos, DrawInfo.Seed, DrawInfo.Features,
        DrawInfo.LevelFlags, DrawInfo.LevelBounds, DrawInfo.BrushParams2.z);
    float3 v = normalize(toCamera);
    float sunVisibility = (1.0 - 0.07 * meadowMatch * (1.0 - snowCover))
        * lerp(1.0, lerp(1.0, soil.SunVisible, soilRelief) * lerp(1.0, rock.SunVisible, bareRock), bareRelief);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    applyDistantMeadow(s, direct, sunVisibility, i.WorldPos.xz, N, v, sunL, footprint,
        meadowWeight * (1.0 - snowCover), geology ? vista.b : lush, vista.a, Wind, WindTex0, WindTex1);
    ApplyClusteredDecals(s, i.WorldPos, i.Pos, dpdxW, dpdyW);
    float3 lit = ShadeWithDirectLighting(s, i.WorldPos, i.Pos, v, sunL, direct, ao, 1.0, sunVisibility, distantSun);

    // Optional topographic contour elevation lines (BrushParams2.y = interval in metres).
    if (DrawInfo.BrushParams2.y > 0.05)
    {
        float interval = DrawInfo.BrushParams2.y;
        float hScaled = height / interval;
        float fMinor = abs(frac(hScaled + 0.5) - 0.5) / max(fwidth(hScaled), 1e-4);
        float minorLine = 1.0 - smoothstep(0.6, 1.6, fMinor);
        float hMajor = height / (interval * 5.0);
        float fMajor = abs(frac(hMajor + 0.5) - 0.5) / max(fwidth(hMajor), 1e-4);
        float majorLine = 1.0 - smoothstep(0.8, 2.0, fMajor);
        float fadeDist = 1.0 - smoothstep(180.0, 520.0, dist);
        lit = lerp(lit, float3(0.08, 0.12, 0.18), minorLine * 0.35 * fadeDist);
        lit = lerp(lit, float3(0.95, 0.85, 0.45), majorLine * 0.60 * fadeDist);
    }

    // Dual-ring brush cursor (outer radius + inner hardness ring) and ramp A->B corridor preview.
    if (DrawInfo.BrushParams.z > 0.0)
    {
        float brushDist = length(i.WorldPos.xz - DrawInfo.BrushParams.xy);
        float ringWidth = max(0.12, DrawInfo.BrushParams.z * 0.035);
        float ring = 1.0 - smoothstep(ringWidth * 0.35, ringWidth, abs(brushDist - DrawInfo.BrushParams.z));
        float colorMode = DrawInfo.BrushParams2.w;
        float3 ringCol = colorMode > 2.5 ? float3(0.30, 0.85, 0.98)
                       : colorMode > 1.5 ? float3(0.96, 0.36, 0.34)
                       : (colorMode > 0.5 || DrawInfo.BrushParams.w > 0.5) ? float3(0.35, 0.92, 0.55)
                       : float3(0.95, 0.80, 0.25);
        lit = lerp(lit, ringCol, ring * 0.85);

        float innerR = DrawInfo.BrushParams2.x;
        if (innerR > 0.05 && innerR < DrawInfo.BrushParams.z - 0.05)
        {
            float innerW = max(0.08, ringWidth * 0.65);
            float innerRing = 1.0 - smoothstep(innerW * 0.35, innerW, abs(brushDist - innerR));
            lit = lerp(lit, ringCol, innerRing * 0.45);
        }
    }

    // Ramp A -> B preview corridor when bit 2 (flag >= 4) of BrushParams.w is set.
    uint brushFlags = uint(round(DrawInfo.BrushParams.w));
    if ((brushFlags & 4u) != 0u)
    {
        float2 a = DrawInfo.RampLine.xy;
        float2 b = DrawInfo.RampLine.zw;
        float2 ab = b - a;
        float lenSq = dot(ab, ab);
        if (lenSq > 0.01)
        {
            float t = saturate(dot(i.WorldPos.xz - a, ab) / lenSq);
            float2 closest = a + ab * t;
            float d = length(i.WorldPos.xz - closest);
            float halfW = max(0.5, DrawInfo.BrushParams.z);
            float centerLine = 1.0 - smoothstep(0.08, 0.22, d);
            float edgeLine = 1.0 - smoothstep(0.10, 0.28, abs(d - halfW));
            float insideFill = (1.0 - smoothstep(halfW - 0.1, halfW + 0.1, d)) * 0.14;
            float3 rampCol = float3(0.35, 0.85, 1.0);
            lit = lerp(lit, rampCol, max(insideFill, max(centerLine * 0.85, edgeLine * 0.70)));
        }
    }
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
