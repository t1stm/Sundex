// Nested GPU clipmap terrain — Depth & Shadow Cascade pass.
// Each mesh workgroup emits an 8x8 quad tile (81 verts, 128 tris) with exact CDLOD morphing
// onto Level L+1's b-c diagonal grid edges (zero T-junction cracks, zero vertex pops).
import sundex;
import r3d_common;
import world_terrain;
import level_data;
import seasons;
import terrain_paint;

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
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;
[[vk::binding(30, 0)]] StructuredBuffer<BakedGroundVertex> Baked;

struct TerrainDepthVertex
{
    float4 Pos : SV_Position;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD0;
    float3 WorldPos : TEXCOORD1;
    nointerpolation uint Level : TEXCOORD2;
    float Morph : TEXCOORD3;
#endif
};

static const uint TileCells = 8u;
static const uint TileVertsSide = 9u;

TerrainDepthVertex terrainVertex(uint group, uint lane)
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
    uint baked = bakedTile(tile.ringOriginExtent);
    if (baked != 0u)
    {
        BakedGroundVertex b = Baked[(baked - 1u) * 81u + lane];
        v.Position = b.Position;
        v.Normal = DecodeOctahedral(b.Normal);
        v.Morph = float(b.Rest >> 24u) / 255.0;
    }
    else
    {
        v = groundVertex(HeightAtlas, SurfaceMaterials, tileOrigin, uint2(lx, lz), step, level, ringOrigin, halfExtent,
            (DrawInfo.LevelFlags & LevelFlagVoidOutside) != 0u, DrawInfo.LevelBounds, DrawInfo.Relief);
    }
    float3 worldPos = v.Position;
    // The relief lies below the ground that casts shadows on it.
    if (Push.Cascade != NoCascade) worldPos.y -= DrawInfo.Relief.Depth;

    TerrainDepthVertex o;
    o.Pos = CurrentClip(worldPos);
#ifndef DEPTH_ONLY
    o.Normal = v.Normal;
    o.WorldPos = worldPos;
    o.Level = level;
    o.Morph = v.Morph;
#endif
    return o;
}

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
    if (gtid < 81u) verts[gtid] = terrainVertex(localIdx, gtid);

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

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
TerrainDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return terrainVertex(group, vertex);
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
    // The final gather lights the ground by this, as far as it reaches.
    float3 dx = ddx(i.WorldPos), dy = ddy(i.WorldPos);
    float3 geometric = n;
    if (length(i.WorldPos - Frame.CameraPosNear.xyz) < Frame.RtFgFadeEnd)
        n = paintedNormal(SurfaceMaterials, paintAt(i.WorldPos, i.Level, i.Morph), i.WorldPos, dx, dy, n);
    float snowCover = seasonGroundSnowCover(DrawInfo.Season, i.WorldPos.y, geometric.y, 0.0, 0.5, DrawInfo.SnowLine);
    n = normalize(lerp(n, geometric, 0.75 * snowCover));
    return float4(n, lerp(0.90, 0.65, snowCover));
}
#endif
