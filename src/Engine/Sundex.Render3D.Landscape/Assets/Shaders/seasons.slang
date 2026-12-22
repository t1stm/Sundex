// Shared continuous seasonal curves and color/snow helpers (Season in [0, 4):
// 0 = Mid-winter, 1 = Spring, 2 = Summer baseline, 3 = Autumn).
// Kept in lockstep with Game/Seasons.cs so CPU RT/scene code and GPU shaders agree.
module seasons;

public static const float3 SnowAlbedo = float3(0.74, 0.79, 0.86);

public float wrapSeason(float season)
{
    return season - 4.0 * floor(season * 0.25);
}

public float seasonDistance(float a, float b)
{
    float d = abs(wrapSeason(a) - wrapSeason(b));
    return min(d, 4.0 - d);
}

public float seasonSnowWeight(float season)
{
    return smoothstep(0.78, 0.18, seasonDistance(season, 0.0));
}

public float seasonAlpineSnowWeight(float season)
{
    return smoothstep(1.38, 0.28, seasonDistance(season, 0.0));
}

public float seasonFrostWeight(float season)
{
    return smoothstep(0.88, 0.20, seasonDistance(season, 0.0));
}

public float seasonSpringWeight(float season)
{
    return smoothstep(0.68, 0.05, seasonDistance(season, 1.0));
}

public float seasonBlossomWeight(float season)
{
    float s = wrapSeason(season);
    return smoothstep(0.65, 0.92, s) * (1.0 - smoothstep(1.14, 1.48, s));
}

public float seasonAutumnWeight(float season)
{
    float s = wrapSeason(season);
    return smoothstep(2.25, 2.95, s) * (1.0 - smoothstep(3.45, 3.85, s));
}

public float seasonLeafFallWeight(float season)
{
    float s = wrapSeason(season);
    return smoothstep(2.45, 2.95, s) * (1.0 - smoothstep(3.35, 3.65, s));
}

// Coherent deterministic [-1, 1] per-tree phase offset derived from a tree-constant point (e.g. CrownCenter).
public float seasonTreePhase(float3 anchor)
{
    int3 q = int3(round(anchor * 4.0));
    uint h = uint(q.x) * 374761393u + uint(q.y) * 668265263u + uint(q.z) * 1442695041u + 0x9E3779B9u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    h ^= (h >> 16u);
    return float(h & 0xFFFFu) * (2.0 / 65535.0) - 1.0;
}

// Negative speciesOffset (e.g. Birch -0.18) advances the species earlier into spring leaf-out and autumn senescence.
public float seasonEffective(float season, float speciesOffset, float treeJitter)
{
    return wrapSeason(season - speciesOffset + treeJitter * 0.08);
}

// Deciduous leaf card scale in [0, 1] (0 = shed/omitted in winter, 0->1 regrowth in spring, 1->0 shedding in autumn).
// cardOffset is in [-1, 1] for per-card staggered bud burst and leaf drop.
public float seasonLeafScale(float effSeason, uint species, float cardOffset)
{
    if (species == 2u) return 1.0;
    float s = wrapSeason(effSeason);
    float off = cardOffset * 0.12;
    float grow = smoothstep(0.56 + off, 1.16 + off, s);
    float shedStart = 3.06 + off * 1.15;
    float shed = 1.0 - smoothstep(shedStart, shedStart + 0.34, s);
    return grow * shed;
}

// Species-tuned foliage albedo across spring, summer (exact baseline at effSeason in [1.70, 2.30]), autumn, and winter.
// variation is in [-1, 1] for per-tree / per-cluster hue variation.
public float3 seasonFoliageColor(float3 summerLeaf, uint species, float effSeason, float variation)
{
    float s = wrapSeason(effSeason);
    if (species == 2u)
    {
        float springW = seasonSpringWeight(s);
        float autumnW = seasonAutumnWeight(s);
        float3 col = lerp(summerLeaf, summerLeaf * float3(1.16, 1.30, 0.86), springW * 0.40);
        col = lerp(col, summerLeaf * float3(0.96, 0.92, 0.86), autumnW * 0.22);
        return col;
    }

    // Spring young foliage (bright fresh yellow-green).
    float springFresh = smoothstep(1.65, 1.02, s) * smoothstep(0.45, 0.84, s);
    float3 youngCol = species == 1u
        ? float3(0.185, 0.285, 0.042)
        : float3(0.140, 0.228, 0.036);
    float3 col = lerp(summerLeaf, youngCol, springFresh * 0.82);

    // Autumn senescence ramp (exact 0 for s <= 2.35 so Season == 2.0 matches summer baseline).
    float autumnRaw = saturate((s - 2.35) / 1.15);
    if (autumnRaw > 0.001)
    {
        float t = saturate(autumnRaw + variation * 0.16 * smoothstep(0.0, 0.25, autumnRaw));
        float3 autCol;
        if (species == 1u)
        {
            // Birch: summer green -> bright golden yellow -> warm amber -> dry ochre-brown.
            float3 gold  = float3(0.460, 0.330, 0.034);
            float3 amber = float3(0.390, 0.205, 0.026);
            float3 ochre = float3(0.195, 0.105, 0.034);
            if (t < 0.45)
                autCol = lerp(summerLeaf, gold, t / 0.45);
            else if (t < 0.80)
                autCol = lerp(gold, amber, (t - 0.45) / 0.35);
            else
                autCol = lerp(amber, ochre, (t - 0.80) / 0.20);
        }
        else
        {
            // Oak: summer green -> warm gold -> fiery orange/crimson -> deep russet brown.
            float3 gold = float3(0.340, 0.215, 0.030);
            float3 crimson = lerp(float3(0.350, 0.125, 0.022), float3(0.310, 0.068, 0.020), saturate(0.5 + variation * 0.5));
            float3 russet = float3(0.165, 0.066, 0.026);
            if (t < 0.40)
                autCol = lerp(summerLeaf, gold, t / 0.40);
            else if (t < 0.72)
                autCol = lerp(gold, crimson, (t - 0.40) / 0.32);
            else
                autCol = lerp(crimson, russet, (t - 0.72) / 0.28);
        }
        col = autCol;
    }

    return col;
}

// Seasonal leaf backlighting transmission tint (summer == float3(1.80, 1.38, 0.52) baseline).
public float3 seasonLeafTransmissionTint(float season, uint species)
{
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float frostW = seasonFrostWeight(season);
    float3 tint = float3(1.80, 1.38, 0.52);
    tint = lerp(tint, float3(1.92, 1.54, 0.44), springW * 0.85);
    if (species != 2u)
        tint = lerp(tint, float3(1.98, 1.12, 0.32), autumnW);
    else
        tint = lerp(tint, float3(1.18, 1.22, 1.15), frostW * 0.75);
    return tint;
}

// Crack-free upward stem snow accumulation mask shared by stem depth/shadow/forward shaders.
public float seasonStemSnowMask(float3 worldPos, float3 normal, float season)
{
    float snowW = seasonSnowWeight(season);
    if (snowW <= 0.001) return 0.0;
    float up = smoothstep(0.32, 0.78, normal.y);
    float n = 0.5 + 0.5 * sin(worldPos.x * 2.7 + worldPos.z * 2.3) * cos(worldPos.y * 3.1 - worldPos.x * 1.9);
    return saturate(up * snowW * (0.68 + 0.45 * n));
}

// Ground/terrain/proxy snow cover modulated by winter weight, dynamic alpine snowline, slope, canopy shelter, and noise.
// Returns exact 0.0 everywhere at Season == 2.0 (summer baseline).
public float seasonGroundSnowCover(float season, float height, float normalY, float canopyShelter, float noise01,
    float snowLine = 240.0)
{
    float snowW = seasonSnowWeight(season);
    float alpineW = seasonAlpineSnowWeight(season);
    if (snowW <= 0.001 && alpineW <= 0.001) return 0.0;

    float snowline = snowLine - 95.0 * alpineW;
    float alpineFactor = alpineW * smoothstep(snowline - 22.0, snowline + 38.0, height + (noise01 - 0.5) * 28.0);
    float baseSnow = max(snowW, alpineFactor);
    float slopeMask = smoothstep(0.62, 0.86, normalY);
    float shelterPenalty = canopyShelter * 0.28;
    float patch = (noise01 - 0.5) * 0.34;
    return smoothstep(0.18, 0.62, baseSnow * slopeMask - shelterPenalty + patch);
}

// Analytic meadow tint multiplier for pre-baked summer proxy tiles (1.0 at Season == 2.0).
public float3 seasonMeadowProxyTint(float season)
{
    float springW = seasonSpringWeight(season);
    float autumnW = seasonAutumnWeight(season);
    float snowW = seasonSnowWeight(season);
    float3 tint = float3(1.0, 1.0, 1.0);
    tint = lerp(tint, float3(1.04, 1.14, 0.88), springW * 0.75);
    tint = lerp(tint, float3(1.38, 1.02, 0.56), autumnW * 0.85);
    tint = lerp(tint, float3(1.18, 0.94, 0.62), snowW * 0.75);
    return tint;
}
