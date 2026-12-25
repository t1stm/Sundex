module distant_lighting;

import r3d_common;
import r3d_lighting;
import world_terrain;
import level_data;

static const uint LastLevel = ClipmapLevels - 1u;
static const float4 UnboundedLevel = float4(-1e9, -1e9, 1e9, 1e9);

bool outsideVoidBounds(float2 p, uint levelFlags, float4 levelBounds)
{
    return (levelFlags & LevelFlagVoidOutside) != 0u
        && (p.x < levelBounds.x || p.x > levelBounds.z || p.y < levelBounds.y || p.y > levelBounds.w);
}

float atlasInteriorWeight(float2 worldXZ, float texelSize, float halfSize)
{
    // Both atlases center their resident integer texels on floor(camera / texelSize).
    float2 delta = worldXZ / texelSize - floor(Frame.CameraPosNear.xz / texelSize);
    float2 edge = min(delta + halfSize, halfSize - 1.0 - delta);
    return smoothstep(1.0, 4.0, min(edge.x, edge.y));
}

float queryLevel(float2 worldXZ, float minLevel)
{
    float2 delta = abs(worldXZ - Frame.CameraPosNear.xz);
    // Start the level blend halfway to the finer atlas edge so moving origins cannot expose wrapped data.
    float residentLevel = log2(max(1.0, max(delta.x, delta.y) / 64.0));
    return clamp(max(residentLevel, minLevel), 0.0, float(LastLevel));
}

float coarsestHeight(Sampler2DArray heightAtlas, float2 worldXZ, int seed, uint levelFlags, float4 levelBounds)
{
    if (outsideVoidBounds(worldXZ, levelFlags, levelBounds)) return -4096.0;
    const float step = 0.5 * float(1u << LastLevel);
    float weight = atlasInteriorWeight(worldXZ, step, ClipmapTexSize * 0.5);
    if (weight >= 1.0) return sampleClipmapHeight(heightAtlas, worldXZ, LastLevel);
    // ponytail: measured ground isn't bound here, so past the atlas (16 km) it shades nothing.
    float analyticHeight = (levelFlags & LevelFlagRealGround) != 0u ? -4096.0 : (levelFlags & LevelFlagFlatBase) != 0u ? 0.0 : evalWorldHeight(worldXZ, seed);
    if (weight <= 0.0) return analyticHeight;
    return lerp(analyticHeight, sampleClipmapHeight(heightAtlas, worldXZ, LastLevel), weight);
}

float heightAtTap(Sampler2DArray heightAtlas, float2 worldXZ, float minLevel, int seed, uint levelFlags, float4 levelBounds)
{
    if (outsideVoidBounds(worldXZ, levelFlags, levelBounds)) return -4096.0;
    float level = queryLevel(worldXZ, minLevel);
    uint lo = uint(level);
    if (lo == LastLevel) return coarsestHeight(heightAtlas, worldXZ, seed, levelFlags, levelBounds);
    float step = 0.5 * float(1u << lo);
    float weight = (1.0 - smoothstep(0.0, 1.0, frac(level)))
        * atlasInteriorWeight(worldXZ, step, ClipmapTexSize * 0.5);
    if (weight >= 1.0) return sampleClipmapHeight(heightAtlas, worldXZ, lo);
    uint hi = lo + 1u;
    float coarse = hi == LastLevel ? coarsestHeight(heightAtlas, worldXZ, seed, levelFlags, levelBounds)
                                   : sampleClipmapHeight(heightAtlas, worldXZ, hi);
    if (weight <= 0.0) return coarse;
    return lerp(coarse, sampleClipmapHeight(heightAtlas, worldXZ, lo), weight);
}

float coarsestCoverage(Sampler2DArray vistaAtlas, float2 worldXZ, int seed, uint levelFlags, float4 levelBounds)
{
    if (outsideVoidBounds(worldXZ, levelFlags, levelBounds)) return 0.0;
    float weight = atlasInteriorWeight(worldXZ, float(1u << LastLevel), 128.0);
    if (weight >= 1.0) return sampleVistaSurface(vistaAtlas, worldXZ, LastLevel).a;
    float coverage = (levelFlags & (LevelFlagFlatBase | LevelFlagRealGround)) != 0u ? 0.0 : evalVistaSurface(worldXZ, seed, ForestEdges).a;
    if (weight <= 0.0) return coverage;
    return lerp(coverage, sampleVistaSurface(vistaAtlas, worldXZ, LastLevel).a, weight);
}

float coverageAtTap(Sampler2DArray vistaAtlas, float2 worldXZ, float minLevel, int seed, bool hasStandAtlas, uint levelFlags, float4 levelBounds)
{
    if (outsideVoidBounds(worldXZ, levelFlags, levelBounds)) return 0.0;
    if (!hasStandAtlas) return (levelFlags & (LevelFlagFlatBase | LevelFlagRealGround)) != 0u ? 0.0 : evalVistaSurface(worldXZ, seed, ForestEdges).a;
    float level = queryLevel(worldXZ, minLevel);
    uint lo = uint(level);
    if (lo == LastLevel) return coarsestCoverage(vistaAtlas, worldXZ, seed, levelFlags, levelBounds);
    float weight = (1.0 - smoothstep(0.0, 1.0, frac(level)))
        * atlasInteriorWeight(worldXZ, float(1u << lo), 128.0);
    if (weight >= 1.0) return sampleVistaSurface(vistaAtlas, worldXZ, lo).a;
    uint hi = lo + 1u;
    float coarse = hi == LastLevel ? coarsestCoverage(vistaAtlas, worldXZ, seed, levelFlags, levelBounds)
                                   : sampleVistaSurface(vistaAtlas, worldXZ, hi).a;
    if (weight <= 0.0) return coarse;
    return lerp(coarse, sampleVistaSurface(vistaAtlas, worldXZ, lo).a, weight);
}

float terrainSunVisibility(Sampler2DArray heightAtlas, float3 worldPos, float3 toSun, int seed, uint levelFlags, float4 levelBounds, float maxTerrainHeight)
{
    float horizontal = length(toSun.xz);
    if (toSun.y <= 0.0 || horizontal < 1e-3) return 1.0;
    float raySlope = toSun.y / horizontal;
    // Bound the march by the level's max terrain height (default 332 m) even at grazing sun elevations.
    float ceiling = max(332.0, maxTerrainHeight);
    float endDistance = min(8192.0, (ceiling - worldPos.y) / raySlope);
    float receiverLevel = queryLevel(worldPos.xz, 0.0);
    float tapDistance = max(8.0, exp2(receiverLevel) * 2.0);
    if (endDistance <= tapDistance) return 1.0;

    // This sparse horizon test targets broad ridges. A narrow blocker can fall between taps.
    const int tapCount = 9;
    float growth = pow(endDistance / tapDistance, 1.0 / float(tapCount - 1));
    float2 direction = toSun.xz / horizontal;
    float occlusion = 0.0;
    for (int tap = 0; tap < tapCount; tap++)
    {
        float2 tapXZ = worldPos.xz + direction * tapDistance;
        float spacing = tapDistance * (growth - 1.0);
        float minLevel = log2(max(1.0, spacing * 0.16));
        float height = heightAtTap(heightAtlas, tapXZ, minLevel, seed, levelFlags, levelBounds);
        float clearance = height - (worldPos.y + tapDistance * raySlope);
        float softness = 0.7 + tapDistance * 0.008 + exp2(receiverLevel) * 0.15;
        occlusion = max(occlusion, smoothstep(softness * 0.40, softness, clearance));
        if (occlusion >= 1.0) break;
        tapDistance *= growth;
    }
    return 1.0 - 0.94 * occlusion;
}

float canopySunVisibility(Sampler2DArray vistaAtlas, float3 worldPos, float3 toSun, int seed, bool hasStandAtlas, uint levelFlags, float4 levelBounds)
{
    if (toSun.y <= 0.0) return 1.0;
    const float averageCanopyHeight = 10.0;
    float2 offset = toSun.xz * (averageCanopyHeight / max(toSun.y, 0.1));
    float2 center = worldPos.xz + offset;
    float2 spread = float2(2.5, 1.5) + float2(-offset.y, offset.x) * 0.08;
    float centerCoverage = coverageAtTap(vistaAtlas, center, 1.0, seed, hasStandAtlas, levelFlags, levelBounds);
    float coverage = (centerCoverage * 2.0
        + coverageAtTap(vistaAtlas, center - spread, 1.0, seed, hasStandAtlas, levelFlags, levelBounds)
        + coverageAtTap(vistaAtlas, center + spread, 1.0, seed, hasStandAtlas, levelFlags, levelBounds)) * 0.25;
    return 1.0 - 0.68 * smoothstep(0.08, 0.84, coverage);
}

public float distantTerrainSun(Sampler2DArray heightAtlas, float3 worldPos, int seed,
    uint levelFlags = 0u, float4 levelBounds = UnboundedLevel, float maxTerrainHeight = 332.0)
{
    if (SimpleShading) return 1.0;
    float fallback = 1.0 - MacroSunCoverage(worldPos);
    if (fallback <= 0.0 || DistantSunWeight(worldPos) <= 0.0)
        return 1.0;
    return lerp(1.0, terrainSunVisibility(heightAtlas, worldPos, -normalize(Frame.SunDirIntensity.xyz), seed, levelFlags, levelBounds, maxTerrainHeight), fallback);
}

public float distantGroundSun(Sampler2DArray heightAtlas, Sampler2DArray vistaAtlas, float3 worldPos, int seed, uint vistaFeatures,
    uint levelFlags = 0u, float4 levelBounds = UnboundedLevel, float maxTerrainHeight = 332.0)
{
    if (SimpleShading) return 1.0;
    float fallback = 1.0 - MacroSunCoverage(worldPos);
    if (fallback <= 0.0 || DistantSunWeight(worldPos) <= 0.0)
        return 1.0;

    float3 toSun = -normalize(Frame.SunDirIntensity.xyz);
    float visibility = terrainSunVisibility(heightAtlas, worldPos, toSun, seed, levelFlags, levelBounds, maxTerrainHeight);
    visibility *= canopySunVisibility(vistaAtlas, worldPos, toSun, seed, (vistaFeatures & ForestEdges) != 0u, levelFlags, levelBounds);
    return lerp(1.0, visibility, fallback);
}

public float terrainSkyVisibility(Sampler2DArray heightAtlas, float3 worldPos, float3 terrainNormal, int seed,
    uint levelFlags = 0u, float4 levelBounds = UnboundedLevel)
{
    if (SimpleShading) return 1.0;
    float distance = length(worldPos.xz - Frame.CameraPosNear.xz);
    float amount = smoothstep(75.0, 150.0, distance);
    if (amount <= 0.0) return 1.0;

    float radius = lerp(38.0, 120.0, smoothstep(180.0, 1800.0, distance));
    float minLevel = log2(radius * 0.125);
    float2 offset = float2(radius, 0.0);
    float4 slopes = (float4(
        heightAtTap(heightAtlas, worldPos.xz + offset.xy, minLevel, seed, levelFlags, levelBounds),
        heightAtTap(heightAtlas, worldPos.xz - offset.xy, minLevel, seed, levelFlags, levelBounds),
        heightAtTap(heightAtlas, worldPos.xz + offset.yx, minLevel, seed, levelFlags, levelBounds),
        heightAtTap(heightAtlas, worldPos.xz - offset.yx, minLevel, seed, levelFlags, levelBounds)) - worldPos.y) / radius;
    float2 tangent = -terrainNormal.xz / max(terrainNormal.y, 0.25);
    float4 rises = slopes - float4(tangent.x, -tangent.x, tangent.y, -tangent.y);
    float4 blocked = smoothstep(0.04, 0.48, min(slopes, rises));
    return 1.0 - 0.42 * amount * dot(blocked, float4(0.25));
}
