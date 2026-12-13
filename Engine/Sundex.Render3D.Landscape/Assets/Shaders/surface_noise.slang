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

public uint surfaceHash(int2 cell)
{
    uint h = asuint(cell.x) * 0x9E3779B1u + asuint(cell.y) * 0x85EBCA77u;
    h = (h ^ (h >> 16u)) * 0x7FEB352Du;
    h = (h ^ (h >> 15u)) * 0x846CA68Bu;
    return h ^ (h >> 16u);
}

public float2 hashPair(int2 cell)
{
    uint h = surfaceHash(cell);
    return float2(h & 0xFFFFu, h >> 16u) * (1.0 / 65536.0);
}

int2 wrapCellX(int2 cell, int period)
{
    if (period > 0) cell.x = (cell.x % period + period) % period;
    return cell;
}

float perlinCorner(int2 cell, float2 delta, int period)
{
    uint h = surfaceHash(wrapCellX(cell, period));
    float2 signXY = float2((h & 1u) != 0u ? 1.0 : -1.0, (h & 2u) != 0u ? 1.0 : -1.0);
    float2 g = delta * signXY;
    return (h & 4u) == 0u ? (g.x + g.y) * 0.70710678 : ((h & 8u) == 0u ? g.x : g.y);
}

// Zero period gives an unbounded field. A positive X period closes a cylindrical bark map.
public float surfacePerlin(float2 p, int period = 0)
{
    int2 cell = int2(floor(p));
    float2 f = frac(p);
    float2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    float a = perlinCorner(cell, f, period);
    float b = perlinCorner(cell + int2(1, 0), f - float2(1.0, 0.0), period);
    float c = perlinCorner(cell + int2(0, 1), f - float2(0.0, 1.0), period);
    float d = perlinCorner(cell + int2(1, 1), f - 1.0, period);
    return saturate(0.5 + 0.70 * lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y));
}

public float frequencyFade(float footprint)
{
    return 1.0 - smoothstep(0.20, 0.65, footprint);
}

public float surfaceFbm(float2 p, uint octaves, float footprint, int period = 0)
{
    octaves = clamp(octaves, 1u, 6u);
    float result = 0.0;
    float amp = 0.5;
    [loop]
    for (uint i = 0u; i < octaves; ++i)
    {
        float weight = frequencyFade(footprint);
        if (weight <= 0.0) break;
        result += (surfacePerlin(p, period) - 0.5) * amp * weight;
        p = p * 2.0 + float2(11.37, 7.91);
        period *= 2;
        footprint *= 2.0;
        amp *= 0.5;
    }
    return saturate(0.5 + result / (1.0 - exp2(-float(octaves))));
}

public float2 domainWarp(float2 p, uint octaves, float footprint, int period = 0)
{
    return float2(surfaceFbm(p + float2(12.37, 53.91), octaves, footprint, period),
                  surfaceFbm(p + float2(49.83, 7.52), octaves, footprint, period)) * 2.0 - 1.0;
}

public enum CellularMetric { Euclidean, Chebyshev }

public struct CellularDistances
{
    public float Nearest;
    public float Next;
};

public CellularDistances surfaceVoronoi(float2 p, CellularMetric metric, int period = 0)
{
    int2 cell = int2(floor(p));
    float2 local = frac(p);
    float near = 8.0;
    float next = 8.0;
    [loop]
    for (int y = -1; y <= 1; ++y)
    {
        [unroll]
        for (int x = -1; x <= 1; ++x)
        {
            int2 neighbor = int2(x, y);
            float2 feature = 0.24 + 0.52 * hashPair(wrapCellX(cell + neighbor, period));
            float2 d = abs(float2(neighbor) + feature - local);
            float distance = metric == CellularMetric.Chebyshev ? max(d.x, d.y) : dot(d, d);
            next = min(next, max(near, distance));
            near = min(near, distance);
        }
    }
    CellularDistances result;
    result.Nearest = metric == CellularMetric.Chebyshev ? near : sqrt(near);
    result.Next = metric == CellularMetric.Chebyshev ? next : sqrt(next);
    return result;
}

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
