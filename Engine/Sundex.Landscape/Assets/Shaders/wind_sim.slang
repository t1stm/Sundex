// 256x256 ping-ponged wind & ground-interaction compute simulation.
// Runs once per active cascade (Cascade 0 = 32m near dynamic, Cascade 1 = 128m mid macro).
import wind_field;

[[vk::binding(1, 0)]] ConstantBuffer<WindFieldParams> Params;
[[vk::binding(2, 0)]] Sampler2D PrevWind;
[[vk::binding(3, 0)]] Sampler2D ObstacleMask;
[[vk::binding(4, 0)]] StructuredBuffer<WindInteractor> Interactors;
[[vk::binding(5, 0)]] RWTexture2D<float4> OutWind;

struct WindSimPush
{
    int2 OriginTexel;
    int2 PrevOriginTexel;
    uint CascadeIndex;
    uint Reset;
};
[[vk::push_constant]] ConstantBuffer<WindSimPush> Push;

static const uint GridSize = 256u;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= GridSize || tid.y >= GridSize) return;

    float invSize = Push.CascadeIndex == 0u ? Params.invChunkSize : Params.invSize1;
    float worldSize = Push.CascadeIndex == 0u ? Params.cascadeSizes.x : Params.cascadeSizes.y;
    float texelSize = worldSize * (1.0 / float(GridSize));

    // Toroidal mapping: find the unique integer world texel in [OriginTexel, OriginTexel + 256)
    // whose wrapped coordinate equals tid.xy. World positions always stay pinned to the exact same texel.
    int relX = int((tid.x - uint(Push.OriginTexel.x)) & 255u);
    int relZ = int((tid.y - uint(Push.OriginTexel.y)) & 255u);
    int tx = Push.OriginTexel.x + relX;
    int tz = Push.OriginTexel.y + relZ;
    float2 worldXZ = (float2(float(tx), float(tz)) + 0.5) * texelSize;

    // 1. Ambient wind (2 scrolling curl/wave layers modulated by CPU weather).
    float4 ambient = evalAmbientWind(Params, worldXZ);
    float2 ambientVel = ambient.rg;
    float ambientGust = ambient.a;

    // 2. Static environment obstacles (CPU-baked 256x256 R8 mask: 0 = blocked, 1 = open air).
    float2 obsUv = (worldXZ - Params.obstacleOriginXZ) * Params.invObstacleSize;
    if (all(obsUv >= 0.004) && all(obsUv <= 0.996))
    {
        float obs = ObstacleMask.SampleLevel(obsUv, 0.0).r;
        const float du = 1.5 / 256.0;
        float obsL = ObstacleMask.SampleLevel(obsUv - float2(du, 0.0), 0.0).r;
        float obsR = ObstacleMask.SampleLevel(obsUv + float2(du, 0.0), 0.0).r;
        float obsD = ObstacleMask.SampleLevel(obsUv - float2(0.0, du), 0.0).r;
        float obsU = ObstacleMask.SampleLevel(obsUv + float2(0.0, du), 0.0).r;
        float2 grad = float2(obsR - obsL, obsU - obsD);

        // Attenuate wind behind/inside obstacles and add slight tangential deflection around edges.
        float speed = length(ambientVel);
        float2 tangent = float2(-grad.y, grad.x);
        if (dot(tangent, ambientVel) < 0.0) tangent = -tangent;
        ambientVel = ambientVel * lerp(0.18, 1.0, obs) + tangent * (speed * 0.55);
        ambientGust *= lerp(0.35, 1.0, obs);
    }

    // Check if this texel was newly exposed by toroidal scrolling or full reset.
    bool newlyExposed = Push.Reset != 0u
        || tx < Push.PrevOriginTexel.x || tx >= Push.PrevOriginTexel.x + int(GridSize)
        || tz < Push.PrevOriginTexel.y || tz >= Push.PrevOriginTexel.y + int(GridSize);

    float dt = clamp(Params.dt, 0.0005, 0.05);
    float4 state = float4(ambientVel.x, ambientVel.y, 0.0, ambientGust);

    if (!newlyExposed)
    {
        // 4. Temporal persistence & downwind wake advection from previous frame.
        float2 uvNow = worldXZ * invSize;
        float4 prevHere = PrevWind.SampleLevel(uvNow, 0.0);

        // Advect slightly downwind so interactor wakes & eddies drift naturally.
        float2 advectWorld = worldXZ - prevHere.rg * (dt * 0.45);
        int2 advTexel = int2(floor(advectWorld / texelSize));
        bool advValid = advTexel.x >= Push.PrevOriginTexel.x && advTexel.x < Push.PrevOriginTexel.x + int(GridSize)
                     && advTexel.y >= Push.PrevOriginTexel.y && advTexel.y < Push.PrevOriginTexel.y + int(GridSize);
        float4 prev = advValid ? PrevWind.SampleLevel(advectWorld * invSize, 0.0) : prevHere;

        // Exponential relaxation: wind velocity recovers quickly (~0.6s), trample recovers slowly (~7s).
        float velAlpha = 1.0 - exp(-dt * 2.4);
        float gustAlpha = 1.0 - exp(-dt * 3.0);
        float trampleDecay = exp(-dt * 0.16);

        state.rg = lerp(prev.rg, ambientVel, velAlpha);
        state.b  = prevHere.b * trampleDecay; // Footstep trample stays pinned to the ground, not advected!
        state.a  = lerp(prev.a, ambientGust, gustAlpha);
    }

    // 3. Dynamic interactors (CPU-filtered list: player, future vehicles/projectiles/shockwaves).
    uint count = Params.interactorCount;
    for (uint i = 0u; i < count; i++)
    {
        WindInteractor inter = Interactors[i];
        float radius = inter.posAndRadius.w;
        if (radius <= 1e-4) continue;

        float2 delta = worldXZ - inter.posAndRadius.xz;
        float distSq = dot(delta, delta);
        if (distSq >= radius * radius) continue;

        float dist = sqrt(max(distSq, 1e-6));
        float falloff = 1.0 - dist / radius;
        float smoothFalloff = falloff * falloff * (3.0 - 2.0 * falloff);
        float2 radialDir = dist > 1e-3 ? (delta / dist) : float2(1.0, 0.0);

        float strength = abs(inter.velAndFlags.w);
        float2 moveVel = inter.velAndFlags.xz;
        float moveSpeed = length(moveVel);

        // Push grass/wind radially outward + along interactor travel wake.
        float2 pushVec = radialDir * (2.6 * strength * smoothFalloff) + moveVel * (0.65 * smoothFalloff);
        state.rg = lerp(state.rg, state.rg + pushVec, saturate(smoothFalloff * 0.85));
        state.a = max(state.a, smoothFalloff * saturate(0.35 + moveSpeed * 0.12));

        // Stamp ground trample (only full strength in Cascade 0; gentle in Cascade 1).
        float trampleAdd = smoothFalloff * (Push.CascadeIndex == 0u ? 0.92 : 0.45);
        state.b = max(state.b, trampleAdd);
    }

    // Clamp wind velocity to prevent runaway values under extreme impulses.
    float vLen = length(state.rg);
    if (vLen > 14.0) state.rg *= (14.0 / vLen);
    state.b = saturate(state.b);
    state.a = clamp(state.a, 0.0, 2.5);

    OutWind[tid.xy] = state;
}
