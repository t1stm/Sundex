// Nested GPU clipmap terrain — Depth & Shadow Cascade pass.
// Each mesh workgroup emits an 8x8 quad tile (81 verts, 128 tris) with exact CDLOD morphing
// onto Level L+1's b-c diagonal grid edges (zero T-junction cracks, zero vertex pops).
import sundex;
import r3d_common;
import world_terrain;
import level_data;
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
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;

struct TerrainDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
    float3 WorldPos : TEXCOORD1;
#endif
};

static const uint TileCells = 8u;
static const uint TileVertsSide = 9u;

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<TerrainDepthVertex, 81> verts,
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
        float3 worldPos = float3(worldXZ.x, h, worldXZ.y);

        float4x4 vp = Push.Cascade == NoCascade
            ? View.ViewProjection
            : Frame.CascadeVP[min(Push.Cascade, 3u)];

        TerrainDepthVertex o;
        o.Pos = mul(float4(worldPos, 1.0), vp);
#ifndef DEPTH_ONLY
        float3 n = float3(0.0, 1.0, 0.0);
        if (Push.Cascade == NoCascade)
        {
            float3 nFine = sampleClipmapNormal(HeightAtlas, worldXZ, level);
            n = nFine;
            if (morph > 0.001 && level < ClipmapLevels - 1u)
            {
                float3 nCoarse = sampleClipmapNormal(HeightAtlas, worldXZ, level + 1u);
                n = normalize(lerp(nFine, nCoarse, morph));
            }
        }
        o.Normal = n;
        o.WorldPos = worldPos;
#endif
        verts[gtid] = o;
    }

    uint quad = gtid >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    uint a = qz * TileVertsSide + qx;
    uint b = a + 1u;
    uint c = a + TileVertsSide;
    uint d = c + 1u;
    // Counter-clockwise seen from above, split along b-c diagonal.
    tris[gtid] = (gtid & 1u) == 0u ? uint3(c, d, b) : uint3(c, b, a);
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(TerrainDepthVertex i)
{
}
#else
[shader("fragment")]
float4 fragmentMain(TerrainDepthVertex i) : SV_Target0
{
    float3 n = normalize(i.Normal);
    float snowCover = seasonGroundSnowCover(DrawInfo.Season, i.WorldPos.y, n.y, 0.0, 0.5);
    return float4(n, lerp(0.90, 0.65, snowCover));
}
#endif
