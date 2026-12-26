// Where a cache cell's light comes from, as one lobe on the sphere (a von Mises-Fisher distribution), and rays that follow it.
module r3d_rt_guide;

import r3d_rt_hit;
import r3d_rt_cache_common;

// How many samples a cell needs before rays follow its lobe.
static const float GuideMinSamples = 4.0;

public struct RtGuide
{
    public float3 Axis;
    public float Sharpness;
    public float Chance; // that a ray follows the lobe instead of the cosine; 0 where there is no lobe

    // The chance per solid angle that Direction picks d, with n the surface's normal.
    public float Density(float3 n, float3 d)
    {
        float density = (1.0 - Chance) * max(dot(n, d), 0.0) * rcp(RtPi);
        if (Chance > 0.0)
            density += Chance * Sharpness / (2.0 * RtPi * (1.0 - exp(-2.0 * Sharpness))) * exp(Sharpness * (dot(Axis, d) - 1.0));
        return density;
    }

    // A direction for two random numbers. Those of the lobe may point below the surface and then bring no light.
    public float3 Direction(float3 n, float2 xi)
    {
        bool follow = xi.x < Chance;
        float u = saturate(follow ? xi.x / Chance : (xi.x - Chance) / max(1.0 - Chance, 1e-4));
        float up = follow
            ? 1.0 + log(max(u + (1.0 - u) * exp(-2.0 * Sharpness), 1e-30)) / Sharpness // Jakob 2012, stable for sharp lobes
            : sqrt(1.0 - u);
        float across = sqrt(max(1.0 - up * up, 0.0));
        float angle = 2.0 * RtPi * xi.y;
        float3 axis = follow ? Axis : n;
        float3 t, b;
        RtCacheBuildOrthonormalBasis(axis, t, b);
        return normalize(t * (across * cos(angle)) + b * (across * sin(angle)) + axis * up);
    }
};

// What a cell's rays add to its lobe: directions, weighted by the square of the light, which is what makes rays noisy.
public float4 RtGuideSample(float3 direction, float luma) { return float4(direction, 1.0) * (luma * luma); }

// The lobe of a cell from the average of those, with samples the cell's count. chance as in RtGuide.
public RtGuide MakeRtGuide(float4 average, float samples, float chance)
{
    RtGuide g;
    float strength = length(average.xyz);
    // How closely the directions agree, 0 to 1. Beyond 0.97 the lobe would be narrower than the cell is wide.
    float agree = min(strength / max(average.w, 1e-30), 0.97);
    bool usable = samples >= GuideMinSamples && average.w > 1e-20 && agree > 0.05;
    g.Axis = usable ? average.xyz / strength : float3(0.0, 1.0, 0.0);
    g.Sharpness = min(agree * (3.0 - agree * agree) / (1.0 - agree * agree), 60.0);
    g.Chance = usable ? chance : 0.0;
    return g;
}
