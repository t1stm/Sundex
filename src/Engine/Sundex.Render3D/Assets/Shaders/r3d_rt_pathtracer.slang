// Stationary multi-bounce reference path tracer (Phase 4 ground-truth validation).
// Traces 1 spp/frame with sub-pixel jitter, 4 diffuse/thin-leaf-transmission/metallic bounces,
// Russian roulette after bounce 2, and linear Rgba32Float progressive accumulation.
import sundex_bindless;
import r3d_rt_common;
import r3d_atmosphere;
import r3d_rt_hit;

[[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
[[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
[[vk::binding(2, 0)]] StructuredBuffer<RtMaterialRecord> Materials;
[[vk::binding(3, 0)]] StructuredBuffer<float4> LightBounds;
[[vk::binding(4, 0)]] StructuredBuffer<RtLightShade> LightShades;
[[vk::binding(5, 0)]] Sampler2D SkyLut;
[[vk::binding(6, 0)]] [[vk::image_format("rgba32f")]] RWTexture2D<float4> AccumTex;
[[vk::binding(7, 0)]] RWTexture2D<float4> OutColor;
[[vk::binding(8, 0)]] ConstantBuffer<RtFrameData> Frame;
[[vk::binding(9, 0)]] StructuredBuffer<uint> LightGrid;

struct RtPathPush
{
    float4x4 InvViewProj;
    uint     Width;
    uint     Height;
    uint     FrameCount;        // 1-based accumulated sample index; 1 resets accumulation
    uint     RecordCount;
    uint     AtmosphereEnabled; // 1 = physical sky LUT + aerial perspective, 0 = ambient fallback
    uint     MaxBounces;
    uint     Pad0;
    uint     Pad1;
};
[[vk::push_constant]] ConstantBuffer<RtPathPush> Push;

uint RtPcgNext(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float RtRand(inout uint state)
{
    return float(RtPcgNext(state) >> 8u) * (1.0 / 16777216.0);
}

// Branchless orthonormal basis (Duff et al. 2017).
void RtBuildOrthonormalBasis(float3 n, out float3 b1, out float3 b2)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float b = n.x * n.y * a;
    b1 = float3(1.0 + s * n.x * n.x * a, s * b, -s * n.x);
    b2 = float3(b, s + n.y * n.y * a, -n.y);
}

float3 RtSampleCosineHemisphere(float3 n, float u1, float u2)
{
    float r = sqrt(saturate(u1));
    float phi = 2.0 * RtPi * u2;
    float x = r * cos(phi);
    float y = r * sin(phi);
    float z = sqrt(max(0.0, 1.0 - u1));
    float3 t, b;
    RtBuildOrthonormalBasis(n, t, b);
    return normalize(t * x + b * y + n * z);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.Width || tid.y >= Push.Height) return;

    uint rng = tid.x * 1973u + tid.y * 9277u + Push.FrameCount * 26699u + 911u;
    RtPcgNext(rng);

    float2 jitter = float2(RtRand(rng), RtRand(rng));
    float2 uv = (float2(tid.xy) + jitter) / float2(float(Push.Width), float(Push.Height));
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);

    // Reversed-Z camera ray reconstruction (matches sky.slang and r3d_rt_debug.slang).
    float4 nearP = mul(float4(ndc, 1.0, 1.0), Push.InvViewProj);
    float4 farP  = mul(float4(ndc, 0.5, 1.0), Push.InvViewProj);
    float3 rayOrigin = Frame.CameraPosNear.xyz;
    float3 rayDir = normalize(farP.xyz / farP.w - nearP.xyz / nearP.w);

    bool atmoEnabled = Push.AtmosphereEnabled != 0u;
    float3 radiance = float3(0.0);
    float3 throughput = float3(1.0);
    bool hitPrimary = false;
    float3 primaryWorldPos = float3(0.0);

    uint maxBounces = min(Push.MaxBounces, 8u);
    uint glassPasses = 0u;
    for (uint bounce = 0u; bounce <= maxBounces; bounce++)
    {
        float tMin = bounce == 0u && glassPasses == 0u ? max(Frame.CameraPosNear.w, 0.001) : 0.005;
        float tMax = bounce == 0u ? 10000.0 : 250.0;

        RtClosestHit hitInfo;
        if (!TraceRtClosestHit(
                SceneTlas, RtRecords, Push.RecordCount, Materials,
                rayOrigin, rayDir, tMin, tMax, RT_MASK_ALL, hitInfo))
        {
            float3 sky = EvaluateRtSkyMiss(rayDir, Frame, SkyLut, atmoEnabled, bounce == 0u);
            radiance += throughput * sky;
            break;
        }

        RtGeometryRecord rec = RtRecords[hitInfo.RecordIndex];
        RtHitSurface hit = FetchHitSurface(rec, hitInfo, Materials);

        float3 V = -rayDir;
        float3 geoN = dot(hit.GeoNormal, V) < 0.0 ? -hit.GeoNormal : hit.GeoNormal;
        float3 N = dot(hit.Normal, geoN) < 0.0 ? -hit.Normal : hit.Normal;

        if ((hit.Flags & RT_FLAG_THIN_DIELECTRIC) != 0u && glassPasses < 4u)
        {
            // Thin glass pane: double-interface Fresnel reflects or transmits without consuming a diffuse bounce.
            float f = 0.04 + 0.96 * pow(1.0 - saturate(dot(V, N)), 5.0);
            float fThin = (2.0 * f) / (1.0 + f);
            if (RtRand(rng) < fThin)
            {
                rayDir = reflect(rayDir, N);
                rayOrigin = hit.WorldPos + geoN * 0.01;
            }
            else
            {
                throughput *= hit.TransmissionAlbedo;
                rayOrigin = hit.WorldPos - geoN * 0.01;
            }
            glassPasses++;
            bounce--; // the loop's step takes it back, also from below 0
            continue;
        }

        if (bounce == 0u)
        {
            hitPrimary = true;
            primaryWorldPos = hit.WorldPos;
        }

        float3 direct = EvaluateDirectHitRadiance(
            hit, rayDir, Frame, SceneTlas, RtRecords, Push.RecordCount,
            Materials, LightBounds, LightShades, LightGrid);

        // Clamp indirect bounce fireflies while preserving full dynamic range on primary hits.
        if (bounce > 0u)
            direct = min(direct, float3(10.0));

        radiance += throughput * direct;

        if (bounce == maxBounces)
            break;

        bool thinTransmissive = (hit.Flags & RT_FLAG_THIN_TRANSMISSIVE) != 0u && any(hit.TransmissionAlbedo > 0.0);
        float3 diffuseRefl = hit.Albedo * (1.0 - hit.Metallic);
        float metalChance = 0.0;
        if (hit.Metallic > 0.25 && !thinTransmissive)
        {
            float3 mirrored = RtMetalFresnel(hit, N, V);
            diffuseRefl *= 1.0 - mirrored;
            float metalLuma = RtLuminance(mirrored);
            float totalLuma = metalLuma + RtLuminance(diffuseRefl);
            metalChance = totalLuma > 1e-6 ? metalLuma / totalLuma : 0.0;
        }

        if (thinTransmissive)
        {
            float pRefl = RtLuminance(diffuseRefl);
            float pTrans = RtLuminance(hit.TransmissionAlbedo);
            float pSum = pRefl + pTrans;
            if (pSum < 1e-5) break;

            float transProb = clamp(pTrans / pSum, 0.05, 0.95);
            float u1 = RtRand(rng);
            float u2 = RtRand(rng);
            if (RtRand(rng) < transProb)
            {
                // Thin-leaf transmission into the opposite hemisphere.
                float3 nextDir = RtSampleCosineHemisphere(-N, u1, u2);
                if (dot(nextDir, -geoN) <= 0.0)
                    nextDir = RtSampleCosineHemisphere(-geoN, u1, u2);
                throughput *= hit.TransmissionAlbedo / transProb;
                rayOrigin = hit.WorldPos - geoN * 0.025;
                rayDir = nextDir;
            }
            else
            {
                // Thin-leaf front-side diffuse reflection.
                float3 nextDir = RtSampleCosineHemisphere(N, u1, u2);
                if (dot(nextDir, geoN) <= 0.0)
                    nextDir = RtSampleCosineHemisphere(geoN, u1, u2);
                throughput *= diffuseRefl / (1.0 - transProb);
                rayOrigin = hit.WorldPos + geoN * 0.025;
                rayDir = nextDir;
            }
        }
        else if (metalChance > 0.0 && RtRand(rng) < metalChance)
        {
            // Glossy metallic bounce (e.g. gold blocks in LanternGrove).
            float3 nextDir, weight;
            if (!SampleRtMetal(hit, N, geoN, V, float2(RtRand(rng), RtRand(rng)), nextDir, weight)) break;
            throughput *= weight / metalChance;
            rayOrigin = hit.WorldPos + geoN * 0.025;
            rayDir = nextDir;
        }
        else
        {
            // Opaque diffuse bounce.
            if (all(diffuseRefl <= 1e-6)) break;
            float u1 = RtRand(rng);
            float u2 = RtRand(rng);
            float3 nextDir = RtSampleCosineHemisphere(N, u1, u2);
            if (dot(nextDir, geoN) <= 0.0)
                nextDir = RtSampleCosineHemisphere(geoN, u1, u2);
            throughput *= diffuseRefl / (1.0 - metalChance);
            rayOrigin = hit.WorldPos + geoN * 0.025;
            rayDir = nextDir;
        }

        // Russian roulette after bounce 2 (keeps unbiased expectation while trimming deep paths).
        if (bounce >= 2u)
        {
            float pSurvive = clamp(max(throughput.x, max(throughput.y, throughput.z)), 0.05, 0.95);
            if (RtRand(rng) > pSurvive)
                break;
            throughput /= pSurvive;
        }
    }

    // Guard against NaN/Inf and extreme single-sample fireflies before accumulation.
    if (any(isnan(radiance)) || any(isinf(radiance)))
        radiance = float3(0.0);
    radiance = clamp(radiance, float3(0.0), float3(64.0));

    if (hitPrimary && atmoEnabled)
    {
        float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
        radiance = ApplyAerialPerspective(
            radiance, primaryWorldPos, Frame.CameraPosNear.xyz, sunL,
            Frame.SunColor.rgb * Frame.SunColor.w, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb,
            Frame.AtmosphereFog, Frame.ValleyHaze);
    }

    float3 accum;
    if (Push.FrameCount <= 1u)
    {
        accum = radiance;
    }
    else
    {
        float3 prev = AccumTex[tid.xy].rgb;
        if (any(isnan(prev)) || any(isinf(prev)))
            prev = radiance;
        accum = lerp(prev, radiance, 1.0 / float(Push.FrameCount));
    }

    AccumTex[tid.xy] = float4(accum, 1.0);
    OutColor[tid.xy] = float4(accum, 1.0);
}
