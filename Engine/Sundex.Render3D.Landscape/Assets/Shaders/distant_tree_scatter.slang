module distant_tree_scatter;

import world_terrain;
import level_data;
import forest_crown;
import tree_common;
import seasons;

public struct DistantTreeTileGpu
{
    public float4 originCellRing; // xy = tile origin XZ, z = cellSize (9m or 20m), w = ringIndex (0 or 1)
};

public struct DistantTreeUniforms
{
    public uint TileCount;
    public int  Seed;
    public uint Features;
    public uint Samples;
    public TreeHandoffUniforms Handoff;
    public float4 SeasonParams; // x = Season, y = forest horizon in metres
    public float4 CameraPos;    // xyz = camera world position
    public uint MaxSurvivors;
    public uint BarkId0;
    public uint BarkId1;
    public uint BarkId2;
};

public struct DistantTreeSurvivorGpu
{
    public float4 BaseHeight;     // xyz = Base, w = Height
    public float4 RightHalfWidth; // xy = RightXZ (unit), z = HalfWidth, w = unused
    public float4 Meta;           // species, seedHash, stand coverage, mesh coverage
};

[[vk::binding(18, 0)]] StructuredBuffer<float> TreeArrivals;

public uint ImpostorSamples(float nearWeight, float2 position, uint samples)
{
    // Impostors give up the same samples that the mesh fade enables.
    return (0xFFFFFFFFu >> (32u - samples)) & ~OrderedTreeSamples(nearWeight, position, samples);
}

uint pickClipLevel(float2 worldXZ, float2 camXZ)
{
    float2 d = abs(worldXZ - camXZ);
    float m = max(d.x, d.y);
    if (m < 220.0) return 1u;
    if (m < 440.0) return 2u;
    if (m < 880.0) return 3u;
    if (m < 1760.0) return 4u;
    if (m < 3520.0) return 5u;
    return 6u;
}

public float impostorBaseHeight(uint species)
{
    return species == 2u ? 16.5 : (species == 1u ? 14.5 : 11.8);
}

public float impostorSplatCoverage(float4 splat)
{
    return smoothstep(0.38, 0.49, splat.a)
         * (1.0 - smoothstep(0.64, 0.78, splat.a))
         * smoothstep(0.62, 0.78, splat.r);
}

public float impostorCrownHeight(float uvHeight, uint species, float edge)
{
    float shift = edgeCrownLowering(species, edge) * 1.32;
    return (uvHeight + shift) / (1.0 + shift);
}

public float evalImpostorMask(float2 uv, uint species, float seedHash, float edge, float season, out bool isTrunk)
{
    float u = uv.x;
    float v = impostorCrownHeight(uv.y, species, edge);
    float trunkU = abs(u) * (1.0 + edgeCrownSpread(species, edge) * 0.70);
    isTrunk = false;

    float phase = seedHash * 6.2831853;
    float ruffle = 0.08 * sin(v * 19.0 + phase) + 0.05 * cos(u * 13.0 - v * 11.0 + phase * 1.7);
    float fineEdge = 0.045 * sin(v * 37.0 + u * 23.0 + phase * 2.3);

    if (species == 2u)
    {
        // Spruce: tiered conical spire with distinct bough notches (evergreen in all seasons).
        float trunk = (v < 0.14 && trunkU < 0.09) ? 1.0 : 0.0;
        if (trunk > 0.5) { isTrunk = true; return 1.0; }
        if (v < 0.08) return 0.0;
        float t = saturate((v - 0.08) / 0.92);
        float tier = 0.82 + 0.22 * sin(t * 25.0 + phase) * (1.0 - t * 0.45);
        float halfW = (1.0 - pow(t, 0.85)) * 0.92 * tier + ruffle * 0.6 + fineEdge;
        return abs(u) < halfW ? 1.0 : 0.0;
    }

    float speciesOffset = species == 1u ? -0.18 : 0.0;
    float effSeason = seasonEffective(season, speciesOffset, (seedHash - 0.5) * 2.0);
    float leafPres = seasonLeafScale(effSeason, species, 0.0);

    bool inCrown = false;
    if (species == 1u)
    {
        // Birch: slender airy flame/oval crown with taller pale trunk.
        float trunk = (v < 0.36 && trunkU < 0.065) ? 1.0 : 0.0;
        if (trunk > 0.5) { isTrunk = true; return 1.0; }
        if (v < 0.28) return 0.0;
        float cv = (v - 0.64) / 0.36;
        float r = length(float2(u * 1.18, cv));
        float asym = 0.07 * sin(atan2(cv, u) * 5.0 + phase) + fineEdge;
        inCrown = r < (0.86 + asym);
    }
    else
    {
        // Oak: broad multi-lobe gnarled dome.
        float trunk = (v < 0.34 && trunkU < 0.105) ? 1.0 : 0.0;
        if (trunk > 0.5) { isTrunk = true; return 1.0; }
        if (v < 0.24) return 0.0;
        float cv = (v - 0.60) / 0.38;
        float d0 = length(float2(u * 0.96, cv));
        float d1 = length(float2((u - 0.30) * 1.35, (cv + 0.12) * 1.25));
        float d2 = length(float2((u + 0.28) * 1.35, (cv + 0.08) * 1.25));
        float d = min(d0, min(d1, d2) + 0.14);
        inCrown = d < (0.88 + ruffle + fineEdge);
    }

    if (!inCrown) return 0.0;
    if (leafPres >= 0.98) return 1.0;

    // Sparse bare winter branch skeleton inside deciduous crowns when leaves have thinned or shed.
    float leaderW = lerp(species == 1u ? 0.045 : 0.068, 0.014, saturate((v - 0.28) / 0.62));
    bool leader = abs(u - 0.045 * sin(v * 13.0 + phase)) < leaderW && v < 0.86;
    float limbSlope = species == 1u ? 5.2 : 3.6;
    float limbPattern = abs(sin((v * 11.5 - abs(u) * limbSlope) + phase));
    float fineTwig = abs(sin(u * 29.0 + v * 23.0 + phase * 1.7) * cos(u * 17.0 - v * 31.0 - phase));
    bool bareBranch = leader || (limbPattern < 0.14 && abs(u) < (1.0 - v * 0.72) * 0.85)
                   || (fineTwig < 0.08 && v > 0.36 && v < 0.88);

    if (leafPres <= 0.02)
    {
        if (bareBranch) { isTrunk = true; return 1.0; }
        return 0.0;
    }

    float clump = 0.5 + 0.5 * sin(u * 14.0 + phase) * cos(v * 18.0 - phase * 1.3);
    if (clump < leafPres * 1.08) return 1.0;
    if (bareBranch) { isTrunk = true; return 1.0; }
    return 0.0;
}

public struct ScatteredTree
{
    public bool Alive;
    public float3 Base;
    public float Height;
    public float HalfWidth;
    public float4 Meta;
};

public ScatteredTree scatterTree(uint treeIdx, float2 tileOrigin, float cellSize, uint ring, float3 camPos,
    DistantTreeUniforms draw, Sampler2DArray heightAtlas, Sampler2DArray splatAtlas,
    StructuredBuffer<uint> levelData, StructuredBuffer<SurfaceMaterialGpu> materials)
{
    ScatteredTree result = (ScatteredTree)0;
    uint cx = treeIdx & 7u;
    uint cz = treeIdx >> 3u;

    int gx = int(round(tileOrigin.x / cellSize)) + int(cx);
    int gz = int(round(tileOrigin.y / cellSize)) + int(cz);
    int seed = draw.Seed;

    float h0 = worldHash(gx, gz, 110 + int(ring) * 17, seed);
    float h1 = worldHash(gx, gz, 111 + int(ring) * 17, seed);
    float h2 = worldHash(gx, gz, 112 + int(ring) * 17, seed);
    float h3 = worldHash(gx, gz, 113 + int(ring) * 17, seed);
    float h4 = worldHash(gx, gz, 114 + int(ring) * 17, seed);

    float2 treeXZ = tileOrigin + (float2(float(cx), float(cz)) + float2(0.14 + h0 * 0.72, 0.14 + h1 * 0.72)) * cellSize;
    if (levelPointOutsideVoid(levelData, treeXZ))
        return result;
    float dist = length(treeXZ - camPos.xz);

    float nearWeight = 0.0;
    float fade;
    if (ring == 0u)
    {
        float spatial = NearTreeSpatialWeight(treeXZ, camPos.xz, draw.Handoff.ResidentCoverage);
        nearWeight = round(spatial * TreeArrivalWeight(treeXZ, draw.Handoff, TreeArrivals) * 63.0) * (1.0 / 63.0);
        if (nearWeight >= 1.0) return result;
        float jOut = (h3 - 0.5) * 120.0;
        fade = 1.0 - smoothstep(1420.0 + jOut, 1580.0 + jOut, dist);
    }
    else
    {
        float jIn = (h2 - 0.5) * 120.0;
        float jOut = (h3 - 0.5) * 320.0;
        fade = smoothstep(1400.0 + jIn, 1560.0 + jIn, dist)
             * (1.0 - smoothstep(draw.SeasonParams.y - 670.0 + jOut, draw.SeasonParams.y + jOut, dist));
    }

    bool alive = fade > 0.04 && h2 < 0.92;
    uint clipLevel = pickClipLevel(treeXZ, camPos.xz);
    float treePresence = 0.0;
    float speciesDraw = -1.0;
    float speciesHeight = 0.0;
    if ((draw.Features & ForestEdges) != 0u)
    {
        // Placement uses the analytic field at the stable cell, independent of the camera's clipmap level.
        float spawn = worldHash(gx, gz, 42 + int(ring) * 17, seed);
        alive = fade > 0.04 && spawn < 0.85;
        if (alive)
        {
            treePresence = evalLevelVistaTreeCoverage(treeXZ, seed, spawn, levelData, materials, speciesHeight);
            alive = spawn < 0.85 * treePresence;
            speciesDraw = worldHash(gx, gz, 46 + int(ring) * 17, seed);
        }
    }
    else
    {
        float4 splat = alive ? sampleClipmapSplat(splatAtlas, treeXZ, clipLevel) : float4(0.0);
        treePresence = impostorSplatCoverage(splat);
        alive = alive && treePresence > 0.25;
    }

    float groundY = alive ? sampleClipmapHeight(heightAtlas, treeXZ, clipLevel) : 0.0;
    if ((draw.Features & ForestEdges) == 0u)
    {
        float maxGroundY = draw.SeasonParams.z > 0.0 ? draw.SeasonParams.z : 320.0;
        alive = alive && groundY < maxGroundY;
        speciesHeight = groundY;
    }
    if (!alive) return result;
    float waterY;
    if (levelSampleWaterSurface(levelData, treeXZ, waterY) && (waterY - groundY) > 0.05)
        return result;
    uint species = evalTreeSpecies(treeXZ, speciesHeight, seed, speciesDraw);
    float baseH = impostorBaseHeight(species);
    float baseHalfW = species == 2u ? 3.8 : (species == 1u ? 3.4 : 4.6);
    float ringScale = ring == 0u ? 1.18 : 1.72;
    float treeScale = (0.78 + h4 * 0.46) * lerp(0.72, 1.05, treePresence) * fade;
    if ((draw.Features & ForestEdges) != 0u)
        treeScale = (0.75 + h4 * 0.5) * lerp(0.55, 1.0, worldSmoothStep(0.10, 0.88, treePresence)) * fade;
    // Match the height distribution in World.SpawnTrees across the impostor handoff.
    float age = worldHash(gx, gz, 47 + int(ring) * 17, seed);
    treeScale *= age < 0.09 ? 0.54 : (age < 0.11 ? 0.72 : (age >= 0.94 ? 1.40 : 1.0));
    result.Alive = true;
    result.Base = float3(treeXZ.x, groundY - 0.85, treeXZ.y);
    result.Height = baseH * treeScale * lerp(1.0, 1.24, float(ring));
    result.HalfWidth = baseHalfW * treeScale * ringScale;
    result.HalfWidth *= 1.0 + edgeCrownSpread(species, edgeCrownWeight(species, treePresence)) * 0.80;
    result.Meta = float4(float(species), h4, treePresence, nearWeight);
    return result;
}
