// Stateful GPU autumn falling leaves & ground leaf-piles simulation (8,192 particles in a 36x18x36 m box).
// Spawns strictly in deciduous Oak/Birch forest zones (skipping open meadows and pure Spruce stands),
// couples airborne leaves to 3D TurbulenceField airflow with gliding spiral tumble and genuine updraft lift,
// settles leaves into noise-clustered ground piles aligned to terrain, and kicks piles back up on player
// footsteps (WindField trample) or strong wind gusts before smoothly recycling back into nearby canopies.
import wind_field;
import turbulence_field;
import world_terrain;

struct FallingLeafParticle
{
    float3 Pos;    // World position
    float  Seed;   // Deterministic per-leaf hash [0, 1)
    float3 Vel;    // Current 3D velocity (m/s)
    float  State;  // < 0 = dormant, 0..1 = airborne age frac, >= 1.0 = settled timer (1.0 + secondsOnGround)
    float3 Angles; // Airborne: (yaw, pitch, roll) rad; Settled: (yaw, slopeTiltX, slopeTiltZ)
    uint   Meta;   // bits 0..1 = tile (0..1 Oak, 2..3 Birch), bit 2 = species (0 Oak, 1 Birch), 8..15 = hueVar, 16..23 = sizeVar
};

struct FallingLeafSimUniforms
{
    float4 boxCenterAndDt;   // xyz = camPos + (0, 2.5, 0), w = dt (s)
    float4 boxSizeAndTime;   // xyz = (36, 18, 36), w = time (s)
    uint4  countsAndFlags;   // x = activeCount, y = prevActiveCount, z = flags (bit 0 = reset), w = frameIndex
    int4   worldParams;      // x = worldSeed, y = vistaFeatures, z = tree line in metres as float bits, w = 0
};

[[vk::binding(1, 0)]] ConstantBuffer<FallingLeafSimUniforms> Sim;
[[vk::binding(2, 0)]] ConstantBuffer<Turbulence3DParams> Turb;
[[vk::binding(3, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(4, 0)]] Sampler3D TurbTex;
[[vk::binding(5, 0)]] Sampler2D WindTex0;
[[vk::binding(6, 0)]] Sampler2D WindTex1;
[[vk::binding(7, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(8, 0)]] Sampler2DArray VistaAtlas;
[[vk::binding(9, 0)]] RWStructuredBuffer<FallingLeafParticle> Particles;

uint leafHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float leafHash01(uint v)
{
    return float(leafHash(v) & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

uint packLeafMeta(uint species, uint h)
{
    uint sp      = species & 1u;
    uint alt     = (h >> 4u) & 1u;
    uint tile    = sp * 2u + alt; // 0..1 Oak, 2..3 Birch
    uint hueVar  = (h >> 8u) & 255u;
    uint sizeVar = (h >> 16u) & 255u;
    return tile | (sp << 2u) | (hueVar << 8u) | (sizeVar << 16u);
}

float evalStandCoverage(float2 xz, int worldSeed, uint vistaFeatures)
{
    if ((vistaFeatures & ForestEdges) != 0u)
        return sampleVistaSurface(VistaAtlas, xz, 0u).a;

    float h = sampleClipmapHeight(HeightAtlas, xz, 0u);
    float3 n = sampleClipmapNormal(HeightAtlas, xz, 0u);
    return evalWorldSurface(xz, h, n.y, worldSeed, asfloat(Sim.worldParams.z)) == SurfaceIdTree ? 0.85 : 0.0;
}

// Local organic drift-pile concentration field in [0..1] for clustered ground leaf piles.
float evalPileCluster(float2 xz, float stand, int worldSeed)
{
    float n1 = worldNoise(xz.x * 0.28, xz.y * 0.28, 73, worldSeed);
    float n2 = worldNoise(xz.x * 0.78, xz.y * 0.78, 74, worldSeed);
    return saturate(stand * 0.65 + n1 * 0.55 + n2 * 0.28 - 0.30);
}

// Layered ground clearance (0.018..0.068 m perpendicular to terrain) to form visible leaf drifts without z-fighting.
float evalPileOffset(float2 xz, float stand, float seed, float normalY, int worldSeed)
{
    float cluster = evalPileCluster(xz, stand, worldSeed);
    float layerFrac = frac(seed * 17.31 + 0.13);
    float baseOff = lerp(0.018, 0.068, saturate(cluster * 0.72 + 0.28) * (0.28 + 0.72 * layerFrac));
    return baseOff / max(normalY, 0.55);
}

// Probes up to 6 deterministic XZ offsets in the camera box for a deciduous Oak or Birch zone.
// When preferCluster is true, picks the valid deciduous candidate with the strongest ground-pile cluster density.
bool findDeciduousCandidate(
    uint seedBase,
    float3 boxMin,
    float3 boxSize,
    int worldSeed,
    uint vistaFeatures,
    bool preferCluster,
    out float2 outXZ,
    out float outGroundY,
    out float outStand,
    out uint outSpecies)
{
    outXZ = boxMin.xz;
    outGroundY = 0.0;
    outStand = 0.0;
    outSpecies = 0u;

    bool found = false;
    float bestScore = -1.0;

    [unroll]
    for (uint k = 0u; k < 6u; k++)
    {
        uint h = leafHash(seedBase + k * 7919u);
        float rx = leafHash01(h);
        float rz = leafHash01(h ^ 0x9E3779B9u);
        float2 candXZ = boxMin.xz + float2(rx, rz) * boxSize.xz;

        float stand = evalStandCoverage(candXZ, worldSeed, vistaFeatures);
        if (stand <= 0.16)
            continue;

        float gy = sampleClipmapHeight(HeightAtlas, candXZ, 0u);
        float speciesMix = leafHash01(h ^ 0x517CC1B7u);
        uint species = evalTreeSpecies(candXZ, gy, worldSeed, speciesMix, asfloat(Sim.worldParams.z));
        if (species == 2u) // Skip evergreen Spruce stands
            continue;

        if (!preferCluster)
        {
            outXZ = candXZ;
            outGroundY = gy;
            outStand = stand;
            outSpecies = species;
            return true;
        }

        float score = evalPileCluster(candXZ, stand, worldSeed) + leafHash01(h ^ 0xC2B2AE35u) * 0.28;
        if (!found || score > bestScore)
        {
            found = true;
            bestScore = score;
            outXZ = candXZ;
            outGroundY = gy;
            outStand = stand;
            outSpecies = species;
        }
    }

    return found;
}

FallingLeafParticle makeSettledLeaf(
    float2 xz,
    float groundY,
    float stand,
    uint species,
    float seed,
    uint h,
    int worldSeed,
    float initialAgeFrac)
{
    float3 gN = sampleClipmapNormal(HeightAtlas, xz, 0u);
    float pileOff = evalPileOffset(xz, stand, seed, gN.y, worldSeed);
    float restLife = lerp(14.0, 28.0, frac(seed * 11.7));

    FallingLeafParticle p;
    p.Pos    = float3(xz.x, groundY + pileOff, xz.y);
    p.Seed   = seed;
    p.Vel    = float3(0.0);
    p.State  = 1.0 + initialAgeFrac * max(restLife - 2.0, 1.0);
    p.Angles = float3(
        leafHash01(h ^ 0x165667B1u) * 6.2831853,
        (frac(seed * 23.7) - 0.5) * 0.36,
        (frac(seed * 31.3) - 0.5) * 0.36);
    p.Meta   = packLeafMeta(species, h);
    return p;
}

FallingLeafParticle makeAirborneLeaf(
    float2 xz,
    float groundY,
    uint species,
    float seed,
    uint h,
    float minH,
    float maxH,
    float initialState)
{
    float y = groundY + lerp(minH, maxH, leafHash01(h ^ 0x85EBCA6Bu));
    float3 pos = float3(xz.x, y, xz.y);
    TurbulenceSample initTurb = sampleTurbulence3D(TurbTex, Turb, WindTex0, WindTex1, Wind, pos);
    float fallSpeed = species == 1u
        ? lerp(0.48, 0.80, frac(seed * 7.31))
        : lerp(0.56, 0.92, frac(seed * 7.31));

    FallingLeafParticle p;
    p.Pos    = pos;
    p.Seed   = seed;
    p.Vel    = initTurb.velocity * 0.85 + float3(0.0, -fallSpeed, 0.0);
    p.State  = initialState;
    p.Angles = float3(
        leafHash01(h ^ 0x165667B1u) * 6.2831853,
        (leafHash01(h ^ 0x27D4EB2Du) - 0.5) * 3.1415926,
        (leafHash01(h ^ 0xA24BAED4u) - 0.5) * 3.1415926);
    p.Meta   = packLeafMeta(species, h);
    return p;
}

FallingLeafParticle makeDormantLeaf(float3 boxCenter, float seed)
{
    FallingLeafParticle p;
    p.Pos    = boxCenter;
    p.Seed   = seed;
    p.Vel    = float3(0.0);
    p.State  = -1.0;
    p.Angles = float3(0.0);
    p.Meta   = 0u;
    return p;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint idx = tid.x;
    uint activeCount = Sim.countsAndFlags.x;
    if (idx >= activeCount)
        return;

    float3 boxCenter = Sim.boxCenterAndDt.xyz;
    float  dt        = clamp(Sim.boxCenterAndDt.w, 0.0005, 0.05);
    float3 boxSize   = Sim.boxSizeAndTime.xyz;
    float  time      = Sim.boxSizeAndTime.w;
    float3 boxHalf   = boxSize * 0.5;
    float3 boxMin    = boxCenter - boxHalf;

    uint flags         = Sim.countsAndFlags.z;
    uint frameIndex    = Sim.countsAndFlags.w;
    int  worldSeed     = Sim.worldParams.x;
    uint vistaFeatures = uint(Sim.worldParams.y);

    bool reset     = (flags & 1u) != 0u;
    bool needsSeed = reset || idx >= Sim.countsAndFlags.y;
    float baseSeed = leafHash01(idx * 1664525u + 1013904223u);

    // 1. Initial reset / spawn: pre-seed ~58% clustered ground leaf piles + ~42% mid-air falling from canopy.
    if (needsSeed)
    {
        uint h0 = leafHash(idx * 3u + 31u + frameIndex * 7919u);
        bool startSettled = leafHash01(h0 ^ 0x27D4EB2Du) < 0.58;

        float2 candXZ;
        float groundY, stand;
        uint species;
        if (!findDeciduousCandidate(h0, boxMin, boxSize, worldSeed, vistaFeatures, startSettled,
            candXZ, groundY, stand, species))
        {
            Particles[idx] = makeDormantLeaf(boxCenter, baseSeed);
            return;
        }

        if (startSettled)
        {
            float ageFrac = leafHash01(h0 ^ 0xA24BAED4u);
            Particles[idx] = makeSettledLeaf(candXZ, groundY, stand, species, baseSeed, h0, worldSeed, ageFrac);
        }
        else
        {
            float stateFrac = lerp(0.08, 0.72, leafHash01(h0 ^ 0xC2B2AE35u));
            Particles[idx] = makeAirborneLeaf(candXZ, groundY, species, baseSeed, h0, 2.0, 12.5, stateFrac);
        }
        return;
    }

    FallingLeafParticle p = Particles[idx];

    // 2. Dormant particle (camera previously outside deciduous forest): staggered re-probe so walking into woods wakes leaves cleanly.
    if (p.State < 0.0)
    {
        if (((idx + frameIndex) & 15u) != 0u)
            return;

        uint h = leafHash(idx ^ (frameIndex * 1664525u + 1013904223u));
        bool wantSettled = leafHash01(h ^ 0x27D4EB2Du) < 0.58;

        float2 candXZ;
        float groundY, stand;
        uint species;
        if (!findDeciduousCandidate(h, boxMin, boxSize, worldSeed, vistaFeatures, wantSettled,
            candXZ, groundY, stand, species))
            return;

        // Only populate settled piles near the entering outer rim so ground leaves never pop right at the player's feet.
        float distFromCamXZ = length(candXZ - boxCenter.xz);
        if (wantSettled && distFromCamXZ > 11.5)
        {
            float ageFrac = leafHash01(h ^ 0xA24BAED4u) * 0.75;
            Particles[idx] = makeSettledLeaf(candXZ, groundY, stand, species, p.Seed, h, worldSeed, ageFrac);
        }
        else
        {
            Particles[idx] = makeAirborneLeaf(candXZ, groundY, species, p.Seed, h, 5.0, 13.5, 0.0);
        }
        return;
    }

    // 3. Settled / ground-piled leaf (State >= 1.0).
    if (p.State >= 1.0)
    {
        float restAge  = (p.State - 1.0) + dt;
        float restLife = lerp(14.0, 28.0, frac(p.Seed * 11.7));
        float2 relXZ   = abs(p.Pos.xz - boxCenter.xz);
        bool outOfBox  = relXZ.x > boxHalf.x || relXZ.y > boxHalf.z;

        if (outOfBox || restAge >= restLife)
        {
            uint h = leafHash(idx ^ (frameIndex * 2654435761u + 97u));
            // When recycling due to camera movement, maintain the ground-pile ratio ahead in the outer ring;
            // when recycling due to rest expiration, always respawn up in the deciduous canopy!
            bool respawnSettled = outOfBox && (leafHash01(h ^ 0x27D4EB2Du) < 0.58);

            float2 candXZ;
            float groundY, stand;
            uint species;
            if (!findDeciduousCandidate(h, boxMin, boxSize, worldSeed, vistaFeatures, respawnSettled,
                candXZ, groundY, stand, species))
            {
                Particles[idx] = makeDormantLeaf(boxCenter, p.Seed);
                return;
            }

            if (respawnSettled && length(candXZ - boxCenter.xz) > 11.5)
            {
                float ageFrac = leafHash01(h ^ 0xA24BAED4u) * 0.65;
                Particles[idx] = makeSettledLeaf(candXZ, groundY, stand, species, p.Seed, h, worldSeed, ageFrac);
            }
            else
            {
                Particles[idx] = makeAirborneLeaf(candXZ, groundY, species, p.Seed, h, 5.0, 13.5, 0.0);
            }
            return;
        }

        // Keep pinned to exact terrain height + pile offset; clear leaves if forest stand was cleared.
        float groundY = sampleClipmapHeight(HeightAtlas, p.Pos.xz, 0u);
        float stand   = evalStandCoverage(p.Pos.xz, worldSeed, vistaFeatures);
        if (stand <= 0.16)
        {
            Particles[idx] = makeDormantLeaf(boxCenter, p.Seed);
            return;
        }
        float3 gN     = sampleClipmapNormal(HeightAtlas, p.Pos.xz, 0u);
        float pileOff = evalPileOffset(p.Pos.xz, stand, p.Seed, gN.y, worldSeed);
        p.Pos.y = groundY + pileOff;
        p.State = 1.0 + restAge;

        // Kick settled leaves back up into the air on player footsteps (trample) or strong wind gusts!
        WindSample w = sampleWindCascaded(WindTex0, WindTex1, Wind, p.Pos.xz);
        TurbulenceSample turb = sampleTurbulence3D(TurbTex, Turb, WindTex0, WindTex1, Wind, p.Pos + float3(0.0, 0.25, 0.0));

        bool footKick = w.trample > 0.25;
        float gustProb = leafHash01(idx ^ (frameIndex * 2654435761u + 17u));
        bool gustKick = length(turb.velocity) > 3.8 && turb.turbulence > 0.85 && gustProb < (dt * 2.5);

        if (footKick || gustKick)
        {
            float liftRand = frac(p.Seed * 13.7 + float(frameIndex & 255u) * 0.013);
            float lift = lerp(1.3, 2.5, liftRand);
            float2 footPush = footKick ? (w.velocity * 0.55) : float2(0.0);
            p.State  = 0.025; // Already opaque (past canopy fade-in)
            p.Pos.y += 0.09;
            p.Vel    = turb.velocity * 1.15 + float3(footPush.x, lift, footPush.y);
            p.Angles = float3(
                p.Angles.x,
                (frac(p.Seed * 7.1) - 0.5) * 1.4,
                (frac(p.Seed * 11.3) - 0.5) * 1.4);
        }

        Particles[idx] = p;
        return;
    }

    // 4. Airborne falling & tumbling leaf (0.0 <= State < 1.0).
    uint species = (p.Meta >> 2u) & 1u;
    TurbulenceSample turb = sampleTurbulence3D(TurbTex, Turb, WindTex0, WindTex1, Wind, p.Pos);

    float fallSpeed = species == 1u
        ? lerp(0.48, 0.80, frac(p.Seed * 7.31))
        : lerp(0.56, 0.92, frac(p.Seed * 7.31));

    // Gliding spiral wobble coupled to the leaf's 3D tilt (pitch/roll) + turbulence energy.
    float glidePhase = p.State * 26.0 + p.Seed * 62.83185 + time * lerp(1.6, 2.9, frac(p.Seed * 3.17));
    float pitchSin = sin(p.Angles.y);
    float rollSin  = sin(p.Angles.z);
    float cy = cos(p.Angles.x);
    float sy = sin(p.Angles.x);
    float glideAmp = lerp(0.42, 0.92, frac(p.Seed * 5.91));
    float2 glideXZ = float2(
        cy * pitchSin - sy * rollSin,
        sy * pitchSin + cy * rollSin) * glideAmp;
    float flutterY = 0.14 * cos(glidePhase * 1.35) + 0.10 * (1.0 - abs(pitchSin));

    // Strong 3D TurbulenceField coupling: updrafts & obstacle eddies (turb.velocity.y > fallSpeed) genuinely lift leaves!
    float3 targetVel = turb.velocity * 1.08 + float3(glideXZ.x, -fallSpeed + flutterY, glideXZ.y);
    p.Vel = lerp(p.Vel, targetVel, 1.0 - exp(-dt * 3.8));
    p.Pos += p.Vel * dt;

    // 3D aerodynamic yaw/pitch/roll tumble driven by local turbulence energy and glide oscillation.
    float turbSpin = 0.65 + 1.45 * turb.turbulence;
    float spinSign = frac(p.Seed * 19.3) > 0.5 ? 1.0 : -1.0;
    float3 angVel = float3(
        spinSign * lerp(1.1, 2.8, frac(p.Seed * 4.7)) * turbSpin,
        lerp(1.6, 3.6, frac(p.Seed * 9.3)) * sin(glidePhase) * (0.72 + 0.58 * turb.turbulence),
        lerp(1.4, 3.4, frac(p.Seed * 13.1)) * cos(glidePhase * 0.87) * (0.72 + 0.58 * turb.turbulence));
    p.Angles += angVel * dt;
    p.State = min(p.State + dt * 0.04, 0.999);

    // Check horizontal box bounds (or lifted way above box ceiling).
    float2 relXZ = abs(p.Pos.xz - boxCenter.xz);
    if (relXZ.x > boxHalf.x || relXZ.y > boxHalf.z || p.Pos.y > boxCenter.y + boxHalf.y + 6.0)
    {
        uint h = leafHash(idx ^ (frameIndex * 1664525u + 374761393u));
        float2 candXZ;
        float groundY, stand;
        uint newSpecies;
        if (!findDeciduousCandidate(h, boxMin, boxSize, worldSeed, vistaFeatures, false,
            candXZ, groundY, stand, newSpecies))
        {
            Particles[idx] = makeDormantLeaf(boxCenter, p.Seed);
            return;
        }
        Particles[idx] = makeAirborneLeaf(candXZ, groundY, newSpecies, p.Seed, h, 5.0, 13.5, 0.0);
        return;
    }

    // Ground landing & natural pile settling.
    float groundY = sampleClipmapHeight(HeightAtlas, p.Pos.xz, 0u);
    float stand   = evalStandCoverage(p.Pos.xz, worldSeed, vistaFeatures);
    float3 gN     = sampleClipmapNormal(HeightAtlas, p.Pos.xz, 0u);
    float pileOff = evalPileOffset(p.Pos.xz, stand, p.Seed, gN.y, worldSeed);

    if (p.Pos.y <= groundY + pileOff)
    {
        p.Pos.y  = groundY + pileOff;
        p.Vel    = float3(0.0);
        p.State  = 1.0;
        p.Angles = float3(
            p.Angles.x,
            (frac(p.Seed * 23.7) - 0.5) * 0.36,
            (frac(p.Seed * 31.3) - 0.5) * 0.36);
    }

    Particles[idx] = p;
}
