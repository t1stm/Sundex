// Nested GPU clipmap terrain — Depth & Shadow Cascade pass.
// Each mesh workgroup emits an 8x8 quad tile (81 verts, 128 tris) with exact CDLOD morphing
// onto Level L+1's b-c diagonal grid edges (zero T-junction cracks, zero vertex pops).
import sundex;
import r3d_common;
import world_terrain;
import level_data;
import terrain_paint;
#ifdef VIS_IDS
import vis_work;
#endif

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
#ifdef VIS_IDS
    nointerpolation uint Tile : TEXCOORD0;
#elif !defined(DEPTH_ONLY)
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
#if defined(VIS_IDS) || defined(DEPTH_ONLY)
        const bool needNormal = false;
#else
        const bool needNormal = true;
#endif
        v = groundVertex(HeightAtlas, SurfaceMaterials, tileOrigin, uint2(lx, lz), step, level, ringOrigin, halfExtent,
            (DrawInfo.LevelFlags & LevelFlagVoidOutside) != 0u, DrawInfo.LevelBounds, DrawInfo.Relief, needNormal);
    }
    float3 worldPos = v.Position;
    // The relief lies below the ground that casts shadows on it.
    if (Push.Cascade != NoCascade) worldPos.y -= DrawInfo.Relief.Depth;

    TerrainDepthVertex o;
    o.Pos = CurrentClip(worldPos);
#ifdef VIS_IDS
    // The ground's own grid has steps of a metre at least.
    o.Tile = Push.FirstBatch + group | (step < 1.0 ? VisTerrainRelief : 0u);
#elif !defined(DEPTH_ONLY)
    o.Normal = v.Normal;
    o.WorldPos = worldPos;
    o.Level = level;
    o.Morph = v.Morph;
#endif
    return o;
}

#ifdef VIS_IDS
struct TerrainPrimitive
{
    uint Triangle : SV_PrimitiveID; // among those of its tile
};
#endif

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<TerrainDepthVertex, 81> verts,
#ifdef VIS_IDS
    OutputPrimitives<TerrainPrimitive, 128> prims,
#endif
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

    // terrain_vis_shade finds a triangle's vertices the same way.
    uint quad = gtid >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    uint a = qz * TileVertsSide + qx;
    uint b = a + 1u;
    uint c = a + TileVertsSide;
    uint d = c + 1u;
    // Counter-clockwise seen from above, split along b-c diagonal.
    tris[gtid] = (gtid & 1u) == 0u ? uint3(c, d, b) : uint3(c, b, a);
#ifdef VIS_IDS
    prims[gtid].Triangle = gtid;
#endif
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
TerrainDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return terrainVertex(group, vertex);
}

#ifdef VIS_IDS
[shader("fragment")]
uint2 fragmentMain(TerrainDepthVertex i
#ifdef NO_MESH
    , uint triangle : SV_PrimitiveID
#endif
    ) : SV_Target0
{
#ifndef NO_MESH
    uint triangle = MeshPrimitive();
#endif
    return uint2(VisTerrain << 28u | i.Tile, triangle);
}
#elif defined(DEPTH_ONLY)
[shader("fragment")]
void fragmentMain(TerrainDepthVertex i)
{
}
#else
[shader("fragment")]
float4 fragmentMain(TerrainDepthVertex i) : SV_Target0
{
    return groundNormalRoughness(SurfaceMaterials, i.WorldPos, normalize(i.Normal), i.Level, i.Morph, ddx(i.WorldPos), ddy(i.WorldPos),
        DrawInfo.Season, DrawInfo.SnowLine, (DrawInfo.LevelFlags & LevelFlagHasGroundEdits) != 0u);
}
#endif
