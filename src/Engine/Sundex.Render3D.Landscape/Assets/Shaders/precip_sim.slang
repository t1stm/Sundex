// Stateful GPU precipitation simulation (24,576 particles in a 32x16x32 m camera-centered toroidal box).
// Couples snow and rain directly to the live toroidal 3D TurbulenceField, with HeightAtlas ground
// collision respawning and wrap-safe PrevPos resets so rain streaks never span the screen.
import wind_field;
import turbulence_field;
import world_terrain;

struct PrecipParticle
{
    float3 Pos;
    float  Seed;
    float3 PrevPos;
    float  Age;
};

struct PrecipSimUniforms
{
    float4 boxCenterAndDt; // xyz = camera-centered box center, w = dt (s)
    float4 boxSizeAndTime; // xyz = (32, 16, 32), w = time (s)
    uint4  countsAndFlags; // x = activeCount, y = prevActiveCount, z = flags (bit 0 = reset, bit 1 = isRain), w = frameIndex
};

[[vk::binding(1, 0)]] ConstantBuffer<PrecipSimUniforms> Precip;
[[vk::binding(2, 0)]] ConstantBuffer<Turbulence3DParams> Turb;
[[vk::binding(3, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(4, 0)]] Sampler3D TurbTex;
[[vk::binding(5, 0)]] Sampler2D WindTex0;
[[vk::binding(6, 0)]] Sampler2D WindTex1;
[[vk::binding(7, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(8, 0)]] RWStructuredBuffer<PrecipParticle> Particles;

uint precipHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float precipHash01(uint v)
{
    return float(precipHash(v) & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint idx = tid.x;
    uint activeCount = Precip.countsAndFlags.x;
    if (idx >= activeCount) return;

    float3 boxCenter = Precip.boxCenterAndDt.xyz;
    float  dt        = clamp(Precip.boxCenterAndDt.w, 0.0005, 0.05);
    float3 boxSize   = Precip.boxSizeAndTime.xyz;
    float3 boxHalf   = boxSize * 0.5;
    float3 boxMin    = boxCenter - boxHalf;
    float3 boxMax    = boxCenter + boxHalf;

    uint flags  = Precip.countsAndFlags.z;
    bool reset  = (flags & 1u) != 0u;
    bool isRain = (flags & 2u) != 0u;
    bool needsSeed = reset || idx >= Precip.countsAndFlags.y;

    if (needsSeed)
    {
        uint h0 = precipHash(idx * 3u + 17u + Precip.countsAndFlags.w * 7919u);
        float rx = precipHash01(h0);
        float ry = precipHash01(h0 ^ 0x9E3779B9u);
        float rz = precipHash01(h0 ^ 0x85EBCA6Bu);
        float seed = precipHash01(idx * 1664525u + 1013904223u);
        float age  = precipHash01(h0 ^ 0xC2B2AE35u) * 8.0;

        float3 pos = boxMin + float3(rx, ry, rz) * boxSize;
        float groundY = sampleClipmapHeight(HeightAtlas, pos.xz, 0u);
        if (pos.y < groundY + 0.15)
        {
            float span = max(boxMax.y - (groundY + 0.25), 0.5);
            pos.y = groundY + 0.25 + ry * span;
        }

        TurbulenceSample initTurb = sampleTurbulence3D(TurbTex, Turb, WindTex0, WindTex1, Wind, pos);
        float3 initPrev = pos;
        if (isRain)
        {
            float fallSpeed = lerp(10.0, 13.5, frac(seed * 11.17));
            float3 vel = float3(initTurb.velocity.x * 1.25, initTurb.velocity.y * 0.35 - fallSpeed, initTurb.velocity.z * 1.25);
            initPrev = pos - vel * dt;
        }
        else
        {
            float fallSpeed = lerp(0.95, 1.65, frac(seed * 7.31));
            float3 vel = initTurb.velocity * 1.15 + float3(0.0, -fallSpeed, 0.0);
            initPrev = pos - vel * dt;
        }

        PrecipParticle spawned;
        spawned.Pos     = pos;
        spawned.Seed    = seed;
        spawned.PrevPos = initPrev;
        spawned.Age     = age;
        Particles[idx]  = spawned;
        return;
    }

    PrecipParticle p = Particles[idx];
    float3 oldPos = p.Pos;
    TurbulenceSample turb = sampleTurbulence3D(TurbTex, Turb, WindTex0, WindTex1, Wind, oldPos);

    float3 vel;
    if (isRain)
    {
        float fallSpeed = lerp(10.0, 13.5, frac(p.Seed * 11.17));
        vel = float3(
            turb.velocity.x * 1.25,
            turb.velocity.y * 0.35 - fallSpeed,
            turb.velocity.z * 1.25);
    }
    else
    {
        float fallSpeed = lerp(0.95, 1.65, frac(p.Seed * 7.31));
        float phase = p.Age * lerp(2.1, 3.9, p.Seed) + p.Seed * 37.7;
        float flutterAmp = 0.32 + 0.72 * turb.turbulence;
        float3 flutter = float3(
            sin(phase) * 0.68 + cos(phase * 1.73 + oldPos.y * 0.85) * 0.32,
            sin(phase * 1.37 + oldPos.x * 0.55) * 0.30,
            cos(phase * 0.91 + oldPos.z * 0.75) * 0.68 + sin(phase * 1.61) * 0.32) * flutterAmp;
        // Strong 3D airflow coupling: uphill gusts and obstacle eddies (turb.velocity.y > fallSpeed) lift flakes!
        vel = turb.velocity * 1.15 + float3(0.0, -fallSpeed, 0.0) + flutter;
    }

    float3 newPos = oldPos + vel * dt;
    p.Age += dt;

    // Toroidal wrap to opposite face of the camera-centered 32x16x32 m box.
    float3 rel = newPos - boxMin;
    float3 wrapped = rel - boxSize * floor(rel / boxSize);
    float3 wrappedPos = boxMin + wrapped;
    bool didWrap = any(abs(wrappedPos - newPos) > 0.5);
    if (didWrap)
        newPos = wrappedPos;

    // Ground collision via Level 0 HeightAtlas: respawn cleanly near top of box with fresh XZ hash.
    float groundY = sampleClipmapHeight(HeightAtlas, newPos.xz, 0u);
    if (newPos.y < groundY)
    {
        uint h = precipHash(idx ^ (Precip.countsAndFlags.w * 1664525u + 1013904223u));
        float rx = precipHash01(h);
        float rz = precipHash01(h ^ 0x9E3779B9u);
        float ry = precipHash01(h ^ 0x85EBCA6Bu);
        newPos = float3(
            boxMin.x + rx * boxSize.x,
            boxMax.y - ry * 2.4,
            boxMin.z + rz * boxSize.z);
        float newGroundY = sampleClipmapHeight(HeightAtlas, newPos.xz, 0u);
        if (newPos.y < newGroundY + 0.4)
            newPos.y = newGroundY + 0.4 + ry * 3.0;
        p.Pos     = newPos;
        p.PrevPos = newPos;
        p.Age     = 0.0;
    }
    else
    {
        p.Pos     = newPos;
        p.PrevPos = didWrap ? newPos : oldPos;
    }

    Particles[idx] = p;
}
