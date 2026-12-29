// GPU level storage buffer (binding 21) and 256-entry surface material table (binding 22).
// Mirrors Engine/Sundex.Render3D.Landscape/Levels/Level.cs, LevelGpu.cs, and SurfaceMaterial.cs identically.
module level_data;

public static const uint LevelGenForest = 0u;
public static const uint LevelGenFlat = 1u;

public static const uint LevelOutsideBase = 0u;
public static const uint LevelOutsideVoid = 1u;

public static const uint LevelFlagFlatBase = 1u << 0u;
public static const uint LevelFlagVoidOutside = 1u << 1u;
public static const uint LevelFlagRealGround = 1u << 2u;
public static const uint LevelFlagHasGroundEdits = 1u << 3u;

public static const float DefaultTreeLine = 135.0;
public static const float DefaultSnowLine = 240.0;

public static const uint VariantMeadow = 0u;
public static const uint VariantSoil = 1u;
public static const uint VariantRock = 2u;
public static const uint VariantForestFloor = 3u;
public static const uint VariantFurrowedBark = 4u;
public static const uint VariantPaperyBark = 5u;
public static const uint VariantPlatedBark = 6u;
public static const uint VariantTextured = 7u;

public static const uint MaterialFlagPresent = 1u << 0u;
public static const uint MaterialFlagPaintable = 1u << 1u;

static const uint EmptyChunkSlot = 0xFFFFFFFFu;
static const uint ChunkWords = 2304u;
static const uint ChunkSurfaceOffsetWords = 1024u;
static const uint ChunkClearingOffsetWords = 2048u;

public struct SurfaceMaterialGpu
{
    public float4 LowColorRoughness;
    public float4 HighColorGrass;
    public float4 AccentColorTrees;
    public float  SnowResponse;
    public uint   Variant;
    public uint   Flags;
    public float  Extra0;
    public float  Scale;
    public float  WarpStrength;
    public float  DisplacementHeight;
    public float  NormalIntensity;
    public uint   NoiseOctaves;
    public float  UnderstoryWeight;
    public uint   HeightTexIdx;
    public float  Extra2;
    public float4 SecondaryColorRoughnessHigh;
    public uint   AlbedoTexIdx;
    public uint   NormalTexIdx;
    public uint   OrmTexIdx;
    public float  TileMeters;
};

public uint levelGenerator(StructuredBuffer<uint> levelData) { return levelData[0]; }
public uint levelOutside(StructuredBuffer<uint> levelData) { return levelData[1]; }
public bool levelHasBounds(StructuredBuffer<uint> levelData) { return levelData[2] != 0u; }
public uint levelChunkCount(StructuredBuffer<uint> levelData) { return levelData[3]; }
public bool levelIsVoidOutside(StructuredBuffer<uint> levelData) { return levelData[2] != 0u && levelData[1] == LevelOutsideVoid; }

public float levelTreeLine(StructuredBuffer<uint> levelData) { return asfloat(levelData[16]); }
public float levelSnowLine(StructuredBuffer<uint> levelData) { return asfloat(levelData[17]); }

// --- Measured ground (RealGround.cs) ---

public bool levelHasRealGround(StructuredBuffer<uint> levelData) { return levelData[18] != 0u; }
public float levelRealGroundLift(StructuredBuffer<uint> levelData) { return asfloat(levelData[32]); }

// 1 inside the measured rectangle, falling to 0 across its margin.
public float levelRealGroundWeight(StructuredBuffer<uint> levelData, float2 p)
{
    float2 innerMin = float2(asfloat(levelData[24]), asfloat(levelData[25]));
    float2 innerMax = float2(asfloat(levelData[26]), asfloat(levelData[27]));
    float2 beyond = max(max(innerMin - p, p - innerMax), 0.0);
    if (all(beyond == 0.0)) return 1.0;
    float t = min(length(beyond) / asfloat(levelData[29]), 1.0);
    return 1.0 - t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
}

uint realGroundSample(StructuredBuffer<uint> levelData, int2 at, int2 size)
{
    at = clamp(at, 0, size - 1);
    return levelData[levelData[18] + uint(at.y * size.x + at.x)];
}

float4 splineWeights(float t)
{
    float s = 1.0 - t;
    return float4(s * s * s, (3.0 * t - 6.0) * t * t + 4.0, (3.0 * s - 6.0) * s * s + 4.0, t * t * t) * (1.0 / 6.0);
}

float4 splineSlopes(float t)
{
    float s = 1.0 - t;
    return float4(-0.5 * s * s, (1.5 * t - 2.0) * t, (2.0 - 1.5 * s) * s, 0.5 * t * t);
}

// The measured height and how steep it is there, as rise over run. Matches RealGround.HeightAt.
public float levelRealGroundHeight(StructuredBuffer<uint> levelData, float2 p, out float slope)
{
    int2 size = int2(levelData[19], levelData[20]);
    float2 g = (p - float2(asfloat(levelData[22]), asfloat(levelData[23]))) * asfloat(levelData[28]);
    float2 cell = floor(g);
    float2 f = g - cell;
    int2 at = int2(cell);
    float4 wx = splineWeights(f.x), wz = splineWeights(f.y);
    float4 dx = splineSlopes(f.x), dz = splineSlopes(f.y);

    int middle = int(realGroundSample(levelData, at, size) & 0xFFFFu);
    float h = 0.0;
    float2 grad = float2(0.0);
    [unroll]
    for (int j = 0; j < 4; j++)
    {
        int4 row;
        [unroll]
        for (int i = 0; i < 4; i++)
            row[i] = int(realGroundSample(levelData, at + int2(i - 1, j - 1), size) & 0xFFFFu) - middle;
        float across = dot(float4(row), wx);
        h += across * wz[j];
        grad += float2(dot(float4(row), dx) * wz[j], across * dz[j]);
    }
    float heightStep = asfloat(levelData[31]);
    slope = length(grad) * heightStep * asfloat(levelData[28]);
    return asfloat(levelData[30]) + float(middle) * heightStep + h * heightStep;
}

float realForestCell(StructuredBuffer<uint> levelData, int2 at, int2 size)
{
    return float((realGroundSample(levelData, at >> 2, size) >> uint(16 + (at.y & 3) * 4 + (at.x & 3))) & 1u);
}

// x = measured forest cover (0 to 1), y = how much it counts against the generator's.
public float2 levelRealForest(StructuredBuffer<uint> levelData, float2 p)
{
    if (levelData[18] == 0u || levelData[21] == 0u) return float2(0.0);
    float weight = levelRealGroundWeight(levelData, p);
    if (weight <= 0.0) return float2(0.0);
    int2 size = int2(levelData[19], levelData[20]);
    // A sample's high 16 bits are the 4 by 4 forest cells up to the next one.
    float2 g = (p - float2(asfloat(levelData[22]), asfloat(levelData[23]))) * asfloat(levelData[28]) * 4.0 - 0.5;
    float2 cell = floor(g);
    float2 f = g - cell;
    int2 at = int2(cell);
    float4 c = float4(realForestCell(levelData, at, size), realForestCell(levelData, at + int2(1, 0), size),
        realForestCell(levelData, at + int2(0, 1), size), realForestCell(levelData, at + int2(1, 1), size));
    return float2(lerp(lerp(c.x, c.y, f.x), lerp(c.z, c.w, f.x), f.y), weight);
}

public float4 levelWorldBounds(StructuredBuffer<uint> levelData)
{
    return float4(
        float(asint(levelData[4]) * 32),
        float(asint(levelData[5]) * 32),
        float(asint(levelData[6]) * 32),
        float(asint(levelData[7]) * 32));
}

public bool levelPointOutsideVoid(StructuredBuffer<uint> levelData, float2 p)
{
    if (!levelIsVoidOutside(levelData)) return false;
    float4 b = levelWorldBounds(levelData);
    return p.x < b.x || p.x > b.z || p.y < b.y || p.y > b.w;
}

// How far a sample is from the edge of a clearing along a spline: below 128 inside it.
float clearingSample(StructuredBuffer<uint> levelData, int ix, int iz)
{
    uint slot = levelLookupChunkSlot(levelData, floorDiv32(ix), floorDiv32(iz));
    if (slot == EmptyChunkSlot) return 255.0;
    uint at = (uint(iz & 31) << 5u) + uint(ix & 31);
    uint word = levelData[levelData[10] + slot * ChunkWords + ChunkClearingOffsetWords + (at >> 2u)];
    return float((word >> ((at & 3u) * 8u)) & 0xFFu);
}

// Matches Level.IsClearedAlongSpline.
bool levelIsCleared(StructuredBuffer<uint> levelData, float2 p)
{
    float2 at = floor(p);
    float2 f = p - at;
    int ix = int(at.x), iz = int(at.y);
    float top = lerp(clearingSample(levelData, ix, iz), clearingSample(levelData, ix + 1, iz), f.x);
    float bottom = lerp(clearingSample(levelData, ix, iz + 1), clearingSample(levelData, ix + 1, iz + 1), f.x);
    return lerp(top, bottom, f.y) < 128.0;
}

public bool levelIsVegetationExcluded(StructuredBuffer<uint> levelData, float2 p)
{
    if (levelData[33] != 0u && levelIsCleared(levelData, p)) return true;
    uint count = levelData[13];
    if (count == 0u) return false;
    uint baseWord = levelData[12];
    for (uint i = 0u; i < count; i++)
    {
        uint w = baseWord + i * 8u;
        float cx = asfloat(levelData[w + 0u]);
        float cz = asfloat(levelData[w + 1u]);
        float hx = asfloat(levelData[w + 2u]);
        float hz = asfloat(levelData[w + 3u]);
        float c  = asfloat(levelData[w + 4u]);
        float s  = asfloat(levelData[w + 5u]);
        float dx = p.x - cx;
        float dz = p.y - cz;
        float lx = dx * c + dz * s;
        float lz = -dx * s + dz * c;
        if (abs(lx) <= hx && abs(lz) <= hz)
            return true;
    }
    return false;
}

// Finds the height of the highest water at a point. With a margin it blends the heights of all water within that many
// metres instead, and gives the distance to the nearest. WaterGpuGrid has to know of the largest margin.
public bool levelSampleWaterNear(StructuredBuffer<uint> levelData, float2 p, float margin, out float waterY, out float distance)
{
    waterY = -1e9;
    distance = margin;
    if (levelData[15] == 0u) return false;
    uint boxes = levelData[39];
    float sum = 0.0;
    float total = 0.0;

    // The boxes in this cell of the grid, then the oceans, which come first among the boxes.
    uint first = 0u, last = 0u;
    uint side = levelData[37];
    float2 cell = floor((p - float2(asfloat(levelData[34]), asfloat(levelData[35]))) * asfloat(levelData[36]));
    if (all(cell >= 0.0) && all(cell < float(side)))
    {
        uint starts = levelData[14] + uint(cell.y) * side + uint(cell.x);
        first = levelData[starts];
        last = levelData[starts + 1u];
    }
    uint lists = levelData[14] + side * side + 1u;
    uint oceans = levelData[38];
    uint count = last - first + oceans;
    for (uint i = 0u; i < count; i++)
    {
        uint w = boxes + 8u * (i < oceans ? i : levelData[lists + first + i - oceans]);
        float elev = asfloat(levelData[w + 6u]);
        float d = 0.0;
        if (i >= oceans)
        {
            float2 o = p - float2(asfloat(levelData[w]), asfloat(levelData[w + 1u]));
            float c = asfloat(levelData[w + 4u]);
            float s = asfloat(levelData[w + 5u]);
            d = max(max(abs(o.x * c + o.y * s) - asfloat(levelData[w + 2u]), abs(o.y * c - o.x * s) - asfloat(levelData[w + 3u])), 0.0);
            if (d > margin) continue;
        }
        waterY = max(waterY, elev);
        distance = min(distance, d);
        float near = 1.02 - d / max(margin, 1e-4);
        sum += near * near * elev;
        total += near * near;
    }
    if (margin > 0.0 && total > 0.0) waterY = sum / total;
    return waterY > -1e8;
}

public bool levelSampleWaterSurface(StructuredBuffer<uint> levelData, float2 p, out float waterY)
{
    float distance;
    return levelSampleWaterNear(levelData, p, 0.0, waterY, distance);
}

public float2 levelClampWorldForVoid(StructuredBuffer<uint> levelData, float2 p)
{
    if (!levelIsVoidOutside(levelData)) return p;
    float4 b = levelWorldBounds(levelData);
    return clamp(p, b.xy, b.zw);
}

int floorDiv32(int v)
{
    return v >> 5;
}

int2 clampSampleCoordForVoid(StructuredBuffer<uint> levelData, int2 ic)
{
    if (!levelIsVoidOutside(levelData)) return ic;
    int2 minC = int2(asint(levelData[4]) * 32, asint(levelData[5]) * 32);
    int2 maxC = int2(asint(levelData[6]) * 32 - 1, asint(levelData[7]) * 32 - 1);
    return clamp(ic, minC, maxC);
}

uint hashChunkCoord(int cx, int cz)
{
    uint h = uint(cx) * 374761393u + uint(cz) * 668265263u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    return h ^ (h >> 16u);
}

public uint levelLookupChunkSlot(StructuredBuffer<uint> levelData, int cx, int cz)
{
    if (levelData[3] == 0u) return EmptyChunkSlot;
    uint mask = levelData[8];
    uint hashBase = levelData[9];
    uint bucket = hashChunkCoord(cx, cz) & mask;
    uint ux = asuint(cx);
    uint uz = asuint(cz);

    // Load factor <= 0.5 guarantees short linear probe chains.
    for (uint probe = 0u; probe <= mask; probe++)
    {
        uint entryBase = hashBase + bucket * 4u;
        uint slot = levelData[entryBase + 2u];
        if (slot == EmptyChunkSlot)
            return EmptyChunkSlot;
        if (levelData[entryBase + 0u] == ux && levelData[entryBase + 1u] == uz)
            return slot;
        bucket = (bucket + 1u) & mask;
    }
    return EmptyChunkSlot;
}

public float levelSampleHeightDeltaGrid(StructuredBuffer<uint> levelData, int ix, int iz)
{
    if (levelData[3] == 0u) return 0.0;
    int2 ic = clampSampleCoordForVoid(levelData, int2(ix, iz));
    int cx = floorDiv32(ic.x);
    int cz = floorDiv32(ic.y);
    uint slot = levelLookupChunkSlot(levelData, cx, cz);
    if (slot == EmptyChunkSlot) return 0.0;
    uint lx = uint(ic.x & 31);
    uint lz = uint(ic.y & 31);
    uint dataBase = levelData[10] + slot * ChunkWords;
    return asfloat(levelData[dataBase + (lz << 5u) + lx]);
}

public float levelSampleHeightDelta(StructuredBuffer<uint> levelData, float2 p)
{
    if (levelData[3] == 0u) return 0.0;
    float2 cp = levelClampWorldForVoid(levelData, p);
    float fx0 = floor(cp.x);
    float fz0 = floor(cp.y);
    int ix = int(fx0);
    int iz = int(fz0);
    float fx = cp.x - fx0;
    float fz = cp.y - fz0;
    if (fx == 0.0 && fz == 0.0)
        return levelSampleHeightDeltaGrid(levelData, ix, iz);

    float d00 = levelSampleHeightDeltaGrid(levelData, ix, iz);
    float d10 = levelSampleHeightDeltaGrid(levelData, ix + 1, iz);
    float d01 = levelSampleHeightDeltaGrid(levelData, ix, iz + 1);
    float d11 = levelSampleHeightDeltaGrid(levelData, ix + 1, iz + 1);
    float top = lerp(d00, d10, fx);
    float bot = lerp(d01, d11, fx);
    return lerp(top, bot, fz);
}

public uint levelSampleSurfacePackedGrid(StructuredBuffer<uint> levelData, int ix, int iz)
{
    if (levelData[3] == 0u) return 0u;
    int2 ic = clampSampleCoordForVoid(levelData, int2(ix, iz));
    int cx = floorDiv32(ic.x);
    int cz = floorDiv32(ic.y);
    uint slot = levelLookupChunkSlot(levelData, cx, cz);
    if (slot == EmptyChunkSlot) return 0u;
    uint lx = uint(ic.x & 31);
    uint lz = uint(ic.y & 31);
    uint dataBase = levelData[10] + slot * ChunkWords + ChunkSurfaceOffsetWords;
    return levelData[dataBase + (lz << 5u) + lx];
}

public float4 unpackSurfaceRgba(uint packed)
{
    return float4(
        float(packed & 0xFFu),
        float((packed >> 8u) & 0xFFu),
        float((packed >> 16u) & 0xFFu),
        float((packed >> 24u) & 0xFFu)) * (1.0 / 255.0);
}

void accumulateSurfaceTap(
    uint packed,
    float tapWeight,
    StructuredBuffer<SurfaceMaterialGpu> materials,
    inout float wSum,
    inout float gSum,
    inout float tSum,
    inout float rSum)
{
    if (packed == 0u || tapWeight <= 0.0) return;
    uint cover = (packed >> 24u) & 0xFFu;
    if (cover == 0u) return;

    uint matA = packed & 0xFFu;
    uint matB = (packed >> 8u) & 0xFFu;
    uint blendB = (packed >> 16u) & 0xFFu;

    float coverF = float(cover) * (1.0 / 255.0);
    float bF = float(blendB) * (1.0 / 255.0);
    float w = tapWeight * coverF;
    float wA = w * (1.0 - bF);
    float wB = w * bF;
    wSum += w;

    if (wA > 0.0)
    {
        SurfaceMaterialGpu a = materials[matA];
        if ((a.Flags & MaterialFlagPresent) != 0u)
        {
            gSum += wA * a.HighColorGrass.w;
            tSum += wA * a.AccentColorTrees.w;
            if (a.Variant == VariantRock) rSum += wA;
        }
    }
    if (wB > 0.0)
    {
        SurfaceMaterialGpu b = materials[matB];
        if ((b.Flags & MaterialFlagPresent) != 0u)
        {
            gSum += wB * b.HighColorGrass.w;
            tSum += wB * b.AccentColorTrees.w;
            if (b.Variant == VariantRock) rSum += wB;
        }
    }
}

public void levelSampleSurfaceResponse(
    StructuredBuffer<uint> levelData,
    StructuredBuffer<SurfaceMaterialGpu> materials,
    float2 p,
    out float paintWeight,
    out float avgGrass,
    out float avgTrees,
    out float avgRock)
{
    paintWeight = 0.0;
    avgGrass = 0.0;
    avgTrees = 0.0;
    avgRock = 0.0;
    if (levelData[3] == 0u) return;

    float2 cp = levelClampWorldForVoid(levelData, p);
    float fx0 = floor(cp.x);
    float fz0 = floor(cp.y);
    int ix = int(fx0);
    int iz = int(fz0);
    float fx = cp.x - fx0;
    float fz = cp.y - fz0;

    uint s00 = levelSampleSurfacePackedGrid(levelData, ix, iz);
    uint s10 = fx > 0.0 ? levelSampleSurfacePackedGrid(levelData, ix + 1, iz) : 0u;
    uint s01 = fz > 0.0 ? levelSampleSurfacePackedGrid(levelData, ix, iz + 1) : 0u;
    uint s11 = (fx > 0.0 && fz > 0.0) ? levelSampleSurfacePackedGrid(levelData, ix + 1, iz + 1) : 0u;
    if ((s00 | s10 | s01 | s11) == 0u) return;

    float wSum = 0.0, gSum = 0.0, tSum = 0.0, rSum = 0.0;
    accumulateSurfaceTap(s00, (1.0 - fx) * (1.0 - fz), materials, wSum, gSum, tSum, rSum);
    if (fx > 0.0) accumulateSurfaceTap(s10, fx * (1.0 - fz), materials, wSum, gSum, tSum, rSum);
    if (fz > 0.0) accumulateSurfaceTap(s01, (1.0 - fx) * fz, materials, wSum, gSum, tSum, rSum);
    if (fx > 0.0 && fz > 0.0) accumulateSurfaceTap(s11, fx * fz, materials, wSum, gSum, tSum, rSum);

    if (wSum <= 0.0) return;
    paintWeight = saturate(wSum);
    float inv = 1.0 / wSum;
    avgGrass = gSum * inv;
    avgTrees = tSum * inv;
    avgRock = rSum * inv;
}
