// Shared decoupled 256x256 cascaded wind & ground-interaction field module.
// Producer: wind_sim.slang (ping-ponged RGBA16F textures).
// Consumers: grass_lod*.slang, tree_level*.slang, chunk_proxy_*.slang.
module wind_field;

public struct WindSample
{
    public float2 velocity; // World-space 2D wind + interactor push (vx, vz) in m/s
    public float  trample;  // Ground crush [0..1] (0 = upright, 1 = flattened; ignored by trees)
    public float  gust;     // Local gust / turbulence scalar for high-frequency tip flutter
};

// 16-byte aligned AoS dynamic interactor (32 bytes).
public struct WindInteractor
{
    public float4 posAndRadius; // xyz = world pos, w = radius
    public float4 velAndFlags;  // xyz = velocity,  w = push strength (negative = trample-only)
};

// 16-byte aligned wind field parameters (80 bytes).
public struct WindFieldParams
{
    public float2 originXZ;         // Cascade 0 origin (CPU-snapped to exact texel increments)
    public float  invChunkSize;     // 1.0 / Cascade0Size (e.g. 1/32)
    public float  time;

    public float2 globalWindDir;    // CPU-driven macro weather direction * strength
    public float  gustStrength;     // CPU-driven storm/gust envelope
    public uint   interactorCount;

    public float2 origin1XZ;        // Cascade 1 origin (CPU-snapped to exact texel increments)
    public float  invSize1;         // 1.0 / Cascade1Size (e.g. 1/128)
    public float  dt;

    public float2 obstacleOriginXZ; // CPU-baked 256x256 R8 static obstacle mask origin
    public float  invObstacleSize;  // 1.0 / obstacleMaskWorldSize
    public uint   flags;

    public float4 cascadeSizes;     // x = c0Size, y = c1Size, z = worldSize, w = unused
};

// ---- Smooth tiling value/curl noise for ambient wind & horizon fallback ----

float2 windHash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy) * 2.0 - 1.0;
}

float windGradNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);

    float a = dot(windHash22(i + float2(0.0, 0.0)), f - float2(0.0, 0.0));
    float b = dot(windHash22(i + float2(1.0, 0.0)), f - float2(1.0, 0.0));
    float c = dot(windHash22(i + float2(0.0, 1.0)), f - float2(0.0, 1.0));
    float d = dot(windHash22(i + float2(1.0, 1.0)), f - float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// 2D curl of scalar gradient noise for divergence-free swirling eddies.
float2 windCurl(float2 p)
{
    const float eps = 0.08;
    float n1 = windGradNoise(p + float2(0.0, eps));
    float n2 = windGradNoise(p - float2(0.0, eps));
    float n3 = windGradNoise(p + float2(eps, 0.0));
    float n4 = windGradNoise(p - float2(eps, 0.0));
    return float2((n1 - n2) / (2.0 * eps), -(n3 - n4) / (2.0 * eps));
}

float ambientWindBand(WindFieldParams params, float2 worldXZ, float2 windAxis, float speed, float2 broadCoord)
{
    return 0.5 + 0.5 * sin(dot(worldXZ, windAxis) * 0.22 - params.time * (1.35 + speed * 0.55)
                         + windGradNoise(broadCoord * 0.7) * 2.4);
}

// Analytical ambient wind (2 scrolling curl/wave layers + directional gusts).
// Used both as the target forcing in wind_sim.slang and as the far-horizon fallback past Cascade 1.
public float4 evalAmbientWind(WindFieldParams params, float2 worldXZ)
{
    float baseSpeed = max(length(params.globalWindDir), 0.001);
    float2 windAxis = params.globalWindDir / baseSpeed;
    float2 perpAxis = float2(-windAxis.y, windAxis.x);

    // Layer 1: broad rolling wind bands traveling downwind (~28 m wavelength).
    float2 p1 = worldXZ * 0.042 - params.globalWindDir * (params.time * 0.14);
    float2 curl1 = windCurl(p1);
    float waveBand = ambientWindBand(params, worldXZ, windAxis, baseSpeed, p1);

    // Layer 2: finer turbulent gust cells (~9 m wavelength).
    float2 p2 = worldXZ * 0.115 - params.globalWindDir * (params.time * 0.28) + float2(17.3, -9.1);
    float2 curl2 = windCurl(p2);
    float fineNoise = 0.5 + 0.5 * windGradNoise(p2 * 1.35);

    float gustWave = lerp(0.55, 1.45, waveBand) * (0.75 + 0.5 * fineNoise);
    float gustScalar = saturate(params.gustStrength * (0.35 + 0.65 * waveBand) + fineNoise * 0.25);

    // Combine steady drift + gust pulse + gentle cross-wind curl.
    float2 vel = params.globalWindDir * (0.65 + 0.55 * gustWave * params.gustStrength)
               + curl1 * (0.42 * baseSpeed * params.gustStrength)
               + curl2 * (0.24 * baseSpeed * params.gustStrength)
               + perpAxis * (sin(dot(worldXZ, perpAxis) * 0.18 + params.time * 0.9) * 0.12 * baseSpeed);

    return float4(vel.x, vel.y, 0.0, gustScalar);
}

// Returns [0..1] coverage weight inside a cascade window (1 inside core, smoothly tapering to 0 at edges).
float cascadeWeight(float2 worldXZ, float2 originXZ, float invSize)
{
    float2 rel = (worldXZ - originXZ) * invSize;
    float2 edge = min(rel, 1.0 - rel);
    float m = min(edge.x, edge.y);
    return smoothstep(0.015, 0.12, m);
}

// Single-cascade sampler matching the WindField interface (toroidal Repeat sampling).
public WindSample sampleWind(Sampler2D windTex, WindFieldParams params, float2 worldXZ)
{
    float w = cascadeWeight(worldXZ, params.originXZ, params.invChunkSize);
    float4 data = evalAmbientWind(params, worldXZ);
    if (w > 0.001)
    {
        float2 uv = worldXZ * params.invChunkSize;
        float4 texData = windTex.SampleLevel(uv, 0.0);
        data = lerp(data, texData, w);
    }

    WindSample s;
    s.velocity = data.rg;
    s.trample  = saturate(data.b);
    s.gust     = max(data.a, 0.0);
    return s;
}

// 2-cascade clipmap sampler: Cascade 0 (near dynamic 32m) -> Cascade 1 (mid macro 128m) -> analytic horizon.
public WindSample sampleWindCascaded(
    Sampler2D windTex0,
    Sampler2D windTex1,
    WindFieldParams params,
    float2 worldXZ)
{
    float w0 = cascadeWeight(worldXZ, params.originXZ, params.invChunkSize);
    if (w0 >= 0.999)
    {
        float4 d0 = windTex0.SampleLevel(worldXZ * params.invChunkSize, 0.0);
        WindSample s0;
        s0.velocity = d0.rg;
        s0.trample  = saturate(d0.b);
        s0.gust     = max(d0.a, 0.0);
        return s0;
    }

    float w1 = cascadeWeight(worldXZ, params.origin1XZ, params.invSize1);
    float4 farData = evalAmbientWind(params, worldXZ);
    if (w1 > 0.001)
    {
        float4 d1 = windTex1.SampleLevel(worldXZ * params.invSize1, 0.0);
        farData = lerp(farData, d1, w1);
    }

    if (w0 > 0.001)
    {
        float4 d0 = windTex0.SampleLevel(worldXZ * params.invChunkSize, 0.0);
        farData = lerp(farData, d0, w0);
    }

    WindSample s;
    s.velocity = farData.rg;
    s.trample  = saturate(farData.b);
    s.gust     = max(farData.a, 0.0);
    return s;
}

// Meadows retain the same broad gust phase beyond the simulation, where curl eddies are subpixel.
public float3 sampleMeadowWind(Sampler2D windTex0, Sampler2D windTex1, WindFieldParams params, float2 worldXZ)
{
    float speed = max(length(params.globalWindDir), 0.001);
    float2 axis = params.globalWindDir / speed;
    float2 broadCoord = worldXZ * 0.042 - params.globalWindDir * (params.time * 0.14);
    float band = ambientWindBand(params, worldXZ, axis, speed, broadCoord);
    float gust = saturate(params.gustStrength * (0.35 + 0.65 * band) + 0.125);
    float3 wind = float3(params.globalWindDir * (0.65 + band * params.gustStrength * 0.65), gust);
    float w1 = cascadeWeight(worldXZ, params.origin1XZ, params.invSize1);
    if (w1 > 0.001)
        wind = lerp(wind, windTex1.SampleLevel(worldXZ * params.invSize1, 0.0).rga, w1);
    float w0 = cascadeWeight(worldXZ, params.originXZ, params.invChunkSize);
    if (w0 > 0.001)
        wind = lerp(wind, windTex0.SampleLevel(worldXZ * params.invChunkSize, 0.0).rga, w0);
    return wind;
}
