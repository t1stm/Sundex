// Half-resolution volumetric cloud raymarcher with Schneider/Nubis Perlin-Worley 3D noise,
// Beer-Powder multi-scattering, dual-lobe Henyey-Greenstein silver lining, horizon aerial fade,
// and built-in temporal reprojection.
import r3d_atmosphere;

[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereUniforms> Atmo;
[[vk::binding(2, 0)]] Sampler2D SkyLut;
[[vk::binding(3, 0)]] Sampler3D CloudShapeTex;
[[vk::binding(4, 0)]] Sampler2D PrevClouds;
[[vk::binding(5, 0)]] RWTexture2D<float4> OutClouds;

static const float PlanetR = 6360000.0;

// Interleaved gradient noise (Jimenez 2014) animated with golden ratio per frame for temporal accumulation.
float IgnDither(uint2 px, uint frame)
{
    float2 p = float2(px) + float(frame & 63u) * float2(5.588238, 5.588238);
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float Remap(float v, float lo, float hi, float nLo, float nHi)
{
    return nLo + saturate((v - lo) / max(hi - lo, 1e-5)) * (nHi - nLo);
}

// Evaluates volumetric cloud density at world position p (metres) and normalized altitude hNorm [0..1].
float SampleCloudDensity(float3 p, float hNorm, bool cheap)
{
    float globalCov = Atmo.SunColorCoverage.w;
    float2 windOff = Atmo.CloudWindOffset.xy;
    float2 weather = EvaluateCloudWeather(p.xz, windOff, globalCov);
    float cov = weather.x;
    if (cov <= 0.01) return 0.0;

    float cloudType = weather.y;
    // Flat cumulus bottoms, rounded billowing cauliflower tops scaled by local cloudType.
    float topHeight = lerp(0.42, 0.92, cloudType);
    float hGrad = smoothstep(0.0, 0.14, hNorm) * smoothstep(topHeight, topHeight * 0.48, hNorm);
    if (hGrad <= 0.005) return 0.0;

    // Slight wind shear tilts cumulus tops gently downwind.
    float3 samplePos = p - float3(windOff.x, 0.0, windOff.y) + float3(windOff.x, 0.0, windOff.y) * (hNorm * 0.04);
    float4 baseNoise = CloudShapeTex.SampleLevel(samplePos * 0.00034, 0.0);
    float lowFbm = baseNoise.g * 0.625 + baseNoise.b * 0.25 + baseNoise.a * 0.125;
    float baseShape = Remap(baseNoise.r, -(1.0 - lowFbm), 1.0, 0.0, 1.0);
    baseShape *= hGrad;

    // Apply macro coverage curve.
    float d = Remap(baseShape, 1.0 - cov * 0.86, 1.0, 0.0, 1.0);
    if (d <= 0.002) return 0.0;

    if (!cheap)
    {
        // High-frequency detail erosion carves crisp cauliflower cumulus puffs along outer edges.
        float4 det = CloudShapeTex.SampleLevel(samplePos * 0.0021 + float3(0.0, Atmo.CameraPosTime.w * 0.004, 0.0), 0.0);
        float detFbm = det.g * 0.625 + det.b * 0.25 + det.a * 0.125;
        float detMod = lerp(detFbm, 1.0 - detFbm, saturate(hNorm * 4.0));
        d = Remap(d, detMod * 0.38, 1.0, 0.0, 1.0);
    }

    // Crisp optical density gives defined bright cumulus tops and volumetric self-shadow folds.
    float densityScale = Atmo.CloudLayer.z * 0.00175 * lerp(0.55, 1.45, saturate(hNorm * 2.2));
    return max(d, 0.0) * densityScale;
}

// 4-step directional light march toward the sun inside the cloud shell.
float MarchSunOpticalDepth(float3 p, float3 toSun, float altMin, float invThick)
{
    const float stepDists[4] = { 85.0, 220.0, 480.0, 1050.0 };
    const float stepLens[4]  = { 115.0, 185.0, 340.0, 680.0 };
    float od = 0.0;
    for (int i = 0; i < 4; i++)
    {
        float3 lp = p + toSun * stepDists[i];
        float h = (lp.y - altMin) * invThick;
        if (h >= 0.0 && h <= 1.0)
            od += SampleCloudDensity(lp, h, i >= 2) * stepLens[i];
    }
    return od;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 texSize = uint2(Atmo.ScreenAndFrame.xy);
    if (tid.x >= texSize.x || tid.y >= texSize.y) return;

    float2 uv = (float2(tid.xy) + 0.5) / float2(texSize);
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);

    float4 nearP = mul(float4(ndc, 1.0, 1.0), Atmo.InvViewProj);
    float4 farP  = mul(float4(ndc, 0.5, 1.0), Atmo.InvViewProj);
    float3 rd = normalize(farP.xyz / farP.w - nearP.xyz / nearP.w);

    float coverage = Atmo.SunColorCoverage.w;
    if (coverage <= 0.01 || rd.y <= -0.025)
    {
        OutClouds[tid.xy] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    float3 camPos = Atmo.CameraPosTime.xyz;
    float altMin = Atmo.CloudLayer.x;
    float thick  = max(Atmo.CloudLayer.y, 200.0);
    float altMax = altMin + thick;
    float invThick = 1.0 / thick;

    // Intersect camera ray with spherical cloud shell [PlanetR + altMin, PlanetR + altMax].
    float3 planetOrigin = float3(0.0, PlanetR + max(camPos.y, 0.0), 0.0);
    float2 hitInner = RaySphereIntersect(planetOrigin, rd, PlanetR + altMin);
    float2 hitOuter = RaySphereIntersect(planetOrigin, rd, PlanetR + altMax);
    float tStart = max(hitInner.y, 0.0);
    float tEnd   = min(hitOuter.y, 44000.0);
    if (tEnd <= tStart + 10.0)
    {
        OutClouds[tid.xy] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    float3 toSun = -normalize(Atmo.SunDirIntensity.xyz);
    float sunVis = smoothstep(-0.06, 0.08, toSun.y);
    float3 sunColor = Atmo.SunColorCoverage.rgb * (Atmo.SunDirIntensity.w * 0.92 * sunVis);

    // Sample sky dome for cloud ambient fill (zenith top bounce + horizon/ground underside fill).
    float3 skyTop = SkyLut.SampleLevel(DirectionToSkyLutUv(float3(0.0, 0.95, 0.0)), 0.0).rgb;
    float3 skyHor = SkyLut.SampleLevel(DirectionToSkyLutUv(normalize(float3(rd.x, 0.04, rd.z))), 0.0).rgb;

    // Dual-lobe Henyey-Greenstein phase (bright forward silver-lining + soft back-scatter).
    float cosTheta = dot(rd, toSun);
    float phase = lerp(PhaseHG(cosTheta, 0.78), PhaseHG(cosTheta, -0.25), 0.38) * 1.45 + 0.16;

    // Adaptive step count: 24 steps straight up, 36 steps near horizon (temporally accumulated via IGN).
    uint frameIdx = uint(Atmo.ScreenAndFrame.z);
    int maxSteps = int(lerp(36.0, 24.0, saturate(rd.y * 2.5)));
    float marchLen = tEnd - tStart;
    float baseStep = marchLen / float(maxSteps);
    float jitter = IgnDither(tid.xy, frameIdx);

    float t = tStart + baseStep * jitter;
    float transmittance = 1.0;
    float3 radiance = float3(0.0, 0.0, 0.0);
    float weightedDist = 0.0;
    float weightSum = 0.0;

    for (int i = 0; i < maxSteps; i++)
    {
        if (t >= tEnd || transmittance < 0.015) break;

        float3 sp = camPos + rd * t;
        // Spherical altitude above planet surface so distant clouds curve gracefully toward the horizon.
        float3 rel = float3(rd.x * t, PlanetR + max(camPos.y, 0.0) + rd.y * t, rd.z * t);
        float alt = length(rel) - PlanetR;
        float hNorm = (alt - altMin) * invThick;

        if (hNorm >= 0.0 && hNorm <= 1.0)
        {
            float d = SampleCloudDensity(sp, hNorm, false);
            if (d > 1e-5)
            {
                float sunOd = MarchSunOpticalDepth(sp, toSun, altMin, invThick);

                // Multi-scattering 2-octave Beer-Lambert + Beer-Powder edge luminous contrast.
                float beer1 = exp(-sunOd * 1.15);
                float beer2 = exp(-sunOd * 0.28) * 0.45;
                float powder = 1.0 - exp(-sunOd * 2.2);
                float directEnergy = max(beer1, beer2) * lerp(1.0, 0.45 + 0.85 * powder, 0.65);

                float3 directLight = sunColor * (directEnergy * phase);
                // Ambient: cool sky-lit tops + slightly shadowed undersides for crisp 3D cumulus volume.
                float3 ambientLight = lerp(skyHor * 0.32 + float3(0.04, 0.05, 0.07), skyTop * 0.72 + skyHor * 0.25,
                    saturate(hNorm * 1.15));

                float3 sampleCol = directLight + ambientLight * lerp(0.55, 1.0, hNorm);
                float stepExt = d * baseStep;
                float stepTrans = exp(-stepExt);
                float3 stepScatter = sampleCol * (1.0 - stepTrans);

                radiance += transmittance * stepScatter;
                transmittance *= stepTrans;

                float w = (1.0 - stepTrans) * transmittance;
                weightedDist += t * w;
                weightSum += w;
            }
        }
        t += baseStep;
    }

    // Distance aerial perspective blends far horizon clouds seamlessly into the atmospheric horizon.
    float cloudAlpha = 1.0 - transmittance;
    if (cloudAlpha > 0.001)
    {
        float meanDist = weightSum > 1e-4 ? (weightedDist / weightSum) : tStart;
        float horizonFade = 1.0 - exp(-max(meanDist - 6000.0, 0.0) * 0.000055);
        radiance = lerp(radiance, skyHor * cloudAlpha, horizonFade * 0.82);
    }

    float4 current = float4(min(radiance, 64.0), saturate(transmittance));

    // Temporal reprojection at infinity for rock-solid, noise-free volumetric clouds.
    bool reset = Atmo.ScreenAndFrame.w > 0.5;
    if (!reset)
    {
        float4 prevClip = mul(float4(camPos + rd * 16000.0, 1.0), Atmo.PrevViewProj);
        if (prevClip.w > 1e-4)
        {
            float2 prevNdc = prevClip.xy / prevClip.w;
            float2 prevUv = float2(prevNdc.x * 0.5 + 0.5, 0.5 - prevNdc.y * 0.5);
            if (all(prevUv > 0.004) && all(prevUv < 0.996))
            {
                float4 history = PrevClouds.SampleLevel(prevUv, 0.0);
                // Blend faster when camera rotates quickly to prevent smearing, slower when steady.
                float motion = length((prevUv - uv) * float2(texSize));
                float alpha = lerp(0.12, 0.42, saturate(motion * 0.08));
                current = lerp(history, current, alpha);
            }
        }
    }

    OutClouds[tid.xy] = current;
}
