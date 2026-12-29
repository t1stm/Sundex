// Shared structures, nested continuous-LOD tuft placement, multi-species archetypes, procedural ribs,
// distance-continuous AO/width/shading (zero discrete LOD pops), splat tapering, wind bending, and
// Jahrmann & Wimmer (2017) analytic Bezier length preservation.
module grass_common;

import r3d_common;
import wind_field;
import world_terrain;
import foliage_features;
import meadow_surface;
import seasons;

public static const float GrassPi = 3.14159265359;
public static const float GrassTwoPi = 6.28318530718;

// 16-byte aligned AoS grass patch descriptor (32 bytes).
// Top 4 bits of normalAndSeed.w (asuint) store the nested Bayer detail rank (0 = persistent base patch, 1..15 = detail).
public struct GrassPatch
{
    public float4 centerAndRadius; // xyz = patch center, w = patch radius
    public float4 normalAndSeed;   // xyz = terrain normal, as long as the grass is tall compared to a meadow's, w = packed (rank << 28) | (seed & 0x0FFFFFFF)
};

// 16-byte aligned draw uniforms (80 bytes).
// The buckets that grass_cull fills: LOD 0, LOD 1, LOD 2 and the far part of LOD 2. The counter buffer holds four values
// for each, its draw's group counts and the number of patches.
public static const uint GrassBuckets = 4u;
public static const uint GrassBucketCapacity = 65535u; // GpuGrass.BucketCapacity
public static const uint GrassVisBladeCapacity = 262144u; // GpuGrass.VisBladeCapacity (per bucket)
public uint GrassCount(uint bucket) { return bucket * 4u + 3u; }

public struct GrassDrawUniforms
{
    public uint vistaFeatures;
    public float patchPixelScale;
    public float minPatchPixels;
    public int terrainSeed;
    public float4 lodDistances; // inner/outer detail fade end, LOD2 fade start and cutoff
    public float4 bladeParams;  // x = baseHeight, y = baseWidth, z = flexibility, w = time
    public uint4  counts;       // x = bucket (chunk count in the proxy shaders), y = unused, z = lodLevel (0/1/2), w = vegetation feature flags
    public float4 seasonParams; // x = Season, y = 1 when an upscaler needs last frame's wind for motion vectors, z = patches per LOD2 mesh group, w = snow line
};

public struct GrassBlade
{
    public float3 P0;
    public float3 P1;
    public float3 P2;
    // Last frame's bent control points under last frame's wind, for motion vectors. Equal to P1/P2 unless asked for.
    public float3 prevP1;
    public float3 prevP2;
    public float3 side;
    public float3 groundNormal;
    public float  baseWidth;
    public float  height;
    public float  lushness;
    public float  bladeHash;
    public float  trample;
    public float  dryness;
    public float  clumpAo;
    public float  biome;
    public float  heightRatio;
    public float  camDist;
    public bool   alive;
};

// A blade as grass_blades stores it (64 bytes).
public struct PackedGrassBlade
{
    public float3 P0;
    public uint Side;
    public uint4 Bend;     // half floats: P1 and P2 from P0, base width, height
    public uint4 PrevBend; // half floats: last frame's P1 and P2 from P0, and the patch's budget and the blade's slot in it
    public uint Normal;
    public uint Look;      // lushness, hash, trample, dryness
    public uint Look2;     // clump occlusion and biome in 8 bits each, height ratio as a half float
    public uint Pad;
};

uint4 packHalves(float3 a, float3 b, float c, float d)
{
    return f32tof16(float4(a, b.x)) | (f32tof16(float4(b.yz, c, d)) << 16u);
}

void unpackHalves(uint4 packed, out float3 a, out float3 b, out float c, out float d)
{
    float4 low = f16tof32(packed & 0xFFFFu), high = f16tof32(packed >> 16u);
    a = low.xyz;
    b = float3(low.w, high.xy);
    c = high.z;
    d = high.w;
}

uint packBytes(float4 v)
{
    uint4 u = uint4(saturate(v) * 255.0 + 0.5);
    return u.x | (u.y << 8u) | (u.z << 16u) | (u.w << 24u);
}

public PackedGrassBlade PackGrassBlade(GrassBlade b, float budget, uint slot)
{
    PackedGrassBlade p;
    p.P0 = b.P0;
    p.Side = EncodeOctahedral(b.side);
    p.Bend = packHalves(b.P1 - b.P0, b.P2 - b.P0, b.baseWidth, b.height);
    p.PrevBend = packHalves(b.prevP1 - b.P0, b.prevP2 - b.P0, budget, float(slot));
    p.Normal = EncodeOctahedral(b.groundNormal);
    p.Look = packBytes(float4(b.lushness, b.bladeHash, b.trample, b.dryness));
    p.Look2 = (packBytes(float4(b.clumpAo, b.biome, 0.0, 0.0)) & 0xFFFFu) | (f32tof16(b.heightRatio) << 16u);
    p.Pad = 0u;
    return p;
}

public GrassBlade UnpackGrassBlade(PackedGrassBlade p, float3 camPos, out float budget, out uint slot)
{
    GrassBlade b;
    float3 toP1, toP2;
    float slotValue;
    b.alive = true;
    b.P0 = p.P0;
    b.side = DecodeOctahedral(p.Side);
    unpackHalves(p.Bend, toP1, toP2, b.baseWidth, b.height);
    b.P1 = b.P0 + toP1;
    b.P2 = b.P0 + toP2;
    unpackHalves(p.PrevBend, toP1, toP2, budget, slotValue);
    b.prevP1 = b.P0 + toP1;
    b.prevP2 = b.P0 + toP2;
    slot = uint(slotValue);
    b.groundNormal = DecodeOctahedral(p.Normal);
    b.lushness = float(p.Look & 255u) / 255.0;
    b.bladeHash = float((p.Look >> 8u) & 255u) / 255.0;
    b.trample = float((p.Look >> 16u) & 255u) / 255.0;
    b.dryness = float(p.Look >> 24u) / 255.0;
    b.clumpAo = float(p.Look2 & 255u) / 255.0;
    b.biome = float((p.Look2 >> 8u) & 255u) / 255.0;
    b.heightRatio = f16tof32(p.Look2 >> 16u);
    b.camDist = length(b.P0 - camPos);
    return b;
}

// Compact blade for visibility buffer grass shading (40 bytes = 10 uints, 1.6x smaller than PackedGrassBlade).
// Keeps sub-millimeter P0/P1/P2 precision and full 8-bit look attributes so thin blades match Forward+ pixel-for-pixel.
public struct CompactGrassBlade
{
    public uint PatchSlotBudget; // [15:0] patchIdx, [20:16] slot, [31:21] budget in [8..32]
    public uint OffsetXZ;        // dP0.xz from patch center: 2x snorm16 (±1.6m -> 0.05mm)
    public uint OffsetYSide;     // [15:0] dP0.y snorm16 (±4m -> 0.12mm), [31:16] sideYaw unorm16 (0.005 deg)
    public uint Bend0;           // snorm16x2(d1.x, d1.y) / (1.05 * height) -> 0.024mm precision
    public uint Bend1;           // snorm16x2(d1.z, d2.x) / (1.05 * height)
    public uint Bend2;           // snorm16x2(d2.y, d2.z) / (1.05 * height)
    public uint Bend3;           // half(baseWidth), half(height)
    public uint PrevTipDelta;    // half2(prevP2.x - P2.x, prevP2.z - P2.z) for upscaler wind motion (0 without upscaling)
    public uint Look;            // 8 bits each: lushness, bladeHash, trample, dryness
    public uint Look2;           // clumpAo, biome in 8 bits each, heightRatio as half
};

uint packBiasedSnorm(float v, uint bits)
{
    float maxQ = float((1u << (bits - 1u)) - 1u);
    return uint(clamp(round(v * maxQ), -maxQ, maxQ) + maxQ);
}

float unpackBiasedSnorm(uint raw, uint bits)
{
    float maxQ = float((1u << (bits - 1u)) - 1u);
    return (float(raw) - maxQ) / maxQ;
}

public CompactGrassBlade PackCompactGrassBlade(GrassBlade b, float3 patchCenter, uint patchIdx, float budget, uint slot)
{
    CompactGrassBlade c;
    uint budget11 = uint(clamp((budget - 8.0) * (2047.0 / 24.0), 0.0, 2047.0) + 0.5);
    c.PatchSlotBudget = (patchIdx & 0xFFFFu) | ((slot & 31u) << 16u) | (budget11 << 21u);

    float3 dP0 = b.P0 - patchCenter;
    c.OffsetXZ = packBiasedSnorm(dP0.x * (1.0 / 1.6), 16u) | (packBiasedSnorm(dP0.z * (1.0 / 1.6), 16u) << 16u);
    float yaw = atan2(b.side.z, b.side.x);
    uint side16 = uint(frac(yaw * (1.0 / GrassTwoPi)) * 65535.0 + 0.5) & 0xFFFFu;
    c.OffsetYSide = packBiasedSnorm(dP0.y * (1.0 / 4.0), 16u) | (side16 << 16u);

    float invH = 1.0 / max(b.height * 1.05, 1e-4);
    float3 d1 = (b.P1 - b.P0) * invH;
    float3 d2 = (b.P2 - b.P0) * invH;
    c.Bend0 = packBiasedSnorm(d1.x, 16u) | (packBiasedSnorm(d1.y, 16u) << 16u);
    c.Bend1 = packBiasedSnorm(d1.z, 16u) | (packBiasedSnorm(d2.x, 16u) << 16u);
    c.Bend2 = packBiasedSnorm(d2.y, 16u) | (packBiasedSnorm(d2.z, 16u) << 16u);
    c.Bend3 = f32tof16(b.baseWidth) | (f32tof16(b.height) << 16u);
    float2 dPrevXZ = b.prevP2.xz - b.P2.xz;
    c.PrevTipDelta = f32tof16(dPrevXZ.x) | (f32tof16(dPrevXZ.y) << 16u);
    c.Look = packBytes(float4(b.lushness, b.bladeHash, b.trample, b.dryness));
    c.Look2 = (packBytes(float4(b.clumpAo, b.biome, 0.0, 0.0)) & 0xFFFFu) | (f32tof16(b.heightRatio) << 16u);
    return c;
}

public GrassBlade UnpackCompactGrassBlade(CompactGrassBlade c, GrassPatch patch, float3 camPos, out float budget, out uint slot)
{
    GrassBlade b;
    b.alive = true;
    slot = (c.PatchSlotBudget >> 16u) & 31u;
    budget = 8.0 + float(c.PatchSlotBudget >> 21u) * (24.0 / 2047.0);

    float3 dP0 = float3(
        unpackBiasedSnorm(c.OffsetXZ & 0xFFFFu, 16u) * 1.6,
        unpackBiasedSnorm(c.OffsetYSide & 0xFFFFu, 16u) * 4.0,
        unpackBiasedSnorm(c.OffsetXZ >> 16u, 16u) * 1.6);
    b.P0 = patch.centerAndRadius.xyz + dP0;
    b.baseWidth = f16tof32(c.Bend3 & 0xFFFFu);
    b.height = f16tof32(c.Bend3 >> 16u);

    float scale = b.height * 1.05;
    float3 d1 = float3(
        unpackBiasedSnorm(c.Bend0 & 0xFFFFu, 16u),
        unpackBiasedSnorm(c.Bend0 >> 16u, 16u),
        unpackBiasedSnorm(c.Bend1 & 0xFFFFu, 16u)) * scale;
    float3 d2 = float3(
        unpackBiasedSnorm(c.Bend1 >> 16u, 16u),
        unpackBiasedSnorm(c.Bend2 & 0xFFFFu, 16u),
        unpackBiasedSnorm(c.Bend2 >> 16u, 16u)) * scale;
    b.P1 = b.P0 + d1;
    b.P2 = b.P0 + d2;
    float2 dPrevXZ = float2(f16tof32(c.PrevTipDelta & 0xFFFFu), f16tof32(c.PrevTipDelta >> 16u));
    if (dot(dPrevXZ, dPrevXZ) > 1e-10)
    {
        float3 d2Prev = float3(d2.x + dPrevXZ.x, d2.y, d2.z + dPrevXZ.y);
        float len2 = length(d2);
        d2Prev = length(d2Prev) > 1e-4 ? normalize(d2Prev) * len2 : d2;
        b.prevP2 = b.P0 + d2Prev;
        b.prevP1 = b.P0 + d1 + (d2Prev - d2) * 0.35;
    }
    else
    {
        b.prevP1 = b.P1;
        b.prevP2 = b.P2;
    }

    float yaw = float(c.OffsetYSide >> 16u) * (GrassTwoPi / 65535.0);
    b.side = float3(cos(yaw), 0.0, sin(yaw));
    b.groundNormal = normalize(patch.normalAndSeed.xyz);
    b.lushness = float(c.Look & 255u) / 255.0;
    b.bladeHash = float((c.Look >> 8u) & 255u) / 255.0;
    b.trample = float((c.Look >> 16u) & 255u) / 255.0;
    b.dryness = float((c.Look >> 24u) & 255u) / 255.0;
    b.clumpAo = float(c.Look2 & 255u) / 255.0;
    b.biome = float((c.Look2 >> 8u) & 255u) / 255.0;
    b.heightRatio = f16tof32(c.Look2 >> 16u);
    b.camDist = length(b.P0 - camPos);
    return b;
}

public uint grassHashU32(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

public float grassHashFloat(uint v)
{
    return float(grassHashU32(v) & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

uint grassTerrainRing(float2 worldXZ, float2 camXZ, out float2 ringOrigin)
{
    for (uint level = 0u; level < 3u; ++level)
    {
        ringOrigin = terrainRingOrigin(camXZ, level);
        float2 rel = abs(worldXZ - ringOrigin);
        if (max(rel.x, rel.y) < 112.0 * float(1u << level))
            return level;
    }
    ringOrigin = terrainRingOrigin(camXZ, 3u);
    return 3u;
}

// The grass's wind sample: the cascaded field near the camera, fading to the broad meadow wind far away.
WindSample sampleGrassWind(Sampler2D windTex0, Sampler2D windTex1, WindFieldParams windParams, float2 bladeXZ,
    float distantWind)
{
    WindSample w = (WindSample)0;
    if (distantWind < 1.0)
        w = sampleWindCascaded(windTex0, windTex1, windParams, bladeXZ);
    if (distantWind > 0.0)
    {
        float3 broad = sampleMeadowWind(windTex0, windTex1, windParams, bladeXZ);
        w.velocity = lerp(w.velocity, broad.xy, distantWind);
        w.gust = lerp(w.gust, broad.z, distantWind);
        w.trample *= 1.0 - distantWind;
    }
    return w;
}

// Projected pixels per world meter at camDist (resolution- and FOV-aware via Frame.ScreenProj).
public float grassPixelsPerMeter(float camDist)
{
    return 0.5 * Frame.ScreenProj.y * abs(Frame.ScreenProj.w) / max(camDist, 0.25);
}

// Bends a blade's rest curve by the wind: P1 and P2 after wind, tip flutter, trampling and length preservation.
void bendGrassBlade(WindSample w, float windTime, float3 P0, float3 groundNormal, float3 bladeDir, float baseH,
    float lean, float flex, float flutterPhase, float flutterScale, out float3 P1_corr, out float3 P2_corr)
{
    float h = baseH * lerp(1.0, 0.22, w.trample);

    // 2. Apply wind + high-frequency tip flutter + trample flattening push (stiffer/flatter in winter).
    // Incoherent per-blade flutter fades out once blades shrink to sub-pixel widths, keeping coherent wind waves.
    float flutter = sin(windTime * 6.5 + flutterPhase) * w.gust * 0.18 * flutterScale;
    float3 windForce = float3(w.velocity.x, 0.0, w.velocity.y) * (1.0 + flutter);
    // The tip leans over in an arc and comes down as it does. It can't get further than the blade is long.
    float3 bend = bladeDir * (h * lean) + windForce * flex;
    float reach = max(0.88 * h, 1e-4);
    bend /= sqrt(1.0 + dot(bend, bend) / (reach * reach));
    float3 P1 = P0 + groundNormal * (h * 0.52) + bend * 0.26;
    float3 P2 = P0 + groundNormal * sqrt(max(h * h - dot(bend, bend), 0.0)) + bend;

    if (w.trample > 0.01)
    {
        float wLen = length(w.velocity);
        float3 crushDir = wLen > 0.15 ? float3(w.velocity.x / wLen, 0.0, w.velocity.y / wLen) : bladeDir;
        P1 = lerp(P1, P0 + groundNormal * (h * 0.32) + crushDir * (h * 0.58), w.trample * 0.78);
        P2 += crushDir * (baseH * w.trample * 0.88) - groundNormal * (baseH * w.trample * 0.48);
    }

    // 3. Jahrmann & Wimmer (2017) analytic length preservation.
    float L0 = length(P2 - P0);
    float L1 = length(P1 - P0) + length(P2 - P1);
    float L = (2.0 * L0 + L1) / 3.0;
    float r = h / max(L, 1e-4);

    P1_corr = P0 + r * (P1 - P0);
    P2_corr = P1_corr + r * (P2 - P1);
}

// Shares the blade placement and motion across the mesh tiers
// with smooth C1-continuous detail sub-patch fade-out, continuous width compensation, and
// Jahrmann & Wimmer (2017) analytic quadratic Bezier length preservation.
public GrassBlade evaluateGrassBlade(
    GrassPatch patch,
    uint bladeIdx,
    float3 camPos,
    GrassDrawUniforms draw,
    WindFieldParams windParams,
    Sampler2D windTex0,
    Sampler2D windTex1,
    Sampler2DArray splatTex,
    Sampler2DArray heightTex,
    Sampler2DArray vistaTex,
    // Last frame's wind; only read when withPrevWind is true and an upscaler runs (forward passes, for motion vectors).
    WindFieldParams prevWindParams,
    Sampler2D prevWindTex0,
    Sampler2D prevWindTex1,
    bool withPrevWind)
{
    GrassBlade b;
    b.alive = false;
    b.P0 = patch.centerAndRadius.xyz;
    b.P1 = b.P0;
    b.P2 = b.P0;
    b.prevP1 = b.P0;
    b.prevP2 = b.P0;
    b.side = float3(1.0, 0.0, 0.0);
    b.groundNormal = float3(0.0, 1.0, 0.0);
    b.baseWidth = 0.0;
    b.height = 0.0;
    b.lushness = 0.5;
    b.bladeHash = 0.0;
    b.trample = 0.0;
    b.dryness = 0.0;
    b.clumpAo = 1.0;
    b.biome = 1.0;
    b.heightRatio = 0.5;
    b.camDist = 0.0;

    uint packedSeed = asuint(patch.normalAndSeed.w);
    uint detailRank = packedSeed >> 27u;       // 0 = persistent base patch, 1..16 = all 16 nested 4x4 detail sub-patches
    uint patchSeed = packedSeed & 0x07FFFFFFu;

    uint seed = grassHashU32(patchSeed ^ (bladeIdx * 0x9E3779B9u + 0x85EBCA6Bu));
    float h0 = grassHashFloat(seed);
    float h1 = grassHashFloat(seed + 17u);
    float h2 = grassHashFloat(seed + 53u);
    float h3 = grassHashFloat(seed + 97u);
    float h4 = grassHashFloat(seed + 131u);
    float h5 = grassHashFloat(seed + 193u);

    // Isotropic golden-angle Vogel disk tuft placement (rotated randomly per patch -> zero axis-aligned rows!).
    // Identical across LOD0, LOD1, and LOD2 so blades never shift position across tessellation tiers.
    float patchRadius = patch.centerAndRadius.w;
    uint tuftIdx = bladeIdx >> 2u;   // 0..7
    uint memberIdx = bladeIdx & 3u;  // 0..3

    uint tuftSeed = grassHashU32(patchSeed ^ (tuftIdx * 0x6C8E9CF5u + 0x1B873593u));
    float th0 = grassHashFloat(tuftSeed);
    float th1 = grassHashFloat(tuftSeed + 29u);
    float th2 = grassHashFloat(tuftSeed + 71u);
    float patchRot = grassHashFloat(patchSeed ^ 0x27D4EB2Du) * GrassTwoPi;

    float vogelR = sqrt((float(tuftIdx) + 0.15 + 0.70 * th0) * (1.0 / 8.0)) * (patchRadius * 1.28);
    float vogelA = patchRot + float(tuftIdx) * 2.39996323 + (th1 - 0.5) * 0.95;
    float2 tuftCenter = float2(cos(vogelA), sin(vogelA)) * vogelR;

    float fanAngle = th2 * GrassTwoPi + float(memberIdx) * (GrassTwoPi * 0.25) + (h0 - 0.5) * 1.15;
    float fanDist = min(patchRadius * 0.22, 0.13) * (0.25 + 0.75 * h1);
    float2 offsetXZ = tuftCenter + float2(cos(fanAngle), sin(fanAngle)) * fanDist;
    float clumpFanYaw = fanAngle + (h3 - 0.5) * 1.1;
    float clumpAo = lerp(0.78, 1.0, h1);

    float2 bladeXZ = patch.centerAndRadius.xz + offsetXZ;

    uint level = 0u;
    float morph = 0.0;
    float2 ringOrigin = float2(0.0);
    if (draw.counts.z == 2u)
    {
        level = grassTerrainRing(bladeXZ, camPos.xz, ringOrigin);
        morph = terrainRingMorph(bladeXZ, ringOrigin, 112.0 * float(1u << level), level);
    }

    // Terrain splat mask: stochastic culling & edge tapering along paths/cliffs.
    float4 splat = sampleClipmapSplat(splatTex, bladeXZ, level, morph);
    uint vista = draw.vistaFeatures;
    float stand = 0.0;
    if ((vista & VistaPlacement) != 0u)
    {
        float4 surface = sampleVistaSurface(vistaTex, bladeXZ, level, morph);
        splat = applyVistaGrassSplat(splat, surface, vista);
        stand = surface.a;
    }
    float splatWeight = splat.r;
    if (splatWeight < 0.05)
        return b;

    float sparseClump = 0.0;
    if ((draw.counts.w & GrassClumping) != 0u)
    {
        float2 clumpCoord = patch.centerAndRadius.xz * 0.24;
        float field = smoothstep(0.18, 0.82, worldNoise(clumpCoord.x, clumpCoord.y, 23, 0));
        float clumpFade = 1.0 - smoothstep(52.0, 112.0, length(patch.centerAndRadius.xz - camPos.xz));
        sparseClump = (1.0 - field) * clumpFade;
    }
    if (h2 > splatWeight * (1.0 - 0.32 * sparseClump))
        return b;

    float groundY = level > 0u || morph > 0.0 ? sampleTerrainMeshHeight(heightTex, bladeXZ, ringOrigin, level)
                                             : sampleClipmapHeight(heightTex, bladeXZ, 0u);
    float3 bladePos = float3(bladeXZ.x, groundY - 0.025, bladeXZ.y);
    float3 groundNormal = normalize(patch.normalAndSeed.xyz);
    float camDist = length(bladePos - camPos);

    float season = draw.seasonParams.x;
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float snowW = seasonSnowWeight(season);
    float snowCover = 0.0;
    if (snowW > 0.001 || seasonAlpineSnowWeight(season) > 0.001)
    {
        float snowNoise = worldNoise(bladeXZ.x * 0.035, bladeXZ.y * 0.035, 71, draw.terrainSeed);
        snowCover = seasonGroundSnowCover(season, groundY, groundNormal.y, stand, snowNoise, draw.seasonParams.w);
        // Progressively bury most grass blades under winter snow while leaving weathered stalks poking through.
        if (snowCover > 0.12 && grassHashFloat(seed + 311u) < snowCover * 0.84)
            return b;
    }

    // Continuous smoothstep thinning for nested detail sub-patches (ranks 1..15)
    // and smooth LOD2 -> LOD3 far fade-out for persistent base patches (rank 0).
    float lodFade = 1.0;
    float featherWidth = 1.0;
    if (detailRank > 0u)
    {
        float tRank = float(detailRank - 1u) * (1.0 / 15.0);
        // Rank 1 fades out furthest (27..36 m), Rank 16 fades out nearest (7..16 m).
        float fadeEnd = lerp(draw.lodDistances.y, draw.lodDistances.x, tRank);
        float fadeStart = max(fadeEnd - 9.0, 3.0);
        // Per-blade distance jitter dissolves individual blades organically rather than as square tiles.
        float jitter = (h0 - 0.5) * 4.0;
        lodFade = smoothstep(fadeEnd + jitter, fadeStart + jitter, camDist);
        if (lodFade <= 0.015)
            return b;
    }
    else
    {
        // Persistent base patch smoothly tapers out over [lod2StartFade .. lod2Cutoff] as ChunkProxySystem takes over.
        float farJitter = h0 * 2.8;
        lodFade = 1.0 - smoothstep(draw.lodDistances.z + farJitter, draw.lodDistances.w, camDist);
        if ((vista & L2Feathering) != 0u && draw.counts.z == 2u)
        {
            float4 handoff = float4(draw.lodDistances.zw, draw.minPatchPixels, draw.patchPixelScale);
            float patchDist = length(patch.centerAndRadius.xyz - camPos);
            float coverage = (1.0 - smoothstep(handoff.x + farJitter, handoff.y - 5.0, camDist))
                           * grassFootprintCoverage(patchDist, handoff);
            float keep = 1.18 * smoothstep(0.02, 0.86, coverage);
            float thinning = smoothstep(0.0, 0.18, keep - grassHashFloat(seed + 251u));
            featherWidth = (1.0 + 0.19 * (1.0 - coverage)) * smoothstep(0.0, 0.52, coverage) * thinning;
            lodFade = coverage * sqrt(thinning);
            bladePos -= groundNormal * (0.07 * (1.0 - coverage));
        }
        if (lodFade <= 0.015)
            return b;
    }

    // Sample decoupled 256x256 cascaded WindField.
    float distantWind = draw.counts.z == 2u ? smoothstep(108.0, 152.0, camDist) : 0.0;
    WindSample w = sampleGrassWind(windTex0, windTex1, windParams, bladeXZ, distantWind);

    // 3 rural grass archetypes: dense turf (60%), tall wild stalks (25%), dry straw (15%).
    float archetypeH = 1.0;
    float archetypeW = 1.0;
    float archetypeLean = 0.32;
    float dryness = saturate((splat.b - 0.48) * 0.65);
    if (h5 > 0.85)
    {
        archetypeH = 0.88 + 0.55 * h4;
        archetypeW = 0.78;
        archetypeLean = 0.44;
        dryness = lerp(0.68, 1.0, h4);
    }
    else if (h5 > 0.60)
    {
        archetypeH = 1.15 + 0.52 * h4;
        archetypeW = 0.88;
        archetypeLean = 0.48;
        dryness = saturate(dryness + 0.12 * h4);
    }
    else
    {
        archetypeH = 0.55 + 0.42 * h4;
        archetypeW = 1.05;
        archetypeLean = 0.26;
    }
    dryness = lerp(dryness, 1.0, 0.24 * sparseClump);
    dryness = saturate(dryness + autumnW * 0.36 + snowW * 0.72);
    archetypeLean += snowW * 0.38 + autumnW * 0.12;

    // Purely continuous distance-driven width compensation (identical for base and detail blades at the same distance!).
    // Smoothly compensates total silhouette coverage as detail sub-patches thin from 16 -> 1 between 6 m and 36 m,
    // then gently widens in the midground to prevent sub-pixel aliasing.
    float nearComp = lerp(1.0, 2.75, smoothstep(6.0, 36.0, camDist));
    float farComp  = lerp(1.0, 1.65, smoothstep(32.0, 105.0, camDist));
    float fadeWidth = lerp(0.55, 1.0, lodFade);
    float baseWidth = draw.bladeParams.y * archetypeW * (0.85 + 0.30 * h3) * nearComp * farComp * fadeWidth * featherWidth;
    float bladeWidthPx = baseWidth * grassPixelsPerMeter(camDist);
    float subpixel = 1.0 - smoothstep(0.65, 2.2, bladeWidthPx);

    float3 bladeDir = normalize(float3(cos(clumpFanYaw), 0.0, sin(clumpFanYaw)));
    float3 sideVec = float3(-bladeDir.z, 0.0, bladeDir.x);

    // Grazing-angle widening toward camera horizontal right: subtle close up, stronger when sub-pixel so thin
    // edge-on blades don't collapse to hairline slivers and flicker across MSAA samples.
    float3 toCam = camPos - bladePos;
    float toCamXZLen = length(toCam.xz);
    if (toCamXZLen > 1e-3)
    {
        float3 camRight = float3(-toCam.z / toCamXZLen, 0.0, toCam.x / toCamXZLen);
        float edgeAlign = abs(dot(sideVec, toCam / max(camDist, 0.01)));
        float alignStrength = lerp(0.36, 0.88, subpixel);
        sideVec = normalize(lerp(sideVec, camRight * (dot(sideVec, camRight) >= 0.0 ? 1.0 : -1.0), edgeAlign * alignStrength));
    }

    // 1. Rest quadratic Bezier control points (P0 = base, P1 = mid, P2 = tip).
    // Smooth height shrink during LOD thinning eliminates every pop-in/pop-out boundary.
    float edgeScale = smoothstep(0.05, 0.48, splatWeight);
    float macroH = lerp(0.58, 1.16, splat.g);
    float seasonH = lerp(1.0, 0.82, springW * 0.55) * lerp(1.0, 0.88, autumnW * 0.5)
                  * lerp(1.0, 0.52, snowW) * lerp(1.0, 0.68, snowCover);
    float baseH = draw.bladeParams.x * archetypeH * macroH * edgeScale * lodFade * seasonH * (1.0 - 0.25 * sparseClump);
    baseH *= lerp(1.0, 0.52, stand) * length(patch.normalAndSeed.xyz);
    float h = baseH * lerp(1.0, 0.22, w.trample);

    float3 P0 = bladePos;
    float lean = archetypeLean + 0.16 * h0;
    float flex = draw.bladeParams.z * (0.72 + 0.56 * h1) * baseH * (0.85 + 0.3 * archetypeH) * lerp(1.0, 0.45, snowW);
    float flutterPhase = h2 * GrassTwoPi + dot(bladeXZ, float2(2.1, 2.7));
    float flutterScale = smoothstep(0.55, 2.0, bladeWidthPx);
    float3 P1_corr, P2_corr;
    bendGrassBlade(w, windParams.time, P0, groundNormal, bladeDir, baseH, lean, flex, flutterPhase, flutterScale, P1_corr, P2_corr);
    b.prevP1 = P1_corr;
    b.prevP2 = P2_corr;
    if (withPrevWind && draw.seasonParams.y > 0.5)
    {
        // ponytail: only the wind moves between frames here; the camera-facing widening and LOD fade use this
        // frame's camera, which is sub-pixel at frame rate.
        WindSample prevW = sampleGrassWind(prevWindTex0, prevWindTex1, prevWindParams, bladeXZ, distantWind);
        bendGrassBlade(prevW, prevWindParams.time, P0, groundNormal, bladeDir, baseH, lean, flex, flutterPhase, flutterScale,
            b.prevP1, b.prevP2);
    }

    b.P0 = P0;
    b.P1 = P1_corr;
    b.P2 = P2_corr;
    b.side = sideVec;
    b.groundNormal = groundNormal;
    // Short grass has thin blades too. At full width they look like cut off stubs.
    b.baseWidth = baseWidth * lerp(0.22, 1.0, smoothstep(0.04, 0.55, h));
    b.height = h;
    b.lushness = splat.b;
    b.bladeHash = h2;
    b.trample = w.trample;
    b.dryness = dryness;
    b.clumpAo = clumpAo;
    b.biome = splat.a;
    b.heightRatio = saturate((archetypeH - 0.55) / 1.12);
    b.camDist = camDist;
    b.alive = true;
    return b;
}

public float lod2BladeBudget(GrassPatch patch, float3 camPos, GrassDrawUniforms draw)
{
    float distance = length(patch.centerAndRadius.xyz - camPos);
    // Blades under a pixel wide are wasted, so a frame under 1440 lines thins them sooner. ScreenProj.y is its height.
    float reach = clamp(Frame.ScreenProj.y * (1.0 / 1440.0), 0.52, 1.0);
    return lerp(32.0, 8.0, smoothstep(min(112.0, draw.lodDistances.z - 20.0) * reach, draw.lodDistances.z * reach, distance));
}

public uint lod2BladeIndex(uint slot)
{
    // Visit every tuft before selecting the next blade in each tuft.
    return ((slot & 7u) << 2u) | (slot >> 3u);
}

// Tapered blade half-width with a sub-pixel floor (shared by depth and forward so Equal depth matches bit-exactly).
public float grassBladeHalfWidth(GrassBlade b, float t)
{
    float pxPerMeter = grassPixelsPerMeter(b.camDist);
    float subpixel = 1.0 - smoothstep(0.75, 2.2, b.baseWidth * pxPerMeter);
    float taper = lerp(0.74 * (1.0 - t * t), max(0.32, 1.0 - 0.68 * t), subpixel * 0.85);
    float halfW = b.baseWidth * 0.5 * taper;
    float minHalfW = (0.55 / max(pxPerMeter, 1e-3)) * subpixel * saturate(b.height * 6.0);
    float tipKeep = lerp(1.0 - step(0.99, t), 1.0, subpixel);
    return max(halfW, minHalfW * tipKeep);
}

// Where along a blade its colour is taken from. Light reaches the foot of short grass, so that isn't as dark.
public float grassShadeAlong(GrassBlade b, float t)
{
    return lerp(0.42 + 0.58 * t, t, smoothstep(0.10, 0.50, b.height));
}

public float3 lod2BladeVertex(GrassBlade blade, uint corner, float budget, uint slot)
{
    if (!blade.alive) return blade.P0;
    float presence = smoothstep(0.0, 1.0, budget - float(slot));
    float widthComp = pow(32.0 / budget, 0.72);
    float side = (corner & 1u) == 0u ? -1.0 : 1.0;
    bool tip = corner >= 2u;
    float3 center = tip ? lerp(blade.P0, blade.P2, presence) : blade.P0;
    float pxPerMeter = grassPixelsPerMeter(blade.camDist);
    float subpixel = 1.0 - smoothstep(0.75, 2.2, blade.baseWidth * widthComp * pxPerMeter);
    float tipFactor = tip ? lerp(0.125, 0.42, subpixel) : 0.5;
    float halfWidth = blade.baseWidth * tipFactor * widthComp * presence;
    float minHalfW = (0.55 / max(pxPerMeter, 1e-3)) * subpixel * presence;
    halfWidth = max(halfWidth, minHalfW);
    return center + blade.side * (side * halfWidth);
}

// Evaluates quadratic Bezier position and tangent at parameter t in [0, 1].
public void evalGrassBezier(float3 P0, float3 P1, float3 P2, float t, out float3 pos, out float3 tangent)
{
    float omt = 1.0 - t;
    pos = (omt * omt) * P0 + (2.0 * omt * t) * P1 + (t * t) * P2;
    float3 d = 2.0 * omt * (P1 - P0) + 2.0 * t * (P2 - P1);
    tangent = length(d) > 1e-5 ? normalize(d) : float3(0.0, 1.0, 0.0);
}

// The proxy depth and forward shaders must agree on lift and on where the shell is visible.
float proxyGrassCover(float2 worldXZ, uint level, float morph, float legacyDensity, float dist, float2 lod2Distances,
    GrassDrawUniforms draw, Sampler2DArray splatTex, Sampler2DArray vistaTex)
{
    uint features = draw.vistaFeatures;
    float density = legacyDensity;
    if ((features & VistaPlacement) != 0u)
    {
        float4 splat = sampleClipmapSplat(splatTex, worldXZ, level, morph);
        float4 surface = sampleVistaSurface(vistaTex, worldXZ, level, morph);
        float excl = smoothstep(0.02, 0.16, splat.g);
        float splatDensity = (features & GeologicalMaterials) != 0u ? 0.0 : splat.r;
        density = vistaGrassDensity(splatDensity, surface, features) * excl;
    }
    float fadeIn = smoothstep(lod2Distances.x - 4.0, lod2Distances.y - 2.0, dist);
    if ((features & L2Feathering) != 0u)
        fadeIn = 1.0 - meadowGrassCoverage(dist, float4(lod2Distances, draw.minPatchPixels, draw.patchPixelScale), features);
    return density * fadeIn * (1.0 - smoothstep(draw.bladeParams.x, draw.bladeParams.y, dist));
}

public uint proxyClipLevel(float2 worldXZ, float2 camXZ, uint features, out float2 ringOrigin)
{
    if ((features & (VistaPlacement | L2Feathering)) != 0u)
        return grassTerrainRing(worldXZ, camXZ, ringOrigin);

    ringOrigin = camXZ;
    float2 rel = abs(worldXZ - camXZ);
    float maxAxis = max(rel.x, rel.y);
    return maxAxis < 110.0 ? 0u : (maxAxis < 224.0 ? 1u : 2u);
}

public float3 groundedProxyVertex(float2 worldXZ, float3 camPos, float2 uv, float layer,
    float2 lod2Distances, GrassDrawUniforms draw, Sampler2DArray heightTex, Sampler2DArray splatTex,
    Sampler2DArray vistaTex, Sampler2DArray proxyTex, out float3 normal, out float cover)
{
    uint features = draw.vistaFeatures;
    bool conform = (features & (VistaPlacement | L2Feathering)) != 0u;
    float2 ringOrigin;
    uint level = proxyClipLevel(worldXZ, camPos.xz, features, ringOrigin);
    float morph = conform ? terrainRingMorph(worldXZ, ringOrigin, 112.0 * float(1u << level), level) : 0.0;
    float h = conform ? sampleTerrainMeshHeight(heightTex, worldXZ, ringOrigin, level)
                      : sampleClipmapHeight(heightTex, worldXZ, level);
    normal = sampleClipmapNormal(heightTex, worldXZ, level);
    float density = (features & VistaPlacement) == 0u ? proxyTex.SampleLevel(float3(uv, layer), 0.0).a : 0.0;
    float3 ground = float3(worldXZ.x, h, worldXZ.y);
    cover = proxyGrassCover(worldXZ, level, morph, density, length(ground - camPos), lod2Distances, draw, splatTex, vistaTex);
    if (conform) return ground + float3(0.0, 0.026, 0.0);
    float lift = cover > 0.08 ? lerp(0.015, 0.055, saturate((cover - 0.08) / 0.55)) : -0.09;
    return ground + normal * lift;
}

public bool proxyCoversPixel(float2 pixel, float cover, uint features)
{
    if ((features & (VistaPlacement | L2Feathering)) == 0u) return cover >= 0.08;
    // Use the same fixed pixel threshold in depth and forward to feather sparse coverage and distance fades.
    float threshold = frac(52.9829189 * frac(dot(floor(pixel), float2(0.06711056, 0.00583715))));
    return smoothstep(0.08, 0.62, cover) > threshold;
}
