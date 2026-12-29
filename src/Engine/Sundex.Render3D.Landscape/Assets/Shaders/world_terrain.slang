// Shared infinite procedural world generator & toroidal clipmap sampling helpers.
// Matches World.cs bit-for-bit across all positive and negative world coordinates so CPU
// (player physics, streamed trees, grass culling, wind obstacles) and GPU (nested terrain clipmap,
// grass grounding, distant proxies, far tree impostors) agree to sub-millimetre precision.
module world_terrain;

import level_data;

public static const uint ClipmapLevels = 8u;
public static const float ClipmapTexSize = 512.0;
public static const float InvClipmapTexSize = 1.0 / 512.0;

public static const uint MeadowColorMatch = 1u << 0u;
public static const uint MeadowDetail = 1u << 1u;
public static const uint L2Feathering = 1u << 2u;
public static const uint GeologicalMaterials = 1u << 3u;
public static const uint ForestEdges = 1u << 4u;
public static const uint VistaPlacement = GeologicalMaterials | ForestEdges;

// Surface tags encoded in splat.a (compatible with grass_common.slang openW = saturate((a - 0.35) / 0.55)):
public static const float SurfaceTagStone = 0.00;
public static const float SurfaceTagDirt  = 0.25;
public static const float SurfaceTagTree  = 0.55;
public static const float SurfaceTagGrass = 1.00;

public static const uint SurfaceIdGrass = 0u;
public static const uint SurfaceIdDirt  = 1u;
public static const uint SurfaceIdStone = 2u;
public static const uint SurfaceIdTree  = 3u;

public float worldFade(float t)
{
    return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
}

public float worldHash(int x, int z, int salt, int seed)
{
    uint h = uint(x) * 374761393u + uint(z) * 668265263u + uint(seed + salt) * 1442695041u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    return float(h ^ (h >> 16u)) * (1.0 / 4294967295.0);
}

public float worldNoise(float x, float z, int salt, int seed)
{
    float fx0 = floor(x);
    float fz0 = floor(z);
    int x0 = int(fx0);
    int z0 = int(fz0);
    float fx = worldFade(x - fx0);
    float fz = worldFade(z - fz0);
    float top = lerp(worldHash(x0, z0, salt, seed), worldHash(x0 + 1, z0, salt, seed), fx);
    float bot = lerp(worldHash(x0, z0 + 1, salt, seed), worldHash(x0 + 1, z0 + 1, salt, seed), fx);
    return lerp(top, bot, fz);
}

public float worldFbm(float x, float z, int octaves, int layer, int seed)
{
    float sum = 0.0;
    float total = 0.0;
    float amp = 0.5;
    for (int o = 0; o < octaves; o++)
    {
        sum += worldNoise(x, z, layer * 16 + o, seed) * amp;
        total += amp;
        x *= 2.0;
        z *= 2.0;
        amp *= 0.5;
    }
    return sum / total;
}

public float worldSmoothStep(float e0, float e1, float x)
{
    float t = saturate((x - e0) / (e1 - e0));
    return t * t * (3.0 - 2.0 * t);
}

// Infinite macro-landform + rolling rural countryside heightfield (metres).
public float evalWorldHeight(float2 p, int seed)
{
    float hills = (worldFbm(p.x / 190.0, p.y / 190.0, 5, 0, seed) - 0.5) * 52.0;
    float valley = (worldFbm(p.x / 1600.0, p.y / 1600.0, 3, 4, seed) - 0.48) * 105.0;

    float mtnMask = worldSmoothStep(0.45, 0.78, worldFbm(p.x / 2500.0, p.y / 2500.0, 3, 5, seed));
    float r1 = 1.0 - abs(worldNoise(p.x / 920.0, p.y / 920.0, 96, seed) * 2.0 - 1.0);
    float r2 = 1.0 - abs(worldNoise(p.x / 440.0, p.y / 440.0, 97, seed) * 2.0 - 1.0);
    float r3 = 1.0 - abs(worldNoise(p.x / 200.0, p.y / 200.0, 98, seed) * 2.0 - 1.0);
    float ridge = r1 * r1 * 0.58 + r2 * r2 * 0.29 + r3 * r3 * 0.13;
    float mountains = mtnMask * ridge * 250.0;

    return hills + valley + mountains;
}

public float3 evalWorldNormal(float2 p, float eps, int seed)
{
    float hL = evalWorldHeight(p - float2(eps, 0.0), seed);
    float hR = evalWorldHeight(p + float2(eps, 0.0), seed);
    float hD = evalWorldHeight(p - float2(0.0, eps), seed);
    float hU = evalWorldHeight(p + float2(0.0, eps), seed);
    return normalize(float3(hL - hR, 2.0 * eps, hD - hU));
}

public float evalTimberline(float2 p, int seed, float treeLine = DefaultTreeLine)
{
    return treeLine + worldFbm(p.x / 180.0, p.y / 180.0, 2, 6, seed) * 35.0;
}

// A height as it counts for plants and rock. The same as World.PlantHeight.
float plantHeight(float h, float treeLine)
{
    float raised = treeLine - DefaultTreeLine;
    return h + (treeLine - h) * (raised / (raised + 334.0)) - raised;
}

// real is levelRealForest: measured forest fills in, and the clumps only fray its edges.
float standField(float2 p, float h, float tl, int seed, float2 real = float2(0.0))
{
    float clumps = worldFbm(p.x / 75.0, p.y / 75.0, 3, 1, seed);
    float stand = clumps + (worldFbm(p.x / 650.0, p.y / 650.0, 2, 12, seed) - 0.5) * 0.28;
    stand = lerp(stand, 0.28 + 0.60 * real.x + (clumps - 0.5) * 0.30, real.y);
    return stand - worldSmoothStep(tl - 35.0, tl, h) * 0.35 * (1.0 - real.y);
}

float standDensity(float stand)
{
    return 0.07 * worldSmoothStep(0.43, 0.52, stand) + 0.93 * worldSmoothStep(0.50, 0.66, stand);
}

float standTerrainMask(float h, float ny, float tl, float treeLine = DefaultTreeLine, float2 real = float2(0.0))
{
    float slopeLimit = lerp(0.80, 0.86, worldSmoothStep(60.0, 80.0, plantHeight(h, treeLine)));
    float room = worldSmoothStep(slopeLimit - 0.045, slopeLimit + 0.045, ny) * (1.0 - worldSmoothStep(tl - 12.0, tl + 2.0, h));
    return lerp(room, 1.0, real.y); // measured forest stands however steep or high it is
}

float standCoverage(float2 p, float h, float ny, float tl, int seed, float treeLine = DefaultTreeLine, float2 real = float2(0.0))
{
    return standDensity(standField(p, h, tl, seed, real)) * standTerrainMask(h, ny, tl, treeLine, real);
}

public float evalVistaTreeCoverage(float2 p, int seed, float spawnHash, out float h)
{
    h = evalWorldHeight(p, seed);
    float tl = evalTimberline(p, seed);
    float density = standDensity(standField(p, h, tl, seed));
    if (spawnHash >= 0.85 * density || h >= tl + 2.0) return 0.0;
    return density * standTerrainMask(h, evalWorldNormal(p, 1.0, seed).y, tl);
}

// Keep the signed mean curvature and material weights in sync with World.VistaSurfaceAt.
public float4 evalVistaSurface(float2 p, int seed, uint features)
{
    float h = evalWorldHeight(p, seed);
    float tl = evalTimberline(p, seed);
    float coverage = (features & ForestEdges) != 0u
        ? standCoverage(p, h, evalWorldNormal(p, 1.0, seed).y, tl, seed) : 0.0;
    if ((features & GeologicalMaterials) == 0u)
        return float4(0.0, 0.0, 0.0, coverage);

    const float e = 4.0;
    float l = evalWorldHeight(p - float2(e, 0.0), seed);
    float r = evalWorldHeight(p + float2(e, 0.0), seed);
    float d = evalWorldHeight(p - float2(0.0, e), seed);
    float u = evalWorldHeight(p + float2(0.0, e), seed);
    float2 g = float2(r - l, u - d) / (2.0 * e);
    float xx = (l + r - 2.0 * h) / (e * e);
    float zz = (d + u - 2.0 * h) / (e * e);
    float xz = (evalWorldHeight(p + float2(e, e), seed) - evalWorldHeight(p + float2(e, -e), seed)
              - evalWorldHeight(p + float2(-e, e), seed) + evalWorldHeight(p + float2(-e, -e), seed)) / (4.0 * e * e);
    float ny = rsqrt(1.0 + dot(g, g));
    float curvature = -(xx * (1.0 + g.y * g.y) - 2.0 * g.x * g.y * xz + zz * (1.0 + g.x * g.x))
                      * 0.5 * ny * ny * ny;
    float ridge = worldSmoothStep(0.004, 0.042, curvature);
    float drainage = worldSmoothStep(0.003, 0.036, -curvature);
    float alpine = worldSmoothStep(tl - 26.0, tl + 14.0, h);
    float slope = length(g);
    float moisture = saturate(0.28 + drainage * 0.68 - slope * 0.18 - alpine * 0.24);

    float2 down = -g / max(0.08, slope);
    float warp = (worldNoise(p.x / 31.0, p.y / 31.0, 206, seed) - 0.5) * 10.0;
    float2 q = (p + float2(-down.y, down.x) * warp) / 12.0;
    float2 along = down * 0.85;
    float grain = (worldNoise(q.x - along.x, q.y - along.y, 207, seed) + 2.0 * worldNoise(q.x, q.y, 207, seed)
                 + worldNoise(q.x + along.x, q.y + along.y, 207, seed)) * 0.25;
    float streak = 1.0 - abs(2.0 * grain - 1.0);
    float rock = worldSmoothStep(0.49, 0.96, slope + 0.23 * ridge + 0.76 * alpine + 0.15 * (streak - 0.5));
    float soil = (1.0 - rock) * worldSmoothStep(0.30, 0.71, 0.29 * streak + 0.40 * slope
                                              + 0.36 * ridge + 0.38 * alpine - 0.23 * moisture);
    return float4(soil, rock, moisture, coverage);
}

public uint evalWorldSurface(float2 p, float h, float ny, int seed, float treeLine = DefaultTreeLine, float2 real = float2(0.0))
{
    float tl = evalTimberline(p, seed, treeLine);
    float rooted = real.x * real.y;
    if (ny < 0.80 - rooted || (ny < 0.86 - rooted && plantHeight(h, treeLine) > 70.0) || (h > tl && real.y < 0.5))
        return SurfaceIdStone;

    float forest = standField(p, h, tl, seed, real);
    if (forest > 0.55)
        return SurfaceIdTree;

    if (worldFbm(p.x / 22.0, p.y / 22.0, 3, 2, seed) > 0.65)
        return SurfaceIdDirt;

    return SurfaceIdGrass;
}

public float evalRawGrassDensity(float2 p, uint surface, int seed)
{
    if (surface == SurfaceIdGrass) return 1.0;
    if (surface == SurfaceIdTree)
    {
        float glade = worldFbm(p.x / 14.0, p.y / 14.0, 3, 8, seed);
        return clamp(0.78 + glade * 0.28, 0.78, 1.0);
    }
    return 0.0;
}

// Evaluates species index (0 = Oak, 1 = Birch, 2 = Spruce) matching World.PickSpecies.
public uint evalTreeSpecies(float2 p, float h, int seed, float mix = -1.0, float treeLine = DefaultTreeLine)
{
    float stand = worldFbm(p.x / 110.0, p.y / 110.0, 2, 3, seed) + (plantHeight(h, treeLine) - 25.0) / 110.0;
    if (mix >= 0.0)
    {
        float spruce = worldSmoothStep(0.56, 0.68, stand);
        float birchOrSpruce = worldSmoothStep(0.39, 0.51, stand);
        return mix < spruce ? 2u : (mix < birchOrSpruce ? 1u : 0u);
    }
    return stand > 0.62 ? 2u : (stand > 0.45 ? 1u : 0u);
}

// Toroidal clipmap UV for worldXZ at level L where texelSize = 0.5 * (1 << L).
// Texel (tx, tz) = (uint(gx) & 511, uint(gz) & 511) holds sample at (gx, gz) * texelSize,
// so UV = (worldXZ / texelSize + 0.5) / 512.0 wraps seamlessly under LinearRepeat for all +/- coords!
public float2 clipmapUv(float2 worldXZ, uint level)
{
    float texelSize = 0.5 * float(1u << level);
    return (worldXZ / texelSize + 0.5) * InvClipmapTexSize;
}

public float sampleClipmapHeight(Sampler2DArray heightAtlas, float2 worldXZ, uint level)
{
    return heightAtlas.SampleLevel(float3(clipmapUv(worldXZ, level), float(level)), 0.0).r;
}

public float4 sampleClipmapSplat(Sampler2DArray splatAtlas, float2 worldXZ, uint level, float morph = 0.0)
{
    float4 splat = splatAtlas.SampleLevel(float3(clipmapUv(worldXZ, level), float(level)), 0.0);
    if (morph > 0.01 && level < ClipmapLevels - 1u)
        splat = lerp(splat, splatAtlas.SampleLevel(float3(clipmapUv(worldXZ, level + 1u), float(level + 1u)), 0.0), morph);
    return splat;
}

float2 vistaClipmapUv(float2 worldXZ, uint level)
{
    return (worldXZ / float(1u << level) + 0.5) * (1.0 / 256.0);
}

public float4 sampleVistaSurface(Sampler2DArray vistaAtlas, float2 worldXZ, uint level, float morph = 0.0)
{
    float4 surface = vistaAtlas.SampleLevel(float3(vistaClipmapUv(worldXZ, level), float(level)), 0.0);
    if (morph > 0.01 && level < ClipmapLevels - 1u)
        surface = lerp(surface, vistaAtlas.SampleLevel(float3(vistaClipmapUv(worldXZ, level + 1u), float(level + 1u)), 0.0), morph);
    return surface;
}

public float vistaGrassDensity(float legacyDensity, float4 surface, uint features)
{
    float grass = (features & GeologicalMaterials) != 0u ? saturate(1.0 - surface.r - surface.g) : legacyDensity;
    return grass * lerp(1.0, 0.24, surface.a);
}

public float4 applyVistaGrassSplat(float4 splat, float4 surface, uint features)
{
    float excl = smoothstep(0.02, 0.16, splat.g);
    splat.r = vistaGrassDensity(splat.r, surface, features) * excl;
    if ((features & GeologicalMaterials) != 0u)
    {
        splat.b = lerp(splat.b, surface.b, 0.67);
        splat.g = lerp(0.62, 1.0, splat.b);
        if (splat.a < SurfaceTagTree) splat.a = SurfaceTagGrass;
    }
    if ((features & ForestEdges) != 0u) splat.a = lerp(SurfaceTagGrass, SurfaceTagTree, surface.a);
    return splat;
}

public float3 sampleClipmapNormal(Sampler2DArray heightAtlas, float2 worldXZ, uint level)
{
    float texelSize = 0.5 * float(1u << level);
    float eps = max(0.75, texelSize);
    float2 uv = (worldXZ / texelSize + 0.5) * InvClipmapTexSize;
    float du = (eps / texelSize) * InvClipmapTexSize;
    float layer = float(level);
    float hL = heightAtlas.SampleLevel(float3(uv.x - du, uv.y, layer), 0.0).r;
    float hR = heightAtlas.SampleLevel(float3(uv.x + du, uv.y, layer), 0.0).r;
    float hD = heightAtlas.SampleLevel(float3(uv.x, uv.y - du, layer), 0.0).r;
    float hU = heightAtlas.SampleLevel(float3(uv.x, uv.y + du, layer), 0.0).r;
    return normalize(float3(hL - hR, 2.0 * eps, hD - hU));
}

// The mesh rings snap to two 8-quad tiles per side and extend 14 tiles from their origin.
public float2 terrainRingOrigin(float2 camXZ, uint level)
{
    float snap = 16.0 * float(1u << level);
    return floor(camXZ / snap) * snap;
}

public float terrainRingMorph(float2 worldXZ, float2 ringOrigin, float extent, uint level)
{
    float2 rel = abs(worldXZ - ringOrigin) / extent;
    return level < ClipmapLevels - 1u ? saturate((max(rel.x, rel.y) - 0.78) / 0.22) : 0.0;
}

public float terrainVertexHeight(Sampler2DArray heightAtlas, float2 worldXZ, int2 cell,
    float step, uint level, float morph)
{
    float hFine = sampleClipmapHeight(heightAtlas, worldXZ, level);
    if (morph <= 0.0005 || level >= ClipmapLevels - 1u)
        return hFine;

    bool oddX = (cell.x & 1) != 0;
    bool oddZ = (cell.y & 1) != 0;
    float hCoarse = hFine;
    if (oddX && !oddZ)
    {
        hCoarse = 0.5 * (sampleClipmapHeight(heightAtlas, worldXZ - float2(step, 0.0), level)
                       + sampleClipmapHeight(heightAtlas, worldXZ + float2(step, 0.0), level));
    }
    else if (!oddX && oddZ)
    {
        hCoarse = 0.5 * (sampleClipmapHeight(heightAtlas, worldXZ - float2(0.0, step), level)
                       + sampleClipmapHeight(heightAtlas, worldXZ + float2(0.0, step), level));
    }
    else if (oddX && oddZ)
    {
        hCoarse = 0.5 * (sampleClipmapHeight(heightAtlas, worldXZ + float2(step, -step), level)
                       + sampleClipmapHeight(heightAtlas, worldXZ + float2(-step, step), level));
    }
    return lerp(hFine, hCoarse, morph);
}

// Proxy vertices are on a 1 m grid. Interpolate the enclosing terrain triangle on the coarser rings.
public float sampleTerrainMeshHeight(Sampler2DArray heightAtlas, float2 worldXZ,
    float2 ringOrigin, uint level)
{
    float step = float(1u << level);
    float extent = 112.0 * step;
    float2 onGrid = worldXZ / step;
    float2 cell = floor(onGrid);
    float2 f = onGrid - cell;
    if (all(f == 0.0))
        return terrainVertexHeight(heightAtlas, worldXZ, int2(cell), step, level,
            terrainRingMorph(worldXZ, ringOrigin, extent, level));

    float2 p = cell * step;
    float2 b = p + float2(step, 0.0);
    float2 c = p + float2(0.0, step);
    float hb = terrainVertexHeight(heightAtlas, b, int2(cell) + int2(1, 0), step, level,
        terrainRingMorph(b, ringOrigin, extent, level));
    float hc = terrainVertexHeight(heightAtlas, c, int2(cell) + int2(0, 1), step, level,
        terrainRingMorph(c, ringOrigin, extent, level));
    bool upper = f.x + f.y > 1.0;
    float2 corner = upper ? p + step : p;
    int2 cornerCell = int2(cell) + (upper ? 1 : 0);
    float h = terrainVertexHeight(heightAtlas, corner, cornerCell, step, level,
        terrainRingMorph(corner, ringOrigin, extent, level));
    return upper ? h + (hc - h) * (1.0 - f.x) + (hb - h) * (1.0 - f.y)
                 : h + (hb - h) * f.x + (hc - h) * f.y;
}

// --- Level-aware terrain & surface evaluators (match World.cs bit-for-bit) ---

public float evalBaseWorldHeight(float2 p, int seed, uint generator, StructuredBuffer<uint> levelData)
{
    if (generator == LevelGenFlat)
        return 0.0;
    if (!levelHasRealGround(levelData))
        return evalWorldHeight(p, seed);

    float weight = levelRealGroundWeight(levelData, p);
    if (weight <= 0.0)
        return evalWorldHeight(p, seed) + levelRealGroundLift(levelData);
    float slope;
    float h = levelRealGroundHeight(levelData, p, slope);
    // The bumps between the samples, larger where it's steep.
    h += (worldFbm(p.x / 46.0, p.y / 46.0, 4, 14, seed) - 0.5) * lerp(1.2, 16.0, worldSmoothStep(0.15, 0.9, slope));
    return weight >= 1.0 ? h : lerp(evalWorldHeight(p, seed) + levelRealGroundLift(levelData), h, weight);
}

// Nothing but the Forest generator with its default tree line, so the shorter functions above will do.
bool levelIsPlainForest(StructuredBuffer<uint> levelData)
{
    return levelGenerator(levelData) == LevelGenForest && !levelIsVoidOutside(levelData) && levelChunkCount(levelData) == 0u
        && !levelHasRealGround(levelData) && levelTreeLine(levelData) == DefaultTreeLine;
}

public float evalLevelHeight(float2 p, int seed, StructuredBuffer<uint> levelData)
{
    float2 cp = levelClampWorldForVoid(levelData, p);
    float baseH = evalBaseWorldHeight(cp, seed, levelGenerator(levelData), levelData);
    return levelChunkCount(levelData) > 0u ? baseH + levelSampleHeightDelta(levelData, cp) : baseH;
}

public float3 evalLevelNormal(float2 p, float eps, int seed, StructuredBuffer<uint> levelData)
{
    float hL = evalLevelHeight(p - float2(eps, 0.0), seed, levelData);
    float hR = evalLevelHeight(p + float2(eps, 0.0), seed, levelData);
    float hD = evalLevelHeight(p - float2(0.0, eps), seed, levelData);
    float hU = evalLevelHeight(p + float2(0.0, eps), seed, levelData);
    return normalize(float3(hL - hR, 2.0 * eps, hD - hU));
}

public float evalLevelStandCoverage(
    float2 p,
    float h,
    float ny,
    float tl,
    int seed,
    StructuredBuffer<uint> levelData,
    StructuredBuffer<SurfaceMaterialGpu> materials)
{
    if (levelPointOutsideVoid(levelData, p) || levelIsVegetationExcluded(levelData, p))
        return 0.0;

    uint gen = levelGenerator(levelData);
    float baseCov = gen == LevelGenFlat ? 0.0
        : standCoverage(p, h, ny, tl, seed, levelTreeLine(levelData), levelRealForest(levelData, p));
    if (levelChunkCount(levelData) == 0u)
        return baseCov;

    float paintWeight, avgGrass, avgTrees, avgRock;
    levelSampleSurfaceResponse(levelData, materials, p, paintWeight, avgGrass, avgTrees, avgRock);
    return paintWeight > 0.0 ? lerp(baseCov, avgTrees, paintWeight) : baseCov;
}

public float evalLevelVistaTreeCoverage(
    float2 p,
    int seed,
    float spawnHash,
    StructuredBuffer<uint> levelData,
    StructuredBuffer<SurfaceMaterialGpu> materials,
    out float h)
{
    if (levelPointOutsideVoid(levelData, p) || levelIsVegetationExcluded(levelData, p))
    {
        h = 0.0;
        return 0.0;
    }

    uint gen = levelGenerator(levelData);
    uint chunks = levelChunkCount(levelData);
    if (levelIsPlainForest(levelData))
        return evalVistaTreeCoverage(p, seed, spawnHash, h);

    h = evalLevelHeight(p, seed, levelData);
    float paintWeight = 0.0, avgGrass = 0.0, avgTrees = 0.0, avgRock = 0.0;
    if (chunks > 0u)
        levelSampleSurfaceResponse(levelData, materials, p, paintWeight, avgGrass, avgTrees, avgRock);
    if (paintWeight >= 0.999)
        return avgTrees;

    float baseCov = 0.0;
    if (gen != LevelGenFlat)
    {
        float treeLine = levelTreeLine(levelData);
        float2 real = levelRealForest(levelData, p);
        float tl = evalTimberline(p, seed, treeLine);
        float density = standDensity(standField(p, h, tl, seed, real));
        bool tooHigh = real.y <= 0.0 && h >= tl + 2.0;
        if (paintWeight <= 0.0 && (spawnHash >= 0.85 * density || tooHigh))
            return 0.0;
        baseCov = tooHigh ? 0.0 : density * standTerrainMask(h, evalLevelNormal(p, 1.0, seed, levelData).y, tl, treeLine, real);
    }
    return paintWeight > 0.0 ? lerp(baseCov, avgTrees, paintWeight) : baseCov;
}

public float4 evalLevelVistaSurface(
    float2 p,
    int seed,
    uint features,
    StructuredBuffer<uint> levelData,
    StructuredBuffer<SurfaceMaterialGpu> materials)
{
    if (levelPointOutsideVoid(levelData, p))
        return float4(1.0, 0.0, 0.28, 0.0);

    uint gen = levelGenerator(levelData);
    uint chunks = levelChunkCount(levelData);
    bool excluded = levelIsVegetationExcluded(levelData, p);
    if (levelIsPlainForest(levelData) && levelData[15] == 0u && !excluded)
        return evalVistaSurface(p, seed, features);

    float h = evalLevelHeight(p, seed, levelData);
    float treeLine = levelTreeLine(levelData);
    float2 real = levelRealForest(levelData, p);
    float tl = evalTimberline(p, seed, treeLine);
    float coverage = (features & ForestEdges) != 0u
        ? (gen == LevelGenFlat ? 0.0 : standCoverage(p, h, evalLevelNormal(p, 1.0, seed, levelData).y, tl, seed, treeLine, real))
        : 0.0;

    float soil = 0.0;
    float rock = 0.0;
    float moisture = 0.0;
    if ((features & GeologicalMaterials) != 0u)
    {
        const float e = 4.0;
        float l = evalLevelHeight(p - float2(e, 0.0), seed, levelData);
        float r = evalLevelHeight(p + float2(e, 0.0), seed, levelData);
        float d = evalLevelHeight(p - float2(0.0, e), seed, levelData);
        float u = evalLevelHeight(p + float2(0.0, e), seed, levelData);
        float2 g = float2(r - l, u - d) / (2.0 * e);
        float xx = (l + r - 2.0 * h) / (e * e);
        float zz = (d + u - 2.0 * h) / (e * e);
        float xz = (evalLevelHeight(p + float2(e, e), seed, levelData) - evalLevelHeight(p + float2(e, -e), seed, levelData)
                  - evalLevelHeight(p + float2(-e, e), seed, levelData) + evalLevelHeight(p + float2(-e, -e), seed, levelData)) / (4.0 * e * e);
        float ny = rsqrt(1.0 + dot(g, g));
        float curvature = -(xx * (1.0 + g.y * g.y) - 2.0 * g.x * g.y * xz + zz * (1.0 + g.x * g.x))
                          * 0.5 * ny * ny * ny;
        float ridge = worldSmoothStep(0.004, 0.042, curvature);
        float drainage = worldSmoothStep(0.003, 0.036, -curvature);
        // Where the forest is measured, the ground above it may be meadow and needn't be rock.
        float alpine = worldSmoothStep(tl - 26.0, tl + 14.0, h) * (1.0 - 0.75 * real.y);
        float slope = length(g);
        moisture = saturate(0.28 + drainage * 0.68 - slope * 0.18 - alpine * 0.24);

        float2 down = -g / max(0.08, slope);
        float warp = (worldNoise(p.x / 31.0, p.y / 31.0, 206, seed) - 0.5) * 10.0;
        float2 q = (p + float2(-down.y, down.x) * warp) / 12.0;
        float2 along = down * 0.85;
        float grain = (worldNoise(q.x - along.x, q.y - along.y, 207, seed) + 2.0 * worldNoise(q.x, q.y, 207, seed)
                     + worldNoise(q.x + along.x, q.y + along.y, 207, seed)) * 0.25;
        float streak = 1.0 - abs(2.0 * grain - 1.0);
        rock = worldSmoothStep(0.49, 0.96, slope + 0.23 * ridge + 0.76 * alpine + 0.15 * (streak - 0.5));
        rock *= 1.0 - 0.8 * real.x * real.y;
        soil = (1.0 - rock) * worldSmoothStep(0.30, 0.71, 0.29 * streak + 0.40 * slope
                                            + 0.36 * ridge + 0.38 * alpine - 0.23 * moisture);
    }

    if (chunks > 0u)
    {
        float paintWeight, avgGrass, avgTrees, avgRock;
        levelSampleSurfaceResponse(levelData, materials, p, paintWeight, avgGrass, avgTrees, avgRock);
        if (paintWeight > 0.0)
        {
            if ((features & GeologicalMaterials) != 0u)
            {
                float pRock = min(avgRock, 1.0 - avgGrass);
                float pSoil = max(0.0, 1.0 - avgGrass - pRock);
                soil = lerp(soil, pSoil, paintWeight);
                rock = lerp(rock, pRock, paintWeight);
            }
            if ((features & ForestEdges) != 0u)
                coverage = lerp(coverage, avgTrees, paintWeight);
        }
    }

    if (excluded || worldWaterKeepsBare(levelData, p, h, seed))
        coverage = 0.0;

    return float4(soil, rock, moisture, coverage);
}

// Whether water keeps plants away here. They stop short of it on some of the shore and stand in the shallows elsewhere.
public bool worldWaterKeepsBare(StructuredBuffer<uint> levelData, float2 p, float h, int seed)
{
    float waterY;
    if (!levelSampleWaterSurface(levelData, p, waterY) || waterY - h <= -0.5)
        return false;
    float reach = 0.65 * worldNoise(p.x / 11.0, p.y / 11.0, 701, seed) + 0.35 * worldNoise(p.x / 2.5, p.y / 2.5, 702, seed);
    return waterY - h > 0.65 * reach - 0.5;
}

public uint evalLevelWorldSurface(
    float2 p,
    float h,
    float ny,
    int seed,
    StructuredBuffer<uint> levelData,
    StructuredBuffer<SurfaceMaterialGpu> materials)
{
    if (levelPointOutsideVoid(levelData, p))
        return SurfaceIdStone;

    if (levelChunkCount(levelData) > 0u)
    {
        float paintWeight, avgGrass, avgTrees, avgRock;
        levelSampleSurfaceResponse(levelData, materials, p, paintWeight, avgGrass, avgTrees, avgRock);
        if (paintWeight > 0.5)
        {
            if (avgTrees > 0.5) return SurfaceIdTree;
            if (avgRock > 0.5) return SurfaceIdStone;
            if (avgGrass > 0.5) return SurfaceIdGrass;
            return SurfaceIdDirt;
        }
    }

    if (levelGenerator(levelData) == LevelGenFlat)
        return SurfaceIdGrass;

    return evalWorldSurface(p, h, ny, seed, levelTreeLine(levelData), levelRealForest(levelData, p));
}
