import world_terrain;
import level_data;
import distant_tree_scatter;
import forest_crown;
import seasons;

struct ShadowPush
{
    float2 Origin;
    float2 Right;
    float2 Forward;
    float2 CameraXZ;
    float Step;
    float Slope;
    float Season;
    float TreeHandoff;
    int Seed;
    uint Features;
    uint LevelFlags;
    float TreeLine;
    float4 LevelBounds; // minX, minZ, maxX, maxZ
    uint FirstRow;
};

[[vk::push_constant]] ConstantBuffer<ShadowPush> Push;
[[vk::binding(1, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Horizon;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(17, 0)]] Sampler2DArray SplatAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

static const uint ThreadCount = 128u;
static const uint BlockSize = 8u;

struct HorizonPair
{
    float2 Terrain; // transformed height, upwind distance
    float3 Canopy;  // transformed height, upwind distance, opacity
};

groupshared HorizonPair Prefix[2][ThreadCount];
groupshared float4 RowOutput[ThreadCount * BlockSize];

HorizonPair emptyHorizon()
{
    HorizonPair p;
    p.Terrain = float2(-4096.0, 0.0);
    p.Canopy = float3(-4096.0, 0.0, 0.0);
    return p;
}

HorizonPair mergeHorizons(HorizonPair earlier, HorizonPair later)
{
    HorizonPair p;
    p.Terrain = later.Terrain.x > earlier.Terrain.x ? later.Terrain : earlier.Terrain;
    p.Canopy = later.Canopy.x > earlier.Canopy.x ? later.Canopy : earlier.Canopy;
    return p;
}

// The height and vista atlases cover the same world rectangle at each level.
bool resident(float2 p, uint level)
{
    float step = 0.5 * float(1u << level);
    float2 delta = p / step - floor(Push.CameraXZ / step);
    return all(delta >= -256.0) && all(delta <= 255.0);
}

HorizonPair sampleHorizon(float2 p, float s)
{
    if ((Push.LevelFlags & LevelFlagVoidOutside) != 0u
        && (p.x < Push.LevelBounds.x || p.x > Push.LevelBounds.z || p.y < Push.LevelBounds.y || p.y > Push.LevelBounds.w))
        return emptyHorizon();

    float2 delta = abs(p - Push.CameraXZ);
    // Keep at least one texel of room for bilinear taps at the toroidal boundary.
    uint level = uint(clamp(ceil(log2(max(delta.x, delta.y) + 32.0)) - 6.0, 3.0, 7.0));
    bool valid = resident(p, level);
    // Past the atlas, 16 km away, measured ground isn't looked up and casts no shadow.
    if (!valid && (Push.LevelFlags & LevelFlagRealGround) != 0u) return emptyHorizon();
    bool flatBase = (Push.LevelFlags & LevelFlagFlatBase) != 0u;
    float height = valid ? sampleClipmapHeight(HeightAtlas, p, level)
        : (flatBase ? 0.0 : evalWorldHeight(p, Push.Seed));
    HorizonPair result = emptyHorizon();
    result.Terrain = float2(height + s * Push.Slope, s);

    float distance = length(delta);
    float handoff = smoothstep(Push.TreeHandoff, Push.TreeHandoff + 40.0, distance)
        * (1.0 - smoothstep(3150.0, 3820.0, distance));
    if (handoff <= 0.0) return result;

    float density;
    if ((Push.Features & ForestEdges) != 0u)
        density = valid ? sampleVistaSurface(VistaAtlas, p, level).a
            : (flatBase ? 0.0 : evalVistaSurface(p, Push.Seed, ForestEdges).a);
    else if (valid)
        density = impostorSplatCoverage(sampleClipmapSplat(SplatAtlas, p, level));
    else
        density = flatBase ? 0.0
            : (evalWorldSurface(p, height, evalWorldNormal(p, 1.0, Push.Seed).y, Push.Seed) == SurfaceIdTree ? 1.0 : 0.0);

    float crown = smoothstep(0.08, 0.82, density);
    if (crown <= 0.0) return result;
    uint species = evalTreeSpecies(p, height, Push.Seed, -1.0, Push.TreeLine);
    float season = seasonEffective(Push.Season, species == 1u ? -0.18 : 0.0, 0.0);
    float leaves = seasonLeafScale(season, species, 0.0);
    float heightScale = lerp(0.55, 1.0, crown);
    float edge = edgeCrownWeight(species, density);
    float canopyHeight = impostorBaseHeight(species) * heightScale * (1.0 - edgeCrownLowering(species, edge));
    float opacity = crown * handoff * lerp(0.12, 0.92, leaves);
    // A fading crown must not replace a fully present upwind crown at full height.
    result.Canopy = float3(result.Terrain.x + canopyHeight * handoff, s, opacity);
    return result;
}

[shader("compute")]
[numthreads(128, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    uint row = Push.FirstRow + group.x;
    HorizonPair localExclusive[BlockSize];
    HorizonPair local = emptyHorizon();
    float2 rowOrigin = Push.Origin + Push.Right * ((float(row) + 0.5) * Push.Step);
    uint start = lane * BlockSize;
    [unroll]
    for (uint i = 0u; i < BlockSize; ++i)
    {
        float s = (float(start + i) + 0.5) * Push.Step;
        localExclusive[i] = local;
        local = mergeHorizons(local, sampleHorizon(rowOrigin + s * Push.Forward, s));
    }
    Prefix[0][lane] = local;
    GroupMemoryBarrierWithGroupSync();

    // Ping-pong the seven scan steps so each step needs a single group barrier.
    [unroll]
    for (uint stage = 0u; stage < 7u; ++stage)
    {
        uint offset = 1u << stage;
        uint src = stage & 1u;
        if (lane >= offset)
            local = mergeHorizons(Prefix[src][lane - offset], local);
        Prefix[src ^ 1u][lane] = local;
        GroupMemoryBarrierWithGroupSync();
    }

    HorizonPair rowPrefix = lane > 0u ? Prefix[1][lane - 1u] : emptyHorizon();
    float bias = Push.Step * Push.Slope * 0.5 + 0.25;
    [unroll]
    for (uint i = 0u; i < BlockSize; ++i)
    {
        float s = (float(start + i) + 0.5) * Push.Step;
        HorizonPair best = mergeHorizons(rowPrefix, localExclusive[i]);
        float width = max(0.5, (s - best.Terrain.y) * 0.00465);
        float terrainY = best.Terrain.x - s * Push.Slope - bias;
        float canopyY = best.Canopy.x - s * Push.Slope - bias;
        RowOutput[start + i] = float4(terrainY, width, canopyY, best.Canopy.z);
    }
    GroupMemoryBarrierWithGroupSync();

    // Transpose the thread-local blocks so adjacent lanes write adjacent texture columns.
    [unroll]
    for (uint i = 0u; i < BlockSize; ++i)
    {
        uint column = i * ThreadCount + lane;
        Horizon[uint2(column, row)] = RowOutput[column];
    }
}
