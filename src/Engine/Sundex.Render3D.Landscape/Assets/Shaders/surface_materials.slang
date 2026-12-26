module surface_materials;

import r3d_lighting;
import surface_noise;
import level_data;
import tree_bark;

public struct ProceduralSurface
{
    public Surface Lighting;
    public float AmbientOcclusion;
    public float Height;
    public float Displacement;
    public float Cover; // of moss and litter, over the ground's bare soil
};

ProceduralSurface materialSurface(float3 albedo, float3 normal, float roughness, float ao, float height, float coarseHeight)
{
    ProceduralSurface result;
    result.Lighting.BaseColor = albedo;
    result.Lighting.Normal = normal;
    result.Lighting.Roughness = clamp(roughness, 0.045, 1.0);
    result.Lighting.Alpha = 1.0;
    result.Lighting.Metallic = 0.0;
    result.Lighting.Emissive = 0.0;
    result.AmbientOcclusion = ao;
    result.Height = height;
    result.Displacement = coarseHeight;
    result.Cover = 1.0;
    return result;
}

struct GroundBase
{
    float Soil;
    float Moss;
    float Cover;
    float Undulation;
};

// Round clods or pebbles, the height of one around each feature point.
struct ClodLayer
{
    float Fade;
    FeaturePoints Points;

    static ClodLayer around(float2 p, float footprint)
    {
        ClodLayer layer;
        layer.Fade = frequencyFade(footprint);
        layer.Points = (FeaturePoints)0;
        if (layer.Fade > 0.0) layer.Points = FeaturePoints::around(p);
        return layer;
    }

    float height(float2 offset)
    {
        if (Fade <= 0.0) return 0.20;
        float clod = min(0.82, 1.0 - smoothstep(0.06, 0.60, Points.nearest(offset))) / 0.82;
        return lerp(0.20, clod, Fade);
    }
};

// The ground's slow layers around a point. Its height is read at several points a few centimeters apart, over which these
// are as good as straight, so they are computed once and extended along their slope.
struct GroundField
{
    float2 P;
    float Footprint;
    float Understory;
    uint Octaves;
    float2x2 WarpSlope;
    float3 Undulation; // value and slope
    float3 Patches;
    ClodLayer Clods;
    ClodLayer Pebbles;

    static GroundField around(float2 p, float footprint, SurfaceMaterialSettings settings, float understory)
    {
        GroundField field;
        field.P = p;
        field.Footprint = footprint;
        field.Understory = understory;
        field.Octaves = settings.NoiseOctaves;
        uint slowOctaves = min(settings.NoiseOctaves, 2u);
        DomainWarp warp = DomainWarp::at(p * 0.32, slowOctaves, footprint * 0.32);
        float2 q = p + settings.WarpStrength * warp.Shift;
        field.WarpSlope = settings.WarpStrength * 0.32 * warp.Slope;
        field.Undulation = surfaceFbmSlope(q * 0.23, slowOctaves, footprint * 0.23) * float3(1.0, 0.23, 0.23);
        field.Patches = understory > 0.0
            ? surfaceFbmSlope(q * 0.11 + float2(37.8, 41.1), min(settings.NoiseOctaves, 3u), footprint * 0.11) * float3(1.0, 0.11, 0.11)
            : float3(0.0);
        field.Clods = ClodLayer::around(q * 0.93, footprint * 0.93);
        field.Pebbles = ClodLayer::around(detailPlane(p) * 3.10 + 19.35, footprint * 3.10);
        return field;
    }

    // Keeps fine detail isotropic and rotates its lattice away from the coarser clods.
    static float2 detailPlane(float2 p)
    {
        return float2(dot(p, float2(0.8, 0.6)), dot(p, float2(-0.6, 0.8)));
    }

    GroundBase base(float2 offset)
    {
        float2 warped = offset + mul(WarpSlope, offset);
        GroundBase base;
        base.Undulation = extend(Undulation, warped);
        base.Soil = 0.31 + 0.29 * base.Undulation + (Clods.height(warped * 0.93) - 0.20) * lerp(0.10, 0.26, base.Undulation);
        base.Moss = 0.46 + base.Undulation * 0.17;
        base.Cover = smoothstep(0.29, 0.64, extend(Patches, warped) + 0.08) * Understory;
        return base;
    }
};

float mossBlend(float soil, float moss, float cover)
{
    // Soil protrudes wherever its clods stand above the moss layer.
    return smoothstep(-0.055, 0.066, moss - soil - (1.0 - cover) * 0.38) * smoothstep(0.05, 0.45, cover);
}

float groundCoarseHeight(GroundBase base)
{
    return lerp(base.Soil, base.Moss, mossBlend(base.Soil, base.Moss, base.Cover));
}

float2 litterStamp(float2 p)
{
    int2 cell = int2(floor(p));
    float2 variation = hashPair(cell + int2(97, 37));
    if (variation.x < 0.31) return 0.0;

    // Every stamp fits inside its cell, so crossing cell boundaries introduces no discontinuity.
    float2 delta = frac(p) - (0.32 + 0.36 * hashPair(cell + int2(17, 81)));
    float s, c;
    sincos(variation.y * 6.2831853, s, c);
    float2 q = float2(dot(delta, float2(c, s)), dot(delta, float2(-s, c)));
    float2 size = hashPair(cell + int2(51, 11));
    q /= lerp(0.68, 1.12, size.x);
    q.y += 0.018 * sin(q.x * 17.0);

    float h;
    if (variation.x > 0.79)
    {
        float leaf = abs(q.x) / 0.23 + abs(q.y) / 0.091;
        h = (1.0 - smoothstep(0.44, 1.0, leaf)) * (0.78 + 0.22 * smoothstep(0.0, 0.02, abs(q.y)));
    }
    else if (variation.x > 0.53)
    {
        // A twig or exposed root with round ends and a taper.
        float rod = length(float2(max(0.0, abs(q.x) - 0.202), q.y));
        h = (1.0 - smoothstep(0.007, 0.032, rod)) * (0.75 + 0.25 * q.x / 0.234);
    }
    else
    {
        float fibre = abs(abs(q.y + q.x * 0.09) - 0.022);
        h = (1.0 - smoothstep(0.003, 0.013, fibre)) * (1.0 - smoothstep(0.10, 0.23, abs(q.x)));
    }
    return float2(h * lerp(0.09, 0.23, size.y), variation.x);
}

struct GroundHeight
{
    float Full;
    float Coarse;
    float Moss;
    float Pebble;
    float2 Litter;
};

GroundHeight sampleGroundHeight(GroundField field, float2 offset)
{
    GroundBase base = field.base(offset);
    float2 p = field.P + offset;
    float footprint = field.Footprint;
    float2 detail = GroundField::detailPlane(p);
    float pebble = field.Pebbles.height(GroundField::detailPlane(offset) * 3.10);
    float grit = surfaceFbm(detail * 6.3, field.Octaves, footprint * 6.3);
    float gravel = smoothstep(0.37, 0.68, base.Undulation) * smoothstep(0.29, 0.63, grit);
    float soil = base.Soil + (pebble - 0.20) * lerp(0.065, 0.19, gravel) + (grit - 0.5) * 0.25;
    float moss = base.Moss;
    if (base.Cover > 0.0)
    {
        float matFade = frequencyFade(footprint * 2.1);
        moss += (surfacePerlin(detail * 2.1 + 9.17) - 0.5) * 0.13 * matFade + (grit - 0.5) * 0.15;
    }

    GroundHeight h;
    h.Coarse = groundCoarseHeight(base);
    h.Moss = mossBlend(soil, moss, base.Cover);
    h.Pebble = smoothstep(0.50, 0.90, pebble) * gravel * (1.0 - h.Moss);
    h.Litter = 0.0;
    float stampFade = frequencyFade(footprint * 8.0) * field.Understory;
    if (stampFade > 0.0)
    {
        h.Litter = litterStamp(p * 1.54);
        h.Litter.x *= stampFade;
    }
    h.Full = saturate(lerp(soil, moss, h.Moss) + h.Litter.x);
    return h;
}

// The ground's height where a view ray meets it, with its slope and how deep it lies between its surroundings.
struct GroundRelief
{
    GroundHeight Height;
    float2 Gradient;
    float Cavity;
    float AmbientOcclusion;
};

GroundRelief sampleGroundRelief(float2 worldXZ, float pixelSize, float3 normal, float3 toCamera, float distance,
    SurfaceMaterialSettings settings, int seed, float understory)
{
    float scale = max(settings.Scale, 0.01);
    GroundField field = GroundField::around(worldXZ * scale + 256.0 * hashPair(int2(seed, 19)), pixelSize * scale,
        settings, understory);
    float2 shift = 0.0;
    if (distance < 18.0 && settings.DisplacementHeight > 0.0 && dot(toCamera, normal) > 0.15)
    {
        float coarse = groundCoarseHeight(field.base(0.0));
        shift = surfaceParallax((coarse - 0.5) * settings.DisplacementHeight, distance, toCamera, normal).xz * scale;
    }

    float stride = clamp(pixelSize * 0.5, 0.02 / scale, 0.14 / scale);
    float2 x = float2(stride * scale, 0.0);
    float2 y = x.yx;
    float2 lo = float2(sampleGroundHeight(field, shift - x).Full, sampleGroundHeight(field, shift - y).Full);
    float2 hi = float2(sampleGroundHeight(field, shift + x).Full, sampleGroundHeight(field, shift + y).Full);
    GroundRelief relief;
    relief.Height = sampleGroundHeight(field, shift);
    relief.Gradient = heightGradient(lo, hi, float2(stride));
    relief.Cavity = heightCavity(relief.Height.Full, lo, hi);
    relief.AmbientOcclusion = 1.0 - min(0.65, (2.5 + 2.5 * understory) * relief.Cavity + 0.65 * max(0.0, 0.54 - relief.Height.Full));
    return relief;
}

public ProceduralSurface evaluateGroundSurface(
    float2 worldXZ, float pixelSize, float3 normal, float3 toCamera, float distance,
    SurfaceMaterialSettings settings, int seed, float understory)
{
    GroundRelief relief = sampleGroundRelief(worldXZ, pixelSize, normal, toCamera, distance, settings, seed, understory);
    GroundHeight h = relief.Height;

    float lightness = smoothstep(0.25, 0.84, h.Full);
    float3 dirt = lerp(float3(0.055, 0.028, 0.014), float3(0.175, 0.105, 0.054), lightness);
    dirt = lerp(dirt, float3(0.182, 0.155, 0.114), h.Pebble * 0.70);
    float3 moss = lerp(float3(0.027, 0.045, 0.010), float3(0.094, 0.137, 0.032), lightness);
    float3 litter = h.Litter.y > 0.79 ? float3(0.23, 0.104, 0.036)
                  : h.Litter.y > 0.53 ? float3(0.14, 0.074, 0.032) : float3(0.24, 0.184, 0.088);
    float3 albedo = lerp(lerp(dirt, moss, h.Moss), litter, smoothstep(0.012, 0.16, h.Litter.x));
    float roughness = 0.82 + 0.17 * lightness - 0.12 * h.Pebble + 0.18 * relief.Cavity;
    float3 bumped = heightToNormal(normal, float3(relief.Gradient.x, 0.0, relief.Gradient.y), settings.NormalIntensity);

    ProceduralSurface surface = materialSurface(albedo, bumped, roughness, relief.AmbientOcclusion, h.Full, h.Coarse);
    surface.Cover = max(h.Moss, smoothstep(0.012, 0.16, h.Litter.x));
    return surface;
}

public ProceduralSurface evaluateGroundSurfaceRecord(
    float2 worldXZ, float pixelSize, float3 normal, float3 toCamera, float distance,
    SurfaceMaterialGpu mat, int seed, float understory)
{
    SurfaceMaterialSettings settings;
    settings.Scale = max(mat.Scale, 0.01);
    settings.WarpStrength = mat.WarpStrength;
    settings.DisplacementHeight = mat.DisplacementHeight;
    settings.NormalIntensity = mat.NormalIntensity;
    settings.NoiseOctaves = max(mat.NoiseOctaves, 1u);
    settings.Pad0 = 0u; settings.Pad1 = 0u; settings.Pad2 = 0u;

    GroundRelief relief = sampleGroundRelief(worldXZ, pixelSize, normal, toCamera, distance, settings, seed, understory);
    GroundHeight h = relief.Height;

    float lightness = smoothstep(0.25, 0.84, h.Full);
    float3 baseCol = lerp(mat.LowColorRoughness.rgb, mat.HighColorGrass.rgb, lightness);
    baseCol = lerp(baseCol, mat.AccentColorTrees.rgb, h.Pebble * 0.55);
    float3 moss = lerp(mat.LowColorRoughness.rgb * 0.65, mat.HighColorGrass.rgb * 1.10, lightness);
    float3 litter = mat.AccentColorTrees.rgb * (h.Litter.y > 0.79 ? 1.15 : (h.Litter.y > 0.53 ? 0.75 : 1.0));
    float3 albedo = lerp(lerp(baseCol, moss, h.Moss * understory), litter, smoothstep(0.012, 0.16, h.Litter.x) * understory);
    float roughness = clamp(mat.LowColorRoughness.w + 0.12 * (lightness - 0.5) - 0.10 * h.Pebble + 0.16 * relief.Cavity, 0.45, 0.99);
    float3 bumped = heightToNormal(normal, float3(relief.Gradient.x, 0.0, relief.Gradient.y), settings.NormalIntensity);

    ProceduralSurface surface = materialSurface(albedo, bumped, roughness, relief.AmbientOcclusion, h.Full, h.Coarse);
    surface.Cover = max(h.Moss, smoothstep(0.012, 0.16, h.Litter.x));
    return surface;
}

static const float BarkCavityStrength = 0.72;
static const float BarkCavityAlbedo = 0.32;
static const float BarkMacroRelief = 1.75;

float barkFootprint(float2 footprint)
{
    return max(footprint.x, footprint.y);
}

// Grooves along the stem, one in each strip around it, with varied widths and spacing.
struct Furrows
{
    float3 Center; // of the grooves in the nearest three strips, from the point they were computed around
    float3 Width;
    float3 Depth;

    static Furrows around(float x, int period)
    {
        int strip = int(floor(x));
        Furrows furrows;
        [unroll]
        for (int i = 0; i < 3; ++i)
        {
            int site = ((strip + i - 1) % period + period) % period;
            float2 variation = hashPair(int2(site, 53));
            furrows.Center[i] = float(i) - 0.82 + 0.64 * variation.x - frac(x);
            furrows.Width[i] = lerp(0.07, 0.27, variation.y);
            furrows.Depth[i] = lerp(0.46, 1.0, variation.y);
        }
        return furrows;
    }

    float groove(float offset)
    {
        float3 cut = (1.0 - smoothstep(Width * 0.14, Width, abs(offset - Center))) * Depth;
        return max(cut.x, max(cut.y, cut.z));
    }
};

struct BarkHeight
{
    float Full;
    float Coarse;
    float Lenticel;
    float Peel;
};

// Bark's slow layers around a point, like GroundField for the ground.
struct BarkField
{
    float2 P;
    float2 Footprint;
    int Period;
    uint Octaves;
    float BaseMask;
    float2 Warp;
    float2x2 WarpSlope;
    float3 Undulation;   // value and slope, as all of these
    float3 LenticelSpacing;
    float LenticelFade;
    float3 Paper;

    static BarkField around(float2 p, float2 footprint, int period, float baseMask, SurfaceMaterialSettings settings)
    {
        BarkField field = (BarkField)0;
        field.P = p;
        field.Footprint = footprint;
        field.Period = period;
        field.Octaves = settings.NoiseOctaves;
        field.BaseMask = baseMask;
        float pixel = barkFootprint(footprint);
        uint slowOctaves = min(settings.NoiseOctaves, 2u);
        DomainWarp warp = DomainWarp::at(p, slowOctaves, pixel, period);
        field.Warp = settings.WarpStrength * warp.Shift;
        field.WarpSlope = settings.WarpStrength * warp.Slope;
        float2 q = p + field.Warp;
        field.Undulation = surfaceFbmSlope(q, slowOctaves, pixel, period);
        field.LenticelFade = frequencyFade(barkFootprint(footprint * float2(1.0, 27.0)));
        if (field.LenticelFade > 0.0)
            field.LenticelSpacing = surfacePerlinSlope(p * float2(2.0, 3.2) + float2(37.91, 48.51), period * 2) * float3(1.0, 2.0, 3.2);
        field.Paper = surfacePerlinSlope(q * float2(2.0, 2.7) + 0.37, period * 2) * float3(1.0, 2.0, 2.7);
        return field;
    }

    float coarseHeight(float2 offset, out float2 warped)
    {
        warped = offset + mul(WarpSlope, offset);
        return 0.52 + 0.24 * (extend(Undulation, warped) - 0.5);
    }

    static const float2 GrainScale = float2(8.0, 28.0);
    static const float2 StreakScale = float2(1.0, 27.0);
    static const float2 StreakWarp = float2(0.7, 1.3);
    static const float2 StreakOffset = float2(12.37, 7.11);

    BarkHeight sample(float2 offset)
    {
        float2 warped;
        float coarse = coarseHeight(offset, warped);
        float2 p = P + offset;
        float grain = surfaceFbm(p * GrainScale, Octaves, barkFootprint(Footprint * GrainScale), Period * int(GrainScale.x)) - 0.5;
        float streak = 0.0;
        if (LenticelFade > 0.0)
        {
            float2 streakPos = p * StreakScale + (Warp + warped - offset) * StreakWarp;
            streak = surfacePerlin(streakPos + StreakOffset, Period);
        }
        return combine(offset, coarse, warped, grain, streak);
    }

    BarkHeight combine(float2 offset, float coarse, float2 warped, float grain, float streak)
    {
        BarkHeight h;
        h.Coarse = coarse;
        h.Lenticel = 0.0;
        if (LenticelFade > 0.0)
            h.Lenticel = smoothstep(0.63, 0.81, streak) * smoothstep(0.35, 0.62, extend(LenticelSpacing, offset)) * LenticelFade;
        float paper = extend(Paper, warped);
        h.Peel = BaseMask * smoothstep(0.52, 0.72, paper);
        float curl = BaseMask * smoothstep(0.43, 0.56, paper) * (1.0 - smoothstep(0.56, 0.66, paper));
        h.Full = saturate(coarse + grain * (0.18 + 0.32 * h.Peel) + 0.10 * curl - 0.18 * h.Peel - 0.19 * h.Lenticel);
        return h;
    }

    // The centered differences of sample's Full height, `step` to each side. The fine noise is evaluated once and
    // extended along its slope, like the slow layers.
    float2 difference(float2 step)
    {
        float3 grain = surfaceFbmSlope(P * GrainScale, Octaves, barkFootprint(Footprint * GrainScale), Period * int(GrainScale.x))
            * float3(1.0, GrainScale);
        float3 streak = 0.0;
        if (LenticelFade > 0.0)
        {
            streak = surfacePerlinSlope(P * StreakScale + Warp * StreakWarp + StreakOffset, Period);
            streak.yz = streak.yz * StreakScale + mul(streak.yz * StreakWarp, WarpSlope);
        }
        float2 lower, upper;
        [unroll]
        for (int axis = 0; axis < 2; ++axis)
        {
            float2 offset = axis == 0 ? float2(step.x, 0.0) : float2(0.0, step.y);
            float2 warped;
            float coarse = coarseHeight(offset, warped);
            upper[axis] = combine(offset, coarse, warped, extend(grain, offset) - 0.5, extend(streak, offset)).Full;
            coarse = coarseHeight(-offset, warped);
            lower[axis] = combine(-offset, coarse, warped, extend(grain, -offset) - 0.5, extend(streak, -offset)).Full;
        }
        return upper - lower;
    }
};

struct BarkMacroPoint
{
    float2 Uv;        // x = turns around the stem, y = metres along it
    float2 Footprint; // pixel size in Uv units
    float Seed;
    uint Species;
    bool Trunk;
};

struct BarkMacro
{
    float Height; // metres
    float Cavity;
    float3 Tint;  // multiplies the fine albedo, averages about 1
    float4 Cover; // rgb replaces albedo by a
};

// Noise in `around` cells per turn (closes the seam) and `along` cells per metre: its value, and its slope over Uv.
float3 barkMacroNoise(BarkMacroPoint at, int around, float along, float offset)
{
    float2 scale = float2(float(around), along);
    float fade = frequencyFade(barkFootprint(at.Footprint * scale));
    if (fade <= 0.0) return float3(0.5, 0.0, 0.0);
    float2 p = at.Uv * scale + float2(at.Seed * 17.3 + offset, at.Seed * 41.9 + offset);
    return lerp(float3(0.5, 0.0, 0.0), surfacePerlinSlope(p, around) * float3(1.0, scale), fade);
}

// The macro layer around a point. Its slow noise is extended along its slope to the points that give the relief's slope.
struct BarkMacroField
{
    BarkMacroPoint At;
    float3 Ragged; // birch: the top edge of the rough bark, and the peeling bands
    float3 Peel;
    float2 ScarRandom;
    float2 ScarLocal;
    float ScarFade;
    int FurrowCount; // around the stem
    float FurrowFade;
    float3 FurrowWarp;
    float3 FurrowDepth;
    Furrows Strips;
    float Tone;
    float Damp;
    float Moss;

    // Rough bark covers the bottom 1..2 m of a birch, with a ragged top edge. The paper marks above stay off it.
    float roughBark(float2 offset)
    {
        return 1.0 - smoothstep(0.6, 1.5, At.Uv.y + offset.y + (extend(Ragged, offset) - 0.5) * 1.4);
    }

    static BarkMacroField around(BarkMacroPoint at)
    {
        BarkMacroField field = (BarkMacroField)0;
        field.At = at;
        bool birch = at.Species == 1u;
        bool oak = at.Species == 0u;
        if (birch)
        {
            field.Tone = barkMacroNoise(at, 5, 2.2, 3.1).x;
            if (!at.Trunk) return field;
            field.Ragged = barkMacroNoise(at, 7, 1.6, 11.7);
            field.Peel = barkMacroNoise(at, 3, 3.2, 61.3);

            // Branch-shedding scars: at most one per 0.5 x 0.7 m cell, 15..30 cm wide.
            float2 grid = float2(at.Uv.x * 3.0, at.Uv.y / 0.7);
            int2 cell = int2(floor(grid));
            cell.x = (cell.x % 3 + 3) % 3;
            field.ScarRandom = hashPair(cell + int2(int(at.Seed * 977.0), 71));
            field.ScarLocal = frac(grid) - float2(0.5, 0.3 + 0.4 * field.ScarRandom.y);
            // Cutoff is about 133 x divisor metres (12 m at 0.09), so 0.24 keeps scars to about 32 m.
            field.ScarFade = field.ScarRandom.x < 0.55 ? frequencyFade(at.Footprint.y / 0.24) : 0.0;
        }

        // Furrows are strips running along the stem, so they cannot close into loops.
        // Only the circumferential footprint filters them: they barely change along the stem.
        field.FurrowCount = oak ? 8 : 10;
        field.FurrowFade = birch && field.roughBark(0.0) <= 0.0 ? 0.0 : frequencyFade(at.Footprint.x * float(field.FurrowCount));
        if (field.FurrowFade > 0.0)
        {
            static const float3 Middle = float3(0.5, 0.0, 0.0);
            if (birch)
            {
                field.FurrowWarp = 0.7 * (barkMacroNoise(at, 5, 1.2, 23.9) - Middle);
                field.FurrowDepth = barkMacroNoise(at, 10, 1.0, 37.3);
            }
            else
            {
                // Two octaves of sideways warp make each furrow wander and fray.
                field.FurrowWarp = 1.1 * (barkMacroNoise(at, 4, oak ? 1.1 : 2.4, 5.3) - Middle)
                                 + 0.45 * (barkMacroNoise(at, field.FurrowCount, oak ? 4.0 : 7.0, 13.7) - Middle);
                field.FurrowDepth = barkMacroNoise(at, field.FurrowCount, oak ? 1.2 : 3.5, 23.9);
            }
            field.Strips = Furrows::around(at.Uv.x * float(field.FurrowCount) + field.FurrowWarp.x + at.Seed * 17.3, field.FurrowCount);
        }
        if (birch) return field;

        field.Tone = barkMacroNoise(at, field.FurrowCount, oak ? 2.5 : 5.0, 61.3).x;
        field.Damp = barkMacroNoise(at, 9, 0.45, 31.1).x;
        field.Moss = barkMacroNoise(at, 7, 0.8, 47.7).x;
        return field;
    }

    float furrow(float2 offset, float shallowest)
    {
        return Strips.groove(offset.x * float(FurrowCount) + dot(FurrowWarp.yz, offset))
            * smoothstep(shallowest, 0.64, extend(FurrowDepth, offset));
    }

    // The offset is in Uv units. The tints don't change with it.
    BarkMacro sample(float2 offset)
    {
        BarkMacro m;
        m.Height = 0.0;
        m.Cavity = 0.0;
        m.Tint = float3(1.0);
        m.Cover = float4(0.0);

        if (At.Species == 1u)
        {
            // Warm and cool peeling patches.
            m.Tint = lerp(float3(0.94, 0.96, 0.99), float3(1.03, 1.01, 0.98), smoothstep(0.35, 0.65, Tone));
            if (!At.Trunk) return m;

            float base = roughBark(offset);
            float paper = 1.0 - base;

            // Horizontal peeling bands: few turns around, several per metre along the stem.
            float lift = smoothstep(0.40, 0.62, extend(Peel, offset));
            m.Height += 0.0075 * (lift - 0.5) * paper;
            m.Cavity = 0.22 * (1.0 - lift) * paper;
            m.Tint *= lerp(float3(1.0), lerp(float3(0.91, 0.93, 0.96), float3(1.07, 1.06, 1.04), lift), paper);

            if (ScarFade > 0.0)
            {
                // Metres on a 1.5 m girth.
                float2 position = float2(ScarLocal.x / 3.0 * 1.5, ScarLocal.y * 0.7) + offset * float2(1.5, 1.0);
                float halfWidth = 0.075 + 0.075 * ScarRandom.y;
                float droop = position.y + 0.30 * abs(position.x); // chevron
                float d = length(float2(position.x / halfWidth, droop / 0.035));
                float scar = (1.0 - smoothstep(0.55, 1.0, d)) * ScarFade * paper;
                m.Cover = float4(0.065, 0.060, 0.055, 0.37 * scar);
                m.Height -= 0.005 * scar;
                m.Cavity = max(m.Cavity, 0.22 * scar);
            }

            if (base > 0.0)
            {
                float groove = FurrowFade > 0.0 ? furrow(offset, 0.30) * FurrowFade : 0.0;
                float3 grey = float3(0.105, 0.098, 0.090) * (1.0 - 0.40 * groove);
                m.Cover = float4(lerp(m.Cover.rgb, grey, base), max(m.Cover.a, 0.94 * base));
                m.Height -= 0.010 * groove * base;
                m.Cavity = max(m.Cavity, 0.28 * groove * base);
            }
            return m;
        }

        bool oak = At.Species == 0u;
        float g = 0.0;
        float groove = 0.0;
        if (FurrowFade > 0.0)
        {
            float depth = furrow(offset, 0.32);
            groove = depth * FurrowFade;
            g = (depth - 0.1) * FurrowFade; // centred on the mean, so filtering keeps the average brightness
        }
        m.Height = (oak ? -0.012 : -0.008) * g;
        m.Cavity = 0.22 * groove;
        m.Tint = float3(1.0 - 0.30 * g + 0.20 * (Tone - 0.5));

        // Faint vertical moisture (darker) and lichen or moss (grey-green) streaks.
        m.Tint *= 1.0 - 0.28 * smoothstep(0.58, 0.76, Damp);
        m.Cover = float4(0.085, 0.125, 0.055, 0.45 * smoothstep(0.60, 0.78, Moss) * (1.0 - groove));
        if (!At.Trunk)
        {
            // Thin stems would show the same furrows stretched and heavy.
            m.Height *= 0.35;
            m.Cavity *= 0.35;
            m.Tint = lerp(float3(1.0), m.Tint, 0.35);
            m.Cover.a *= 0.35;
        }
        return m;
    }
};

public ProceduralSurface evaluateBarkSurface(
    float3 barkCoord, float2 pixelSize, float seed, uint species, bool trunk,
    float3 normal, float3 tangent, float3 toCamera, float distance, float4 barkColor, SurfaceMaterialSettings settings,
    BakedBark baked, float pixelAngle)
{
    float3 bitangent = cross(normal, tangent);
    BarkFine fine = HasBakedBark(species)
        ? bakedBark(baked, species, normal, tangent, bitangent, barkColor)
        : birchBark(barkCoord, pixelSize, seed, trunk, normal, tangent, toCamera, distance, barkColor, settings);
    float3 albedo = fine.Albedo;
    float3 bumped = fine.Normal;
    float ao = fine.AmbientOcclusion;
    float crevice = fine.Crevice;
    float roughness = fine.Roughness;
    float2 metresPerUv = float2(max(barkCoord.z, 0.06), 1.0);

    // Macro layer: centimetre-to-decimetre structure that stays resolvable after the fine marks filter out.
    float macroWeight = 1.0 - smoothstep(40.0, 50.0, distance);
    if (macroWeight > 0.0)
    {
        BarkMacroPoint at;
        at.Uv = barkCoord.xy;
        at.Footprint = pixelSize;
        at.Seed = seed;
        at.Species = species;
        at.Trunk = trunk;
        BarkMacroField macro = BarkMacroField::around(at);
        // The baked bark has furrows of its own, until they are too small to see.
        if (HasBakedBark(species)) macro.FurrowFade *= smoothstep(0.004, 0.016, distance * pixelAngle);
        BarkMacro m = macro.sample(0.0);
        // The step follows the pixel but never drops below 12 mm, so broad grooves keep a slope.
        float2 metres = max(pixelSize * metresPerUv, float2(0.012));
        float2 d = metres / metresPerUv;
        float left = macro.sample(float2(-d.x, 0.0)).Height;
        float right = macro.sample(float2(d.x, 0.0)).Height;
        float below = macro.sample(float2(0.0, -d.y)).Height;
        float above = macro.sample(float2(0.0, d.y)).Height;
        float2 slope = heightGradient(float2(left, below), float2(right, above), metres);
        bumped = heightToNormal(bumped, tangent * slope.x + bitangent * slope.y, macroWeight * BarkMacroRelief);
        // Fine bark leads up close on oak and spruce; macro colour reaches full strength by 14 m.
        float colourWeight = macroWeight * (species == 1u ? 1.0 : lerp(0.45, 1.0, smoothstep(4.0, 14.0, distance)));
        albedo = lerp(albedo, albedo * m.Tint, colourWeight);
        albedo = lerp(albedo, m.Cover.rgb, m.Cover.a * colourWeight);
        ao *= 1.0 - 1.35 * m.Cavity * colourWeight;
        crevice = max(crevice, saturate(m.Cavity * colourWeight * 2.0));
        // Filtered-out fine relief becomes roughness, so distant trunks do not turn glossy.
        float lost = 1.0 - frequencyFade(barkFootprint(pixelSize * settings.Scale * 2.0));
        roughness += 0.10 * lost * macroWeight;
    }
    return materialSurface(albedo * (1.0 - BarkCavityAlbedo * crevice), bumped, roughness, ao, fine.Height, fine.Coarse);
}

// The bark's look up close, before the macro layer.
struct BarkFine
{
    float3 Albedo;
    float3 Normal;
    float Roughness;
    float AmbientOcclusion;
    float Crevice;
    float Height;
    float Coarse;
};

BarkFine bakedBark(BakedBark baked, uint species, float3 normal, float3 tangent, float3 bitangent, float4 barkColor)
{
    BarkFine fine;
    float plate = smoothstep(0.22, 0.78, baked.Height);
    float3 deep = barkColor.rgb * float3(0.46, 0.36, 0.27);
    // The oldest cork on top has greyed, and what has flaked off shows the browner layers below.
    float3 weathered = barkColor.rgb * lerp(float3(1.05, 0.95, 0.84), float3(2.15, 2.28, 2.52), baked.Tone);
    if (species == 2u)
    {
        // A spruce sheds its grey scales, and the bark under them is redder.
        deep = barkColor.rgb * float3(0.66, 0.54, 0.48);
        weathered = barkColor.rgb * lerp(float3(0.92, 1.02, 1.10), float3(1.62, 2.12, 2.72), baked.Tone);
    }
    fine.Albedo = lerp(deep, weathered, plate);
    fine.Normal = normalize(tangent * baked.Normal.x + bitangent * baked.Normal.y + normal * baked.Normal.z);
    fine.Roughness = barkColor.w;
    fine.AmbientOcclusion = baked.Occlusion;
    fine.Crevice = saturate(1.0 - baked.Occlusion);
    fine.Height = baked.Height;
    fine.Coarse = baked.Height;
    return fine;
}

// Birch: smooth paper with dark streaks across it, peeling near the ground.
BarkFine birchBark(
    float3 barkCoord, float2 pixelSize, float seed, bool trunk,
    float3 normal, float3 tangent, float3 toCamera, float distance, float4 barkColor, SurfaceMaterialSettings settings)
{
    int period = int(clamp(round(settings.Scale), 1.0, 128.0));
    float axialScale = float(period) * 0.14;
    float2 scale = float2(float(period), axialScale);
    float2 p = (barkCoord.xy + float2(seed, seed * 31.7)) * scale;
    float2 footprint = pixelSize * scale;
    float3 bitangent = cross(normal, tangent);
    float2 metresPerUv = float2(max(barkCoord.z, 0.06), 1.0);

    float baseMask = trunk ? 1.0 - smoothstep(0.22, 1.45, barkCoord.y) : 0.0;
    BarkField field = BarkField::around(p, footprint, period, baseMask, settings);
    float2 shift = 0.0;
    if (distance < 12.0 && settings.DisplacementHeight > 0.0 && dot(toCamera, normal) > 0.15)
    {
        float2 warped;
        float coarse = field.coarseHeight(0.0, warped);
        // Bark has its own 8..12 m fade, so pass distance 0 to skip the shared ground fade.
        float relief = (coarse - 0.5) * settings.DisplacementHeight * (1.0 - smoothstep(8.0, 12.0, distance));
        float3 offset = surfaceParallax(relief, 0.0, toCamera, normal);
        shift = float2(dot(offset, tangent), dot(offset, bitangent)) * scale / metresPerUv;
    }

    BarkHeight h = field.sample(shift);
    float2 step = clamp(pixelSize * 0.5, float2(0.0015) / metresPerUv, float2(0.018) / metresPerUv);
    float2 x = float2(step.x * scale.x, 0.0);
    float2 y = float2(0.0, step.y * scale.y);
    float2 lo = float2(field.sample(shift - x).Full, field.sample(shift - y).Full);
    float2 hi = float2(field.sample(shift + x).Full, field.sample(shift + y).Full);
    float2 gradient = heightGradient(lo, hi, step * metresPerUv);
    float cavity = heightCavity(h.Full, lo, hi);
    float crevice = saturate(4.0 * cavity + 1.65 * max(0.0, 0.52 - h.Full));
    float ao = 1.0 - BarkCavityStrength * crevice;
    float3 bumped = heightToNormal(normal, tangent * gradient.x + bitangent * gradient.y, settings.NormalIntensity);

    float3 albedo = barkColor.rgb * (0.76 + 0.52 * h.Full);
    albedo = lerp(albedo, float3(0.115, 0.078, 0.057), h.Peel * 0.78);
    albedo = lerp(albedo, float3(0.031, 0.024, 0.019), h.Lenticel * 0.92);
    float roughness = barkColor.w + (h.Full - 0.5) * 0.18 + h.Peel * 0.22 + cavity * 0.22;

    BarkFine fine;
    fine.Albedo = albedo;
    fine.Normal = bumped;
    fine.Roughness = roughness;
    fine.AmbientOcclusion = ao;
    fine.Crevice = crevice;
    fine.Height = h.Full;
    fine.Coarse = h.Coarse;
    return fine;
}

// Lightweight birch bark normal perturbation for the depth-normal prepass (no parallax or albedo shading).
public float3 evaluateBirchBarkNormal(
    float3 barkCoord, float2 pixelSize, float seed, bool trunk,
    float3 normal, float3 tangent, SurfaceMaterialSettings settings)
{
    int period = int(clamp(round(settings.Scale), 1.0, 128.0));
    float axialScale = float(period) * 0.14;
    float2 scale = float2(float(period), axialScale);
    float2 p = (barkCoord.xy + float2(seed, seed * 31.7)) * scale;
    float3 bitangent = cross(normal, tangent);
    float2 metresPerUv = float2(max(barkCoord.z, 0.06), 1.0);

    float baseMask = trunk ? 1.0 - smoothstep(0.22, 1.45, barkCoord.y) : 0.0;
    float2 step = clamp(pixelSize * 0.5, float2(0.0015) / metresPerUv, float2(0.018) / metresPerUv);
    // No noise finer than the step, which birchBark's samples of it would average out.
    BarkField field = BarkField::around(p, max(pixelSize, step) * scale, period, baseMask, settings);
    float2 gradient = field.difference(step * scale) / (2.0 * step * metresPerUv);
    return heightToNormal(normal, tangent * gradient.x + bitangent * gradient.y, settings.NormalIntensity);
}

public ProceduralSurface evaluateBarkSurfaceRecord(
    float3 barkCoord, float2 pixelSize, float seed, SurfaceMaterialGpu mat, bool trunk,
    float3 normal, float3 tangent, float3 toCamera, float distance, BakedBark baked, float pixelAngle)
{
    uint barkSpecies = mat.Variant == VariantPaperyBark ? 1u
                     : (mat.Variant == VariantPlatedBark ? 2u : 0u);
    SurfaceMaterialSettings settings;
    settings.Scale = max(mat.Scale, 1.0);
    settings.WarpStrength = mat.WarpStrength;
    settings.DisplacementHeight = mat.DisplacementHeight;
    settings.NormalIntensity = mat.NormalIntensity;
    settings.NoiseOctaves = max(mat.NoiseOctaves, 1u);
    settings.Pad0 = 0u; settings.Pad1 = 0u; settings.Pad2 = 0u;

    float4 barkColor = float4(mat.HighColorGrass.rgb, mat.LowColorRoughness.w);
    return evaluateBarkSurface(barkCoord, pixelSize, seed, barkSpecies, trunk,
        normal, tangent, toCamera, distance, barkColor, settings, baked, pixelAngle);
}
