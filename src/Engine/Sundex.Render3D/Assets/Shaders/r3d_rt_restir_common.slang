// The light samples that the final gather's pixels keep and share (ReSTIR GI, Ouyang et al. 2021).
module r3d_rt_restir_common;

import r3d_rt_common;
import r3d_rt_gather_common;

// A point that sends light to the pixel, and how much it counts for. Must match RtFinalGather.ReservoirStride (32 bytes).
public struct RtGiReservoir
{
    public float3 Position;
    public uint Normal;   // octahedral
    public uint3 Light;   // half floats of the red and green, then of the blue and how many samples it stands for; then Weight
    public uint Foliage;  // whether the pixel that kept it shows a leaf
};

public struct RtGiSample
{
    public float3 Position;
    public float3 Normal;
    public float3 Radiance;
    public float Weight;  // times the target value and the cosine over pi, this estimates the pixel's light
    public float Count;
};

public RtGiSample UnpackReservoir(RtGiReservoir r)
{
    RtGiSample s;
    s.Position = r.Position;
    s.Normal = UnpackRtOctNormal(r.Normal);
    s.Radiance = float3(f16tof32(r.Light.x & 0xFFFFu), f16tof32(r.Light.x >> 16u), f16tof32(r.Light.y & 0xFFFFu));
    s.Count = f16tof32(r.Light.y >> 16u);
    s.Weight = asfloat(r.Light.z);
    return s;
}

public RtGiReservoir PackReservoir(RtGiSample s, bool foliage)
{
    RtGiReservoir r;
    r.Position = s.Position;
    r.Normal = PackRtOctNormal(s.Normal);
    r.Light = uint3(f32tof16(s.Radiance.x) | (f32tof16(s.Radiance.y) << 16u),
        f32tof16(s.Radiance.z) | (f32tof16(s.Count) << 16u), asuint(s.Weight));
    r.Foliage = foliage ? 1u : 0u;
    return r;
}

public float Cosine(float3 p, float3 n, RtGiSample s)
{
    float3 to = s.Position - p;
    float d2 = dot(to, to);
    return d2 > 1e-12 ? max(dot(to, n) * rsqrt(d2), 0.0) : 0.0;
}

// How much a sample is worth to a pixel at p.
public float Target(float3 p, float3 n, RtGiSample s) { return RtGatherLuma(s.Radiance) * Cosine(p, n, s); }

// How likely a ray from p is to find a sample, compared with a ray from somewhere else.
public float Density(float3 p, float3 n, RtGiSample s)
{
    float3 to = p - s.Position;
    float dd = max(dot(to, to), 1e-8);
    return Cosine(p, n, s) * max(dot(to, s.Normal), 0.0) / (dd * sqrt(dd));
}

// How many times denser the directions towards a sample's surface are at to than at from. A weight found at from, times
// this, holds at to. (The inverse of what the paper calls the Jacobian of the reuse, which it divides by.)
public float ReuseJacobian(float3 from, float3 to, RtGiSample s)
{
    float3 a = from - s.Position;
    float3 b = to - s.Position;
    float cosA = dot(a, s.Normal);
    float cosB = dot(b, s.Normal);
    if (cosA <= 1e-5 || cosB <= 0.0) return 0.0;
    float aa = max(dot(a, a), 1e-8);
    float bb = max(dot(b, b), 1e-8);
    float j = cosB / cosA * (aa / bb) * sqrt(aa / bb);
    return j > 10.0 ? 0.0 : j; // from nearly inside the sample's surface: leave it to the pixel's own samples
}

// Symmetric Jacobian for invertible reconnection shifts in ReSTIR PT pairwise MIS: valid iff its inverse is also in [0.1, 10].
public float SymmetricReuseJacobian(float3 from, float3 to, RtGiSample s)
{
    float3 a = from - s.Position;
    float3 b = to - s.Position;
    float aa = dot(a, a);
    float bb = dot(b, b);
    if (aa < 0.0225 || bb < 0.0225) return 0.0; // within 0.15 m of reconnection vertex: non-shiftable
    float cosA = dot(a, s.Normal) * rsqrt(aa);
    float cosB = dot(b, s.Normal) * rsqrt(bb);
    if (cosA < 0.05 || cosB < 0.05) return 0.0;
    float j = (cosB / cosA) * (aa / bb);
    return j >= 0.1 && j <= 10.0 ? j : 0.0;
}

public struct RtGiPick
{
    public RtGiSample Sample;
    public float Sum;

    // Takes s instead of what was picked with a chance that fits its weight. Returns whether it did.
    [mutating]
    public bool Add(RtGiSample s, float weight, float count, float random)
    {
        Sum += weight;
        float total = Sample.Count + count;
        bool taken = random * Sum < weight;
        if (taken) Sample = s;
        Sample.Count = total;
        return taken;
    }
};

public uint NextRandom(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

public float Random01(inout uint state) { return float(NextRandom(state) >> 8u) * (1.0 / 16777216.0); }

public uint RandomSeed(uint2 px, uint frame)
{
    uint state = px.x + px.y * 8192u + frame * 67108864u;
    NextRandom(state);
    return state ^ (frame * 2654435769u);
}
