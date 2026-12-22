module surface_noise;

public struct SurfaceMaterialSettings
{
    public float Scale;
    public float WarpStrength;
    public float DisplacementHeight;
    public float NormalIntensity;
    public uint NoiseOctaves;
    public uint Pad0, Pad1, Pad2;
};

// A cell's key is linear in its position, so the key of a neighbour takes an addition, not two integer multiplications,
// which are slow on GPUs.
static const uint2 CellKeyStep = uint2(0x9E3779B1u, 0x85EBCA77u);

uint cellKey(int2 cell)
{
    return asuint(cell.x) * CellKeyStep.x + asuint(cell.y) * CellKeyStep.y;
}

uint hashCellKey(uint h)
{
    h = (h ^ (h >> 16u)) * 0x7FEB352Du;
    h = (h ^ (h >> 15u)) * 0x846CA68Bu;
    return h ^ (h >> 16u);
}

public uint surfaceHash(int2 cell)
{
    return hashCellKey(cellKey(cell));
}

float2 unpackPair(uint h)
{
    return float2(h & 0xFFFFu, h >> 16u) * (1.0 / 65536.0);
}

public float2 hashPair(int2 cell)
{
    return unpackPair(surfaceHash(cell));
}

int2 wrapCellX(int2 cell, int period)
{
    if (period > 0) cell.x = (cell.x % period + period) % period;
    return cell;
}

float2 perlinSlope(uint key)
{
    uint h = hashCellKey(key);
    float2 signXY = float2((h & 1u) != 0u ? 1.0 : -1.0, (h & 2u) != 0u ? 1.0 : -1.0);
    return signXY * ((h & 4u) == 0u ? float2(0.70710678) : ((h & 8u) == 0u ? float2(1.0, 0.0) : float2(0.0, 1.0)));
}

// Perlin noise around 0.5 in x, and its slope along both axes in yz.
// Zero period gives an unbounded field. A positive X period closes a cylindrical bark map.
public float3 surfacePerlinSlope(float2 p, int period = 0)
{
    int2 cell = int2(floor(p));
    float2 f = frac(p);
    float2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    float2 du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
    uint key = cellKey(wrapCellX(cell, period));
    uint keyRight = period > 0 ? cellKey(wrapCellX(cell + int2(1, 0), period)) : key + CellKeyStep.x;
    float2 ga = perlinSlope(key);
    float2 gb = perlinSlope(keyRight);
    float2 gc = perlinSlope(key + CellKeyStep.y);
    float2 gd = perlinSlope(keyRight + CellKeyStep.y);
    float a = dot(ga, f);
    float b = dot(gb, f - float2(1.0, 0.0));
    float c = dot(gc, f - float2(0.0, 1.0));
    float d = dot(gd, f - 1.0);
    float value = lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
    float2 slope = lerp(lerp(ga, gb, u.x), lerp(gc, gd, u.x), u.y)
                 + du * float2(lerp(b - a, d - c, u.y), lerp(c - a, d - b, u.x));
    return float3(0.5 + 0.70 * value, 0.70 * slope);
}

public float surfacePerlin(float2 p, int period = 0)
{
    return saturate(surfacePerlinSlope(p, period).x);
}

public float frequencyFade(float footprint)
{
    return 1.0 - smoothstep(0.20, 0.65, footprint);
}

// Octaves of Perlin noise around 0.5 in x, and their slope in yz.
public float3 surfaceFbmSlope(float2 p, uint octaves, float footprint, int period = 0)
{
    octaves = clamp(octaves, 1u, 6u);
    float3 result = 0.0;
    float2 amp = 0.5; // of the value and of the slope, as an octave of half the height is twice as fast
    [loop]
    for (uint i = 0u; i < octaves; ++i)
    {
        float weight = frequencyFade(footprint);
        if (weight <= 0.0) break;
        result += (surfacePerlinSlope(p, period) - float3(0.5, 0.0, 0.0)) * amp.xyy * weight;
        p = p * 2.0 + float2(11.37, 7.91);
        period *= 2;
        footprint *= 2.0;
        amp.x *= 0.5;
    }
    return float3(0.5, 0.0, 0.0) + result / (1.0 - exp2(-float(octaves)));
}

public float surfaceFbm(float2 p, uint octaves, float footprint, int period = 0)
{
    return saturate(surfaceFbmSlope(p, octaves, footprint, period).x);
}

// How far a point at p moves, up to one unit along each axis, with the slope of both components in the rows below.
public struct DomainWarp
{
    public float2 Shift;
    public float2x2 Slope;

    public static DomainWarp at(float2 p, uint octaves, float footprint, int period = 0)
    {
        float3 x = surfaceFbmSlope(p + float2(12.37, 53.91), octaves, footprint, period);
        float3 y = surfaceFbmSlope(p + float2(49.83, 7.52), octaves, footprint, period);
        DomainWarp warp;
        warp.Shift = float2(x.x, y.x) * 2.0 - 1.0;
        warp.Slope = 2.0 * float2x2(x.yz, y.yz);
        return warp;
    }
};

// A layer given by its value and slope, at a small offset.
public float extend(float3 layer, float2 offset)
{
    return layer.x + dot(layer.yz, offset);
}

// The feature points of the nine cells around a point. They serve any other point less than half a cell away as well.
public struct FeaturePoints
{
    public float2 FromCenter[9];

    public static FeaturePoints around(float2 p, int period = 0)
    {
        int2 first = int2(floor(p)) - 1;
        uint row = asuint(first.y) * CellKeyStep.y;
        uint3 columns;
        [unroll]
        for (int c = 0; c < 3; ++c) columns[c] = asuint(wrapCellX(first + int2(c, 0), period).x) * CellKeyStep.x;
        float2 local = frac(p);
        FeaturePoints points;
        [unroll]
        for (uint i = 0u; i < 9u; ++i)
        {
            uint2 cell = uint2(i % 3u, i / 3u);
            uint key = columns[cell.x] + row + cell.y * CellKeyStep.y;
            points.FromCenter[i] = float2(cell) - 0.76 + 0.52 * unpackPair(hashCellKey(key)) - local;
        }
        return points;
    }

    // The distance from the point at the offset to the nearest one. Exact up to about 0.7 cells.
    public float nearest(float2 offset)
    {
        float near = 64.0;
        [unroll]
        for (uint i = 0u; i < 9u; ++i)
        {
            float2 d = FromCenter[i] - offset;
            near = min(near, dot(d, d));
        }
        return sqrt(near);
    }

    // The same with the longer of the two axes as the distance, which gives square cells.
    public float nearestSquare(float2 offset)
    {
        float near = 8.0;
        [unroll]
        for (uint i = 0u; i < 9u; ++i)
        {
            float2 d = abs(FromCenter[i] - offset);
            near = min(near, max(d.x, d.y));
        }
        return near;
    }
};

// Centered differences in the caller's coordinate units.
public float2 heightGradient(float2 lower, float2 upper, float2 step)
{
    return (upper - lower) / (2.0 * step);
}

public float heightCavity(float center, float2 lower, float2 upper)
{
    float2 valleys = max(0.0, (lower + upper) * 0.5 - center);
    return valleys.x + valleys.y;
}

public float3 heightToNormal(float3 normal, float3 gradient, float strength)
{
    return normalize(normal - strength * (gradient - normal * dot(gradient, normal)));
}

public float3 surfaceParallax(float height, float distance, float3 toCamera, float3 normal)
{
    float facing = dot(toCamera, normal);
    float fade = smoothstep(0.15, 0.50, facing) * (1.0 - smoothstep(5.0, 18.0, distance));
    return (toCamera - normal * facing) * (height * fade / max(facing, 0.35));
}
