// Moves the particles, stored AoSoA(64): blocks of 64 positions-and-ages, then 64 velocities-and-lifetimes.
// A particle past its lifetime respawns inside the emitter sphere.
import sundex;

struct SimPush
{
    float4 Emitter;       // center, radius
    float4 Velocity;      // base velocity, lifetime
    float4 Gravity;       // acceleration, velocity spread
    float4 Turbulence;    // strength, frequency, time, delta time
    uint Count;
    uint Seed;
};
[[vk::push_constant]] ConstantBuffer<SimPush> Push;
[[vk::binding(2, 0)]] RWByteAddressBuffer Particles;

static const uint RecordSize = 32u;
static const uint BlockSize = 64u;
static const uint AttributeSize = 16u;

uint Hash(uint x)
{
    x ^= x >> 16; x *= 0x7feb352du;
    x ^= x >> 15; x *= 0x846ca68bu;
    return x ^ (x >> 16);
}

float Random(inout uint state)
{
    state = Hash(state);
    return float(state & 0xFFFFFFu) / 16777216.0;
}

float3 RandomInSphere(inout uint state)
{
    float3 p = float3(Random(state), Random(state), Random(state)) * 2.0 - 1.0;
    return p * (Random(state) / max(length(p), 1e-3));
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint i = tid.x;
    if (i >= Push.Count) return;
    // AoSoA addressing from sundex.slang (arrangement 2).
    uint posAddress = sxComputeAddress(2u, RecordSize, BlockSize, AttributeSize, 0u, Push.Count, i);
    uint velAddress = sxComputeAddress(2u, RecordSize, BlockSize, AttributeSize, AttributeSize, Push.Count, i);
    float4 posAge = asfloat(Particles.Load4(posAddress));
    float4 velLife = asfloat(Particles.Load4(velAddress));
    float dt = Push.Turbulence.w;
    uint state = Hash(i * 9781u + Push.Seed);

    posAge.w += dt;
    if (velLife.w <= 0.0 || posAge.w >= velLife.w)
    {
        bool first = velLife.w <= 0.0;
        velLife.w = Push.Velocity.w * (0.5 + 0.5 * Random(state));
        posAge.xyz = Push.Emitter.xyz + RandomInSphere(state) * Push.Emitter.w;
        velLife.xyz = Push.Velocity.xyz + RandomInSphere(state) * Push.Gravity.w;
        // Spread the first spawn over a lifetime, so the particles don't move in step.
        posAge.w = first ? Random(state) * velLife.w : 0.0;
    }
    else
    {
        float3 p = posAge.xyz * Push.Turbulence.y + Push.Turbulence.z;
        float3 swirl = float3(sin(p.y + p.z * 1.3), sin(p.z + p.x * 1.7), sin(p.x + p.y * 1.1));
        velLife.xyz += (Push.Gravity.xyz + swirl * Push.Turbulence.x) * dt;
        posAge.xyz += velLife.xyz * dt;
    }

    Particles.Store4(posAddress, asuint(posAge));
    Particles.Store4(velAddress, asuint(velLife));
}
