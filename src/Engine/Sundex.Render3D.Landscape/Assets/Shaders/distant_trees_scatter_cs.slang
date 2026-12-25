// GPU procedural distant tree scatter & compaction compute pass (440 m .. 3,800 m).
// Finds which trees grow in the tiles that came into view and keeps that in Placed. Then, each time the camera moves,
// evaluates scatterTree once per candidate cell (64 candidates/tile), compacts alive billboards
// into a dense survivor buffer, and populates indirect mesh draw arguments for both Depth and Forward.
import distant_tree_scatter;
import level_data;

[[vk::binding(10, 0)]] StructuredBuffer<DistantTreeTileGpu> Tiles;
[[vk::binding(11, 0)]] ConstantBuffer<DistantTreeUniforms> DrawInfo;
[[vk::binding(12, 0)]] RWStructuredBuffer<DistantTreeSurvivorGpu> Survivors;
[[vk::binding(13, 0)]] RWStructuredBuffer<uint> IndirectArgs; // [groupCountX, groupCountY, groupCountZ, survivorCount]
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(17, 0)]] Sampler2DArray SplatAtlas;
[[vk::binding(21, 0)]] StructuredBuffer<uint> LevelData;
[[vk::binding(22, 0)]] StructuredBuffer<SurfaceMaterialGpu> SurfaceMaterials;

[[vk::binding(14, 0)]] RWStructuredBuffer<uint> Placed; // placeTree's results, 64 per tile
[[vk::push_constant]] ConstantBuffer<uint> FirstTile;

// The pipeline for tiles whose trees are in Placed.
[SpecializationConstant] const bool ReadPlaced = false;
static const int PlacedTiles = 64; // per side, as in GpuDistantTrees

groupshared DistantTreeSurvivorGpu sSurvivors[64];
groupshared uint sAliveCount;
groupshared uint sBaseSlot;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint gtid : SV_GroupIndex)
{
    uint tileIdx = FirstTile + groupId.x;
    if (tileIdx >= DrawInfo.TileCount) return;

    if (gtid == 0u) sAliveCount = 0u;
    GroupMemoryBarrierWithGroupSync();

    DistantTreeTileGpu tile = Tiles[tileIdx];
    float2 tileOrigin = tile.originCellRing.xy;
    float cellSize = tile.originCellRing.z;
    uint ring = uint(tile.originCellRing.w + 0.5);
    float3 camPos = DrawInfo.CameraPos.xyz;

    int2 at = int2(round(tileOrigin / (cellSize * 8.0))) & (PlacedTiles - 1);
    uint slot = ((ring * PlacedTiles + at.y) * PlacedTiles + at.x) * 64u + gtid;
    uint placed;
    if (ReadPlaced) placed = Placed[slot];
    else
    {
        placed = placeTree(gtid, tileOrigin, cellSize, ring, camPos, DrawInfo, HeightAtlas, SplatAtlas, LevelData, SurfaceMaterials);
        Placed[slot] = placed;
    }
    ScatteredTree tree = scatterTree(placed, gtid, tileOrigin, cellSize, ring, camPos, DrawInfo, HeightAtlas);
    if (tree.Alive)
    {
        float2 toCamXZ = camPos.xz - tree.Base.xz;
        float toLen = max(length(toCamXZ), 1e-3);
        float2 toCam = toCamXZ / toLen;
        float2 rightXZ = float2(-toCam.y, toCam.x);

        uint localSlot;
        InterlockedAdd(sAliveCount, 1u, localSlot);
        DistantTreeSurvivorGpu rec;
        rec.BaseHeight = float4(tree.Base, tree.Height);
        rec.RightHalfWidth = float4(rightXZ, tree.HalfWidth, 0.0);
        rec.Meta = tree.Meta;
        sSurvivors[localSlot] = rec;
    }

    GroupMemoryBarrierWithGroupSync();

    uint aliveCount = sAliveCount;
    if (aliveCount == 0u) return;

    if (gtid == 0u)
    {
        uint oldCount;
        InterlockedAdd(IndirectArgs[3], aliveCount, oldCount);
        sBaseSlot = oldCount;
        uint newCount = min(oldCount + aliveCount, DrawInfo.MaxSurvivors);
        uint neededGroups = (newCount + 63u) >> 6u;
        InterlockedMax(IndirectArgs[0], neededGroups);
        if (oldCount == 0u)
        {
            IndirectArgs[1] = 1u;
            IndirectArgs[2] = 1u;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    if (gtid < aliveCount)
    {
        uint dst = sBaseSlot + gtid;
        if (dst < DrawInfo.MaxSurvivors)
            Survivors[dst] = sSurvivors[gtid];
    }
}
