// 256x256 camera-centered toroidal 2D shallow-water wave equation simulation (64 m window, 0.25 m/texel).
// Fed by WindField's dynamic interactors (wading characters, objects) and rain splash intensity.
import wind_field;

struct WaterRippleSimParams
{
    int2 OriginTexel;
    int2 PrevOriginTexel;
    uint GridSize;
    uint InteractorCount;
    uint Reset;
    uint FrameIndex;
    float Dt;
    float Time;
    float RainIntensity;
    float TexelSize; // 0.25 m
};

[[vk::binding(1, 0)]] ConstantBuffer<WaterRippleSimParams> Params;
[[vk::binding(2, 0)]] Sampler2D PrevRipple;
[[vk::binding(3, 0)]] StructuredBuffer<WindInteractor> Interactors;
[[vk::binding(4, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> CurrRipple;

float rippleHash(uint2 p, uint frame)
{
    uint n = p.x * 374761393u + p.y * 668265263u + frame * 1442695041u;
    n = (n ^ (n >> 13u)) * 1274126177u;
    return float((n ^ (n >> 16u)) & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

float2 loadToroidal(int2 worldTexel, uint mask)
{
    int2 tc = int2(uint(worldTexel.x) & mask, uint(worldTexel.y) & mask);
    return PrevRipple.Load(int3(tc, 0)).rg;
}

bool insideWindow(int2 worldTexel, int2 origin, int size)
{
    int2 d = worldTexel - origin;
    return d.x >= 0 && d.y >= 0 && d.x < size && d.y < size;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint size = Params.GridSize;
    if (tid.x >= size || tid.y >= size)
        return;

    uint mask = size - 1u;
    // Map toroidal texel tid.xy to the corresponding world texel inside [OriginTexel, OriginTexel + size).
    int2 rel = int2((tid.x - uint(Params.OriginTexel.x)) & mask,
                    (tid.y - uint(Params.OriginTexel.y)) & mask);
    int2 worldTexel = Params.OriginTexel + rel;

    if (Params.Reset != 0u || !insideWindow(worldTexel, Params.PrevOriginTexel, int(size)))
    {
        CurrRipple[tid.xy] = float2(0.0, 0.0);
        return;
    }

    float dt = clamp(Params.Dt, 1e-4, 0.033);

    // 5-point stencil in world-texel coordinates (clamped to zero at freshly exposed borders).
    float2 c = loadToroidal(worldTexel, mask);
    float hL = insideWindow(worldTexel + int2(-1, 0), Params.PrevOriginTexel, int(size)) ? loadToroidal(worldTexel + int2(-1, 0), mask).r : 0.0;
    float hR = insideWindow(worldTexel + int2( 1, 0), Params.PrevOriginTexel, int(size)) ? loadToroidal(worldTexel + int2( 1, 0), mask).r : 0.0;
    float hD = insideWindow(worldTexel + int2(0, -1), Params.PrevOriginTexel, int(size)) ? loadToroidal(worldTexel + int2(0, -1), mask).r : 0.0;
    float hU = insideWindow(worldTexel + int2(0,  1), Params.PrevOriginTexel, int(size)) ? loadToroidal(worldTexel + int2(0,  1), mask).r : 0.0;

    float h = c.r;
    float v = c.g;

    // Courant-safe 2D wave equation (c_wave = 2.6 m/s, dx = 0.25 m).
    float lap = (hL + hR + hD + hU - 4.0 * h);
    float waveAccel = clamp(lap * 14.0, -35.0, 35.0);
    v = (v + waveAccel * dt) * exp(-dt * 2.15);
    h = (h + v * dt) * exp(-dt * 0.65);

    // Inject interactive wakes from WindField dynamic interactors (wading players, objects).
    float2 worldXZ = (float2(worldTexel) + 0.5) * Params.TexelSize;
    uint count = min(Params.InteractorCount, 64u);
    for (uint i = 0u; i < count; i++)
    {
        WindInteractor inter = Interactors[i];
        float radius = max(inter.posAndRadius.w, 0.35);
        float2 d = worldXZ - inter.posAndRadius.xz;
        float distSq = dot(d, d);
        float rOuter = radius * 1.45;
        if (distSq < rOuter * rOuter)
        {
            float dist = sqrt(distSq);
            float speed = length(inter.velAndFlags.xyz);
            float strength = abs(inter.velAndFlags.w);
            float ring = exp(-pow((dist - radius * 0.65) / max(radius * 0.45, 0.18), 2.0));
            float impulse = clamp((0.35 + speed * 0.45) * strength, 0.0, 2.5);
            v -= ring * impulse * 5.2 * dt;
        }
    }

    // Stochastic raindrop splashes proportional to precipitation intensity.
    if (Params.RainIntensity > 0.02)
    {
        float r = rippleHash(uint2(worldTexel), Params.FrameIndex);
        float prob = Params.RainIntensity * 0.0022;
        if (r < prob)
        {
            v -= (1.8 + 2.4 * Params.RainIntensity);
        }
    }

    // Softly damp outer 4-texel ring to absorb outgoing waves cleanly.
    int border = min(min(rel.x, rel.y), min(int(size) - 1 - rel.x, int(size) - 1 - rel.y));
    float borderFade = saturate(float(border) * 0.25);
    h = clamp(h * borderFade, -0.45, 0.45);
    v = clamp(v * borderFade, -4.0, 4.0);

    CurrRipple[tid.xy] = float2(h, v);
}
