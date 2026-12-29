// Nested GPU clipmap terrain — Opaque Forward pass.
// Exact vertex parity with terrain_depth.slang + multi-scale procedural surface shading from
// 0 m earthy thatch/dirt/stratified cliffs out to 14+ km wooded ridges and alpine peaks.
// With VIS, terrain_vis_shade takes the place of the entry points and shades the same in compute (shadeGround).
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
import terrain_paint;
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
    public float SnowLine;
    public ReliefView Relief;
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
#ifdef BAKE
[[vk::binding(30, 0)]] RWStructuredBuffer<BakedGroundVertex> Baked;
#elif !defined(VIS)
[[vk::binding(30, 0)]] StructuredBuffer<BakedGroundVertex> Baked;
#endif

static const float BareGroundEdge = 9.0; // how sharply bare ground's relief cuts into what lies next to it

// What the ground at a vertex adds to the pixels around it with SimpleShading; 0 without.
struct SimpleGroundColors
{
    float3 Soft : TEXCOORD6; // grass, litter and what else has no texture
    float3 Dirt : TEXCOORD7; // times the soil's texture
    float3 Stone : TEXCOORD8; // times the rock's texture
    float Snow : TEXCOORD9;
    float Occlusion : TEXCOORD10;
    float Textured : TEXCOORD11; // how much is covered by paint that has a texture
};

struct TerrainForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float4 CurrClip : TEXCOORD2;
    float4 PrevClip : TEXCOORD3;
    nointerpolation uint Level : TEXCOORD4;
    float Morph : TEXCOORD5;
    SimpleGroundColors Colors;
};

static const uint TileCells = 8u;
static const uint TileVertsSide = 9u;

// Moss and litter lie in the soil's hollows first, and its lumps and stones stick out.
float coverOver(float cover, BareGround soil)
{
    return smoothstep(0.32, 0.68, cover + 1.6 * (0.5 - soil.Height) * saturate(4.0 * cover * (1.0 - cover) + 0.35));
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

// How much of the ground each kind covers, 1 in total.
struct GroundShares
{
    float Stone, Dirt, Tree, Grass;
    float Lush;
};

GroundShares groundShares(float4 splat, float4 vista)
{
    bool geology = (DrawInfo.Features & GeologicalMaterials) != 0u;
    bool forestEdges = (DrawInfo.Features & ForestEdges) != 0u;
    float tag = splat.a;        // 0.00 Stone, 0.25 Dirt, 0.55 Tree, 1.00 Grass
    float lush = splat.b;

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

    GroundShares shares;
    shares.Stone = wStone;
    shares.Dirt = wDirt;
    shares.Tree = wTree;
    shares.Grass = wGrass;
    shares.Lush = lush;
    return shares;
}

// The ground's colours for SimpleShading. Its cells are as large as those of the maps they come from, so a vertex holds enough.
SimpleGroundColors simpleColors(float3 position, float3 N, uint level)
{
    float4 splat = sampleClipmapSplat(SplatAtlas, position.xz, level);
    float4 vista = (DrawInfo.Features & VistaPlacement) != 0u ? sampleVistaSurface(VistaAtlas, position.xz, level) : float4(0.0);
    bool geology = (DrawInfo.Features & GeologicalMaterials) != 0u;
    bool forestEdges = (DrawInfo.Features & ForestEdges) != 0u;
    GroundShares shares = groundShares(splat, vista);
    float dist = length(Frame.CameraPosNear.xyz - position);
    float season = DrawInfo.Season;
    float autumnW = seasonAutumnWeight(season);
    float snowW = seasonSnowWeight(season);
    float nMed = valueNoise2D(position.xz * 0.22);
    float nMacro = valueNoise2D(position.xz * 0.035);
    float detailMod = (0.80 + 0.40 * nMed) * (0.86 + 0.28 * nMacro);
    float farMeadowT = smoothstep(75.0, 260.0, dist);
    float farCanopyT = smoothstep(260.0, 650.0, dist);
    float coniferMix = smoothstep(30.0, 105.0, position.y);

    float3 grassCol = lerp(float3(0.070, 0.115, 0.028),
        lerp(lerp(float3(0.070, 0.116, 0.025), float3(0.104, 0.128, 0.032), shares.Lush), float3(0.155, 0.126, 0.048),
            saturate(0.16 + max(0.0, shares.Lush - 0.48) * 0.14 + autumnW * 0.25 + snowW * 0.55)) * (0.60 + 0.14 * splat.g),
        farMeadowT) * seasonMeadowProxyTint(season);
    float3 dirtCol = lerp(float3(0.115, 0.072, 0.040), float3(0.155, 0.102, 0.056), nMed);
    if (geology)
    {
        dirtCol *= lerp(1.12, 0.64, vista.b);
        grassCol *= lerp(float3(1.07, 0.98, 0.84), float3(0.87, 1.06, 0.90), vista.b);
    }
    float3 stoneCol = lerp(float3(0.145, 0.140, 0.128), float3(0.225, 0.215, 0.195), nMacro);
    float3 farCanopy = lerp(seasonFoliageColor(float3(0.046, 0.078, 0.026), 0u, season, (nMacro - 0.5) * 1.6),
        seasonFoliageColor(float3(0.028, 0.052, 0.022), 2u, season, 0.0), coniferMix);
    float3 forestFloor = lerp(lerp(float3(0.057, 0.043, 0.023), float3(0.040, 0.031, 0.014), vista.a),
        lerp(float3(0.185, 0.095, 0.024), float3(0.240, 0.155, 0.032), nMed), autumnW * (1.0 - coniferMix * 0.75) * 0.72);
    float cliff = geology ? 0.0 : 0.85 * smoothstep(0.84, 0.72, N.y);

    SimpleGroundColors c;
    c.Soft = (grassCol * shares.Grass + lerp(forestFloor, farCanopy, farCanopyT) * shares.Tree) * detailMod * (1.0 - cliff);
    c.Dirt = dirtCol * (shares.Dirt * (1.0 - cliff));
    c.Stone = stoneCol * lerp(shares.Stone, 1.0, cliff);
    c.Textured = 0.0;
    float snowResponse = 1.0;

    GroundPaint paint = (DrawInfo.LevelFlags & LevelFlagHasGroundEdits) != 0u
        ? simplePaintAt(position.xz, level) : (GroundPaint)0;
    if (paint.Total > 0.0005)
    {
        float3 squared = float3(paint.Weights[0], paint.Weights[1], paint.Weights[2]);
        squared *= squared;
        float share = paint.Total / max(squared.x + squared.y + squared.z, 1e-4);
        float bare = 1.0 - paint.Total;
        c.Soft *= bare;
        c.Dirt *= bare;
        c.Stone *= bare;
        snowResponse = bare;
        for (int k = 0; k < 3; k++)
        {
            float w = squared[k] * share;
            if (w <= 0.0) continue;
            SurfaceMaterialGpu m = SurfaceMaterials[paint.Ids[k]];
            snowResponse += m.SnowResponse * w;
            if (m.Variant == VariantTextured && m.AlbedoTexIdx != NoTexture)
            {
                c.Textured += w;
                continue;
            }
            float r;
            float3 color = w * shadeMaterialMacro(m, shares.Lush, splat.g, nMed, 1.0, nMed, nMacro, 1.0, 0.0, 0.0, farMeadowT, farCanopyT,
                farCanopy, season, autumnW, snowW, coniferMix, geology, forestEdges, vista, r);
            if (m.Variant == VariantRock) c.Stone += color;
            else if (m.Variant == VariantSoil) c.Dirt += color;
            else c.Soft += color * detailMod;
        }
        // The colours are those of what isn't textured. Where nothing is left of it, next to textures, any will do.
        float rest = 1.0 / max(1.0 - c.Textured, 0.05);
        c.Soft *= rest;
        c.Dirt *= rest;
        c.Stone *= rest;
    }

    float shelter = forestEdges ? vista.a : shares.Tree;
    c.Snow = seasonGroundSnowCover(season, position.y, N.y, shelter, 0.65 * nMacro + 0.35 * nMed, DrawInfo.SnowLine)
        * snowResponse * (1.0 - farCanopyT * shares.Tree * coniferMix * 0.58);
    c.Occlusion = lerp(understorySkyVisibility(shelter * (1.0 - snowW * (1.0 - coniferMix) * 0.55)), 1.0, 0.55 * smoothstep(450.0, 1700.0, dist));
    return c;
}

#ifdef BAKE
[shader("compute")]
[numthreads(81, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    TerrainTileGpu tile = Tiles[group.x];
    uint level = uint(tile.originStepLevel.w + 0.5);
    GroundVertex v = groundVertex(HeightAtlas, SurfaceMaterials, tile.originStepLevel.xy, uint2(lane % TileVertsSide, lane / TileVertsSide),
        tile.originStepLevel.z, level, tile.ringOriginExtent.xy, tile.ringOriginExtent.z,
        (DrawInfo.LevelFlags & LevelFlagVoidOutside) != 0u, DrawInfo.LevelBounds, DrawInfo.Relief);
    SimpleGroundColors c = simpleColors(v.Position, v.Normal, min(level, ClipmapLevels - 1u));
    BakedGroundVertex b;
    b.Position = v.Position;
    b.Normal = EncodeOctahedral(v.Normal);
    b.Soft = packGroundColor(c.Soft);
    b.Dirt = packGroundColor(c.Dirt);
    b.Stone = packGroundColor(c.Stone);
    uint4 rest = uint4(saturate(float4(c.Snow, c.Occlusion, c.Textured, v.Morph)) * 255.0 + 0.5);
    b.Rest = rest.x | rest.y << 8u | rest.z << 16u | rest.w << 24u;
    Baked[(bakedTile(tile.ringOriginExtent) - 1u) * 81u + lane] = b;
}
#else
#ifndef VIS

TerrainForwardVertex terrainVertex(uint group, uint lane)
{
    TerrainTileGpu tile = Tiles[Push.FirstBatch + group];
    float2 tileOrigin = tile.originStepLevel.xy;
    float step = tile.originStepLevel.z;
    uint level = uint(tile.originStepLevel.w + 0.5);
    float2 ringOrigin = tile.ringOriginExtent.xy;
    float halfExtent = tile.ringOriginExtent.z;

    uint lx = lane % TileVertsSide;
    uint lz = lane / TileVertsSide;
    GroundVertex v;
    SimpleGroundColors colors = (SimpleGroundColors)0;
    uint baked = SimpleShading ? bakedTile(tile.ringOriginExtent) : 0u;
    if (baked != 0u)
    {
        BakedGroundVertex b = Baked[(baked - 1u) * 81u + lane];
        float4 rest = float4(uint4(b.Rest, b.Rest >> 8u, b.Rest >> 16u, b.Rest >> 24u) & 255u) / 255.0;
        v.Position = b.Position;
        v.Normal = DecodeOctahedral(b.Normal);
        v.Morph = rest.w;
        colors.Soft = unpackGroundColor(b.Soft);
        colors.Dirt = unpackGroundColor(b.Dirt);
        colors.Stone = unpackGroundColor(b.Stone);
        colors.Snow = rest.x;
        colors.Occlusion = rest.y;
        colors.Textured = rest.z;
    }
    else
    {
        v = groundVertex(HeightAtlas, SurfaceMaterials, tileOrigin, uint2(lx, lz), step, level, ringOrigin, halfExtent,
            (DrawInfo.LevelFlags & LevelFlagVoidOutside) != 0u, DrawInfo.LevelBounds, DrawInfo.Relief);
        if (SimpleShading) colors = simpleColors(v.Position, v.Normal, min(level, ClipmapLevels - 1u));
    }
    float3 worldPos = v.Position;
    TerrainForwardVertex o;
    o.Pos = ViewClip(worldPos);
    o.WorldPos = worldPos;
    o.Normal = v.Normal;
    o.CurrClip = ViewClipNoJitter(worldPos);
    o.PrevClip = PrevViewClip(worldPos);
    o.Level = level;
    o.Morph = v.Morph;
    o.Colors = colors;
    return o;
}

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
    if (gtid < 81u) verts[gtid] = terrainVertex(localIdx, gtid);

    uint quad = gtid >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    uint a = qz * TileVertsSide + qx;
    uint b = a + 1u;
    uint c = a + TileVertsSide;
    uint d = c + 1u;
    tris[gtid] = (gtid & 1u) == 0u ? uint3(c, d, b) : uint3(c, b, a);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
TerrainForwardVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return terrainVertex(group, vertex);
}

// How much p changes across the pixel, which shaders without derivatives get from how it changes to the next pixels.
float changeAcross(float p, float dx, float dy) { return fwidth(p); }
float2 changeAcross(float2 p, float2 dx, float2 dy) { return fwidth(p); }
float longestStep(float2 p, float2 dx, float2 dy) { return max(length(ddx(p)), length(ddy(p))); }
#else
float changeAcross(float p, float dx, float dy) { return abs(dx) + abs(dy); }
float2 changeAcross(float2 p, float2 dx, float2 dy) { return abs(dx) + abs(dy); }
float longestStep(float2 p, float2 dx, float2 dy) { return max(length(dx), length(dy)); }
#endif

// The point of the ground that a pixel shows.
struct GroundPoint
{
    float4 Pos;      // SV_Position: pixel position and reversed-Z depth
    float3 WorldPos;
    float3 Dx;       // its change to the pixel on the right
    float3 Dy;       // and to the one below
    float3 Normal;   // between the vertices', not normalized
    uint Level;
    float Morph;
#ifdef VIS
    PixelDerivatives Pixel; // the rest of what r3d_lighting takes derivatives for
    GroundPaint Paint;
#endif
};

// Where in the noise of the rock's strata a place is.
float2 strataPlace(float3 position, float nMacro)
{
    return float2(position.y * 0.35 + nMacro * 3.0, position.x * 0.04 + position.z * 0.04);
}

// What the editor shows on the ground: contour lines, the brush, and the ramp to come.
float3 editorOverlays(float3 lit, float3 worldPos, float dist, float3 dx, float3 dy)
{
    // Optional topographic contour elevation lines (BrushParams2.y = interval in metres).
    if (DrawInfo.BrushParams2.y > 0.05)
    {
        float interval = DrawInfo.BrushParams2.y;
        float hScaled = worldPos.y / interval;
        float fMinor = abs(frac(hScaled + 0.5) - 0.5) / max(changeAcross(hScaled, dx.y / interval, dy.y / interval), 1e-4);
        float minorLine = 1.0 - smoothstep(0.6, 1.6, fMinor);
        float hMajor = worldPos.y / (interval * 5.0);
        float fMajor = abs(frac(hMajor + 0.5) - 0.5) / max(changeAcross(hMajor, dx.y / (interval * 5.0), dy.y / (interval * 5.0)), 1e-4);
        float majorLine = 1.0 - smoothstep(0.8, 2.0, fMajor);
        float fadeDist = 1.0 - smoothstep(180.0, 520.0, dist);
        lit = lerp(lit, float3(0.08, 0.12, 0.18), minorLine * 0.35 * fadeDist);
        lit = lerp(lit, float3(0.95, 0.85, 0.45), majorLine * 0.60 * fadeDist);
    }

    // Dual-ring brush cursor (outer radius + inner hardness ring) and ramp A->B corridor preview.
    if (DrawInfo.BrushParams.z > 0.0)
    {
        float brushDist = length(worldPos.xz - DrawInfo.BrushParams.xy);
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
            float t = saturate(dot(worldPos.xz - a, ab) / lenSq);
            float2 closest = a + ab * t;
            float d = length(worldPos.xz - closest);
            float halfW = max(0.5, DrawInfo.BrushParams.z);
            float centerLine = 1.0 - smoothstep(0.08, 0.22, d);
            float edgeLine = 1.0 - smoothstep(0.10, 0.28, abs(d - halfW));
            float insideFill = (1.0 - smoothstep(halfW - 0.1, halfW + 0.1, d)) * 0.14;
            float3 rampCol = float3(0.35, 0.85, 1.0);
            lit = lerp(lit, rampCol, max(insideFill, max(centerLine * 0.85, edgeLine * 0.70)));
        }
    }
    return lit;
}

#ifndef VIS
ForwardOutput groundOutput(TerrainForwardVertex i, float3 lit)
{
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    ForwardOutput o;
    o.Color = float4(lit, 1.0);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}

// The ground for SimpleShading: its textures, tinted by the colours from simpleColors.
ForwardOutput simpleGround(TerrainForwardVertex i)
{
    float3 N = normalize(i.Normal);
    // Walls are laid from the side they face.
    float3 facing = abs(N);
    float2 metres = facing.y > 0.6 ? i.WorldPos.xz : facing.x > facing.z ? i.WorldPos.zy : i.WorldPos.xy;
    float2 dx = ddx(metres), dy = ddy(metres);
    float3 color = i.Colors.Soft;
    if (any(i.Colors.Dirt > 0.002)) color += i.Colors.Dirt * SimpleSoilTint(metres, dx, dy);
    if (any(i.Colors.Stone > 0.002)) color += i.Colors.Stone * SimpleRockTint(metres, dx, dy);

    if (i.Colors.Textured > 0.0)
    {
        GroundPaint paint = simplePaintAt(i.WorldPos.xz, min(i.Level, ClipmapLevels - 1u));
        float3 squared = float3(paint.Weights[0], paint.Weights[1], paint.Weights[2]);
        squared *= squared;
        float share = paint.Total / max(squared.x + squared.y + squared.z, 1e-4);
        float3 painted = 0.0;
        float textured = 0.0;
        for (int k = 0; k < 3; k++)
        {
            float w = squared[k] * share;
            if (w <= 0.002) continue;
            SurfaceMaterialGpu m = SurfaceMaterials[paint.Ids[k]];
            if (m.Variant != VariantTextured || m.AlbedoTexIdx == NoTexture) continue;
            float scale = 1.0 / max(m.TileMeters, 0.1);
            painted += w * sampleSimple(m.AlbedoTexIdx, metres * scale, dx * scale, dy * scale) * max(m.HighColorGrass.rgb, 0.01);
            textured += w;
        }
        color = color * (1.0 - textured) + painted;
    }

    Surface s;
    s.BaseColor = lerp(color, SnowAlbedo, i.Colors.Snow);
    s.Alpha = 1.0;
    s.Normal = N;
    s.Metallic = 0.0;
    s.Roughness = 0.95;
    s.Emissive = 0.0;
    ApplyClusteredDecals(s, i.WorldPos, i.Pos, ddx(i.WorldPos), ddy(i.WorldPos));
    return groundOutput(i, editorOverlays(Shade(s, i.WorldPos, i.Pos, i.Colors.Occlusion), i.WorldPos,
        length(Frame.CameraPosNear.xyz - i.WorldPos), ddx(i.WorldPos), ddy(i.WorldPos)));
}

[shader("fragment")]
ForwardOutput fragmentMain(TerrainForwardVertex i)
{
    if (SimpleShading) return simpleGround(i);

    GroundPoint p;
    p.Pos = i.Pos;
    p.WorldPos = i.WorldPos;
    p.Dx = ddx(i.WorldPos);
    p.Dy = ddy(i.WorldPos);
    p.Normal = i.Normal;
    p.Level = i.Level;
    p.Morph = i.Morph;
    return groundOutput(i, shadeGround(p));
}
#endif

float3 shadeGround(GroundPoint i)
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
    float heightFactor = splat.g;
    GroundShares shares = groundShares(splat, vista);
    float wStone = shares.Stone, wDirt = shares.Dirt, wTree = shares.Tree, wGrass = shares.Grass, lush = shares.Lush;

    // When untouched, keep Forest's path unchanged.
#ifdef VIS
    GroundPaint paint = i.Paint;
#else
    GroundPaint paint = (DrawInfo.LevelFlags & LevelFlagHasGroundEdits) != 0u
        ? paintAt(i.WorldPos, level, i.Morph) : (GroundPaint)0;
#endif
    uint paintIds[3] = paint.Ids;
    float paintWeights[3] = paint.Weights;
    float totalPaint = paint.Total;

    float3 dpdxW = i.Dx;
    float3 dpdyW = i.Dy;
    float footprint = max(length(dpdxW.xz), length(dpdyW.xz));
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);

    // Steep rocky slopes show exposed stone regardless of bilinear splat bleed.
    float cliffMask = geology ? 0.0 : smoothstep(0.84, 0.72, N.y);

    // Bare soil and rock, wherever there is any. Where they meet something else, their high points stay uncovered longest.
    float soilShare = wDirt * (1.0 - totalPaint);
    float rockShare = max(wStone, cliffMask) * (1.0 - totalPaint);
    if (totalPaint > 0.0005)
    {
        for (int k = 0; k < 3; k++)
        {
            uint variant = SurfaceMaterials[paintIds[k]].Variant;
            if (variant == VariantSoil) soilShare += paintWeights[k];
            else if (variant == VariantRock) rockShare += paintWeights[k];
        }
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
    float wSum = max(wStone + wDirt + wTree + wGrass, 1e-4);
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
    float fineFade = 1.0 - smoothstep(0.35, 1.75, length(changeAcross(pFine, dpdxW.xz * 1.6, dpdyW.xz * 1.6)));
    float nFine = valueNoise2D(pFine);

    float2 pMed = i.WorldPos.xz * 0.22;
    float medFade = 1.0 - smoothstep(0.4, 2.0, length(changeAcross(pMed, dpdxW.xz * 0.22, dpdyW.xz * 0.22)));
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
    float2 strataP = float2(0.0);
    float strataNoise = 0.0;
    float strata = 1.0;
    float strataFilter = 1.0;
    float alpineScree = 0.0;
    float3 stoneCol = float3(0.0);
#ifndef VIS
    strataP = strataPlace(i.WorldPos, nMacro);
    if (geology)
        strataFilter = frequencyFade(longestStep(strataP, float2(0.0), float2(0.0)));
#endif
    if (rockShare > 0.0)
    {
#ifdef VIS
        strataP = strataPlace(i.WorldPos, nMacro);
        if (geology)
        {
            float3 nextX = i.WorldPos + dpdxW, nextY = i.WorldPos + dpdyW;
            float2 strataDx = strataPlace(nextX, valueNoise2D(nextX.xz * 0.035)) - strataP;
            float2 strataDy = strataPlace(nextY, valueNoise2D(nextY.xz * 0.035)) - strataP;
            strataFilter = frequencyFade(longestStep(strataP, strataDx, strataDy));
        }
#endif
        strataNoise = valueNoise2D(strataP);
        strata = 0.84 + 0.32 * strataNoise;
        float3 rockBase = lerp(float3(0.145, 0.140, 0.128), float3(0.225, 0.215, 0.195), nMacro)
                        * (geology ? lerp(1.0, strata, strataFilter) : strata);
        // Slight alpine dust/mineral lightness on gentler upper ridges above 185 m.
        alpineScree = smoothstep(180.0, 245.0, height) * smoothstep(0.74, 0.92, N.y);
        stoneCol = lerp(rockBase, float3(0.32, 0.31, 0.29), alpineScree * 0.45);
    }

    // 4. Forest floor -> distant mottled tree canopy color past 350 m (fuses with distant tree impostors!).
    float farCanopyT = smoothstep(260.0, 650.0, dist);
    float3 forestFloor = float3(0.034, 0.046, 0.017);
    float coniferMix = smoothstep(30.0, 105.0, height);
    float3 farCanopy = float3(0.0);
    if (farCanopyT > 0.0)
    {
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
        farCanopy = lerp(decidCanopy, spruceCanopy, coniferMix) * crownMottle;
    }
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
    float paintTexSunVis = 1.0;
    if (totalPaint > 0.0005)
    {
        float wTopSum = max(paintWeights[0] + paintWeights[1] + paintWeights[2], 1e-4);
        float3 paintCol = float3(0.0);
        float paintRough = 0.0;
        float snowAccum = 0.0;
        float3 texNormAccum = float3(0.0);
        float texAoAccum = 0.0;
        float texMetalAccum = 0.0;
        float texSunAccum = 0.0;
        uint strongestCoveredId = 0u;
        float strongestCoveredW = 0.0;
        float blendSum = 0.0;
        float3 viewDir = toCamera / max(dist, 1e-4);
        bool hasGeoRelief = DrawInfo.Relief.Depth > 0.001;
        [unroll]
        for (int k = 0; k < 3; k++)
        {
            float wk = paintWeights[k] / wTopSum;
            if (wk <= 0.0005) continue;
            wk *= wk;
            SurfaceMaterialGpu m = SurfaceMaterials[paintIds[k]];
            float mRough;
            float3 mCol;
            if (m.Variant == VariantTextured)
            {
                float invTile = 1.0 / max(m.TileMeters, 0.1);
                bool shuffled = m.WarpStrength > 0.0;
                float3 tint = max(m.HighColorGrass.rgb, float3(0.01));
                float mSunVis = 1.0;
                float3 texPos = texturedGroundRelief(
                    m.HeightTexIdx, i.WorldPos, dpdxW, dpdyW, N, invTile, shuffled,
                    m.DisplacementHeight, viewDir, sunL, dist, hasGeoRelief, mSunVis);
                TexturedGroundMacro macro = texturedGroundMacro(texPos.xz);
                mCol = m.AlbedoTexIdx != NoTexture
                    ? sampleTriplanarHex(m.AlbedoTexIdx, texPos, dpdxW, dpdyW, N, invTile, shuffled).rgb * tint
                    : lerp(m.LowColorRoughness.rgb, m.HighColorGrass.rgb, nMed) * detailMod;
                mRough = m.LowColorRoughness.w;
                float mAo = 1.0;
                float mMetal = 0.0;
                if (m.OrmTexIdx != NoTexture)
                {
                    float4 orm = sampleTriplanarHex(m.OrmTexIdx, texPos, dpdxW, dpdyW, N, invTile, shuffled);
                    mAo = orm.r;
                    mRough = clamp(mRough * orm.g, 0.05, 1.0);
                    mMetal = saturate(orm.b);
                }
                bool hasHeight = m.HeightTexIdx != NoTexture;
                float mHeight = hasHeight
                    ? sampleTriplanarHex(m.HeightTexIdx, texPos, dpdxW, dpdyW, N, invTile, shuffled).r
                    : 0.5;
                float sheenEligible = smoothstep(0.92, 0.65, mRough);
                mCol *= macro.AlbedoMul * lerp(1.0, 0.84, macro.Damp * sheenEligible);
                mRough = texturedGroundRoughness(mRough, mAo, mHeight, hasHeight, macro.Damp);
                float3 mNorm = m.NormalTexIdx != NoTexture
                    ? sampleTriplanarNormal(m.NormalTexIdx, texPos, dpdxW, dpdyW, N, invTile, shuffled, clamp(m.NormalIntensity * 24.0, 0.0, 2.0))
                    : N;
                // Where two materials meet, the high parts of each stay on top: stones over dirt, dirt in the gaps.
                if (hasHeight)
                {
                    wk *= exp(4.5 * clamp(mHeight - 0.5, -0.5, 0.5));
                }
                else if (m.AlbedoTexIdx != NoTexture)
                {
                    float relief = dot(mCol, float3(0.3, 0.6, 0.1)) / max(dot(textureMean(m.AlbedoTexIdx) * tint, float3(0.3, 0.6, 0.1)), 0.01);
                    wk *= exp(2.6 * clamp(relief * mAo - 1.0, -0.8, 0.8));
                }
                paintTexturedW += wk;
                texNormAccum += mNorm * wk;
                texAoAccum += mAo * wk;
                texMetalAccum += mMetal * wk;
                texSunAccum += mSunVis * wk;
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
            blendSum += wk;
            paintCol += mCol * wk;
            paintRough += mRough * wk;
            snowAccum += m.SnowResponse * wk;
        }
        float even = 1.0 / max(blendSum, 1e-4);
        paintCol *= even;
        paintRough *= even;
        paintTexturedW *= even;
        texNormAccum *= even;
        texAoAccum *= even;
        texMetalAccum *= even;
        texSunAccum *= even;
        paintRockW *= even;
        paintSoilW *= even;
        paintSnowMul = snowAccum * even;

        if (geology)
        {
            float effStone = lerp(wStone, paintRockW, totalPaint);
            float effDirt = lerp(wDirt, paintSoilW, totalPaint);
            if (effStone > 0.0)
            {
                float3 uphill = float3(0.0, 1.0, 0.0) - N * N.y;
                float stratified = (valueNoise2D(strataP + float2(0.18, 0.0)) - strataNoise) * strataFilter;
                s.Normal = normalize(s.Normal - uphill * (0.32 * stratified * effStone));
            }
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
            paintTexSunVis = lerp(1.0, texSunAccum / paintTexturedW, texBlend);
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
        if (wStone > 0.0)
        {
            // Strata bump runs along the tangent component of world up on exposed slopes.
            float3 uphill = float3(0.0, 1.0, 0.0) - N * N.y;
            float stratified = (valueNoise2D(strataP + float2(0.18, 0.0)) - strataNoise) * strataFilter;
            s.Normal = normalize(s.Normal - uphill * (0.32 * stratified * wStone));
        }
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
    float uncovered = max(1.0 - meadowGrassCoverage(dist, DrawInfo.GrassHandoff, DrawInfo.Features), distantMeadowWeight(dist));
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
    float snowCover = seasonGroundSnowCover(season, height, N.y, canopyShelter, snowNoise, DrawInfo.SnowLine)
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
        * lerp(1.0, lerp(1.0, soil.SunVisible, soilRelief) * lerp(1.0, rock.SunVisible, bareRock) * paintTexSunVis, bareRelief);
    DirectSurfaceLighting direct = (DirectSurfaceLighting)0;
    applyDistantMeadow(s, direct, sunVisibility, i.WorldPos.xz, N, v, sunL, footprint,
        meadowWeight * (1.0 - snowCover), geology ? vista.b : lush, vista.a, Wind, WindTex0, WindTex1);
    ApplyClusteredDecals(s, i.WorldPos, i.Pos, dpdxW, dpdyW);
#ifdef VIS
    float3 lit = Frame.Counts.y != 0u ? DebugShading(Frame.Counts.y, s, i.WorldPos)
        : ShadeWithDerivatives(s, i.WorldPos, i.Pos, v, sunL, direct, ao, i.Pixel, 1.0, sunVisibility, distantSun);
#else
    float3 lit = ShadeWithDirectLighting(s, i.WorldPos, i.Pos, v, sunL, direct, ao, 1.0, sunVisibility, distantSun);
#endif

    return editorOverlays(lit, i.WorldPos, dist, dpdxW, dpdyW);
}
#endif
