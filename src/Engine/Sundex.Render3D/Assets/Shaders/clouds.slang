// Half-resolution volumetric cloud raymarcher with Schneider/Nubis Perlin-Worley 3D noise,
// Beer-Powder multi-scattering, dual-lobe Henyey-Greenstein silver lining, horizon aerial fade,
// and built-in temporal reprojection. QuarterRate traces one pixel of each 2x2 a frame and moves the others from the
// last frame (Schneider and Vos 2015).
import r3d_atmosphere;

[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereUniforms> Atmo;
[[vk::binding(2, 0)]] Sampler2D SkyLut;
[[vk::binding(3, 0)]] Sampler3D CloudShapeTex;
[[vk::binding(4, 0)]] Sampler2D PrevClouds;
[[vk::binding(5, 0)]] RWTexture2D<float4> OutClouds;

[[vk::binding(6, 0)]] Sampler2D PrevDistance;
[[vk::binding(7, 0)]] RWTexture2D<float> OutDistance;
[[vk::binding(8, 0)]] Sampler2D DepthTex;

[SpecializationConstant] const bool QuarterRate = false;

static const uint2 QuarterOrder[4] = { uint2(0u, 0u), uint2(1u, 1u), uint2(1u, 0u), uint2(0u, 1u) };
static const float NoCloudDistance = 44000.0; // what OutDistance holds for clear sky. 0 is for pixels that weren't needed.

static const float PlanetR = 6360000.0;
static const float4 ClearCloud = float4(0.0, 0.0, 0.0, 1.0);
groupshared float4 CurrentTile[8][8];
groupshared uint TileNeeded;

// Interleaved gradient noise (Jimenez 2014), shifted through its strata each frame.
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

// The tangent-plane expansion stays within 0.1 m over the cloud march's 44 km range.
float ShellAltitude(float3 p)
{
    return p.y + dot(p.xz, p.xz) * (0.5 / PlanetR);
}

float2 IntersectShell(float cameraAltitude, float3 rd, float shellAltitude)
{
    float b = (PlanetR + cameraAltitude) * rd.y;
    float c = (cameraAltitude - shellAltitude) * (2.0 * PlanetR + cameraAltitude + shellAltitude);
    float d = b * b - c;
    if (d < 0.0) return float2(-1.0);
    float q = -b - (b >= 0.0 ? sqrt(d) : -sqrt(d));
    float other = q == 0.0 ? 0.0 : c / q;
    return float2(min(q, other), max(q, other));
}

// 4-step directional light march toward the sun inside the same shell as the view march.
float MarchSunOpticalDepth(float3 p, float3 shellPos, float3 toSun, float altMin, float invThick)
{
    const float stepDists[4] = { 85.0, 220.0, 480.0, 1050.0 };
    const float stepLens[4]  = { 115.0, 185.0, 340.0, 680.0 };
    float od = 0.0;
    for (int i = 0; i < 4; i++)
    {
        float3 lp = p + toSun * stepDists[i];
        float h = (ShellAltitude(shellPos + toSun * stepDists[i]) - altMin) * invThick;
        if (h >= 0.0 && h <= 1.0)
            od += SampleCloudDensity(lp, h, i >= 2) * stepLens[i];
    }
    return od;
}

float4 TraceClouds(uint2 px, float3 rd, out float meanDist)
{
    meanDist = 0.0;
    if (Atmo.SunColorCoverage.w <= 0.01) return ClearCloud;

    float3 camPos = Atmo.CameraPosTime.xyz;
    float altMin = Atmo.CloudLayer.x;
    float thick = max(Atmo.CloudLayer.y, 200.0);
    float invThick = 1.0 / thick;

    float2 hitInner = IntersectShell(camPos.y, rd, altMin);
    float2 hitOuter = IntersectShell(camPos.y, rd, altMin + thick);
    float tStart = max(hitOuter.x, 0.0);
    float tEnd = min(hitOuter.y, NoCloudDistance);
    if (tStart >= hitInner.x && tStart < hitInner.y)
        tStart = hitInner.y;
    else if (hitInner.x > tStart)
        tEnd = min(tEnd, hitInner.x);
    if (rd.y < 0.0 && camPos.y >= 0.0)
    {
        float2 ground = IntersectShell(camPos.y, rd, 0.0);
        if (ground.x >= 0.0) tEnd = min(tEnd, ground.x);
    }
    if (tEnd <= tStart + 10.0) return ClearCloud;

    float3 toSun = -normalize(Atmo.SunDirIntensity.xyz);
    float sunVis = smoothstep(-0.06, 0.08, toSun.y);
    float3 sunColor = Atmo.SunColorCoverage.rgb * (Atmo.SunDirIntensity.w * 0.92 * sunVis);

    // Sample sky dome for cloud ambient fill (zenith top bounce + horizon/ground underside fill).
    float3 skyTop = SkyLut.SampleLevel(DirectionToSkyLutUv(float3(0.0, 0.95, 0.0)), 0.0).rgb;
    float3 skyHor = SkyLut.SampleLevel(DirectionToSkyLutUv(normalize(float3(rd.x, 0.04, rd.z))), 0.0).rgb;

    // Dual-lobe Henyey-Greenstein phase (bright forward silver-lining + soft back-scatter).
    float cosTheta = dot(rd, toSun);
    float phase = lerp(PhaseHG(cosTheta, 0.78), PhaseHG(cosTheta, -0.25), 0.38) * 1.45 + 0.16;

    // Shorten the first strata on long grazing paths. A fixed count avoids horizontal
    // transitions where changing the count would move every sample on the ray.
    int Steps = clamp(int(Atmo.CloudWindOffset.w), 4, 30);
    float marchLen = tEnd - tStart;
    float bias = 0.45 * smoothstep(3000.0, 20000.0, marchLen);
    float stepLen = (marchLen / Steps) * (1.0 - bias + bias / Steps);
    float stepGrowth = (marchLen / Steps) * (2.0 * bias / Steps);
    float jitter = IgnDither(px, uint(Atmo.ScreenAndFrame.z) >> (QuarterRate ? 2u : 0u));
    float segmentStart = tStart;
    float transmittance = 1.0;
    float3 radiance = float3(0.0, 0.0, 0.0);
    float weightedDist = 0.0;
    float weightSum = 0.0;

    for (int i = 0; i < Steps; i++)
    {
        if (transmittance < 0.015) break;

        float t = segmentStart + stepLen * jitter;
        float3 rayOffset = rd * t;
        float3 sp = camPos + rayOffset;
        float3 shellPos = rayOffset + float3(0.0, camPos.y, 0.0);
        float hNorm = (ShellAltitude(shellPos) - altMin) * invThick;

        if (hNorm >= 0.0 && hNorm <= 1.0)
        {
            float d = SampleCloudDensity(sp, hNorm, false);
            if (d > 1e-5)
            {
                float sunOd = MarchSunOpticalDepth(sp, shellPos, toSun, altMin, invThick);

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
                float stepExt = d * stepLen;
                float stepTrans = exp(-stepExt);
                float3 stepScatter = sampleCol * (1.0 - stepTrans);

                radiance += transmittance * stepScatter;
                float w = (1.0 - stepTrans) * transmittance;
                transmittance *= stepTrans;
                weightedDist += t * w;
                weightSum += w;
            }
        }
        segmentStart += stepLen;
        stepLen += stepGrowth;
        jitter = frac(jitter + 0.618034);
    }

    float cloudAlpha = 1.0 - transmittance;
    if (cloudAlpha <= 0.001) return ClearCloud;

    meanDist = weightedDist / weightSum;
    float horizonFade = 1.0 - exp(-max(meanDist - 6000.0, 0.0) * 0.000055);
    radiance = lerp(radiance, skyHor * cloudAlpha, horizonFade * 0.82);
    float distanceFade = 1.0 - smoothstep(38000.0, NoCloudDistance, meanDist);
    return lerp(ClearCloud, float4(min(radiance, 64.0), saturate(transmittance)), distanceFade);
}

// Whether one of this lane's 3x3 pixels shows the sky. A tile's 64 lanes cover its 16x16 full-resolution pixels and the
// four around them, which is how far UpsampleClouds (sky.slang) reaches.
bool SeesSky(uint2 tile, uint2 lane)
{
    uint2 depthSize;
    DepthTex.GetDimensions(depthSize.x, depthSize.y);
    // At a quarter of the rate a tile is 32x32 and a lane looks at 5x5.
    int side = QuarterRate ? 5 : 3;
    int2 first = int2(tile * (QuarterRate ? 32u : 16u) + lane * uint(side)) - 4;
    float farthest = 1.0;
    for (int i = 0; i < side * side; i++)
        farthest = min(farthest, DepthTex.Load(int3(clamp(first + int2(i % side, i / side), int2(0), int2(depthSize) - 1), 0)).r);
    return farthest <= 0.0;
}

struct MovedCloud
{
    float4 Color;
    float Distance; // 0 when the last frame doesn't have it
    float Expected; // how far the cloud was from the last camera
    float Motion;   // in pixels
};

// What the last frame shows of a cloud dist away along rd.
MovedCloud MoveCloud(float2 uv, float2 size, float3 rd, float dist)
{
    MovedCloud m;
    m.Color = ClearCloud;
    m.Distance = 0.0;
    m.Expected = 0.0;
    m.Motion = 0.0;
    if (Atmo.ScreenAndFrame.w >= 0.5) return m;
    float3 prevPoint = Atmo.CameraPosTime.xyz + rd * dist - float3(Atmo.WindDelta.x, 0.0, Atmo.WindDelta.y);
    float4 prevClip = mul(float4(prevPoint, 1.0), Atmo.PrevViewProj);
    if (prevClip.w <= 0.0) return m;
    float2 prevUv = SkyNdcToUv(prevClip.xy / prevClip.w);
    float2 inset = 0.5 / size;
    if (any(prevUv < inset) || any(prevUv > 1.0 - inset)) return m;
    // None of the four pixels that the filter mixes may be one that wasn't needed.
    float4 distances = PrevDistance.Gather(prevUv);
    if (any(distances <= 0.0)) return m;
    m.Color = PrevClouds.SampleLevel(prevUv, 0.0);
    m.Distance = PrevDistance.SampleLevel(prevUv, 0.0).r;
    m.Expected = distance(prevPoint, Atmo.PrevCameraPos.xyz);
    m.Motion = length((prevUv - uv) * size);
    return m;
}

// One lane has a 2x2 block: it traces the pixel whose turn it is and any that the last frame doesn't have.
void TraceBlock(uint2 block, uint2 lane, uint2 size, bool needed)
{
    uint2 blocks = (size + 1u) / 2u;
    bool inBounds = all(block < blocks);
    uint turn = uint(Atmo.ScreenAndFrame.z) & 3u;
    float2 fsize = float2(size);
    float distances[4];
    float4 colors[4];
    float3 rays[4];
    float guesses[4];

    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        uint2 px = min(block * 2u + QuarterOrder[i], size - 1u);
        rays[i] = ReconstructSkyDirection((float2(px) + 0.5) / fsize, Atmo.ClipToWorldDirection);
        // Only the parallax of a moving camera depends on this.
        float known = PrevDistance.Load(int3(int2(px), 0)).r;
        guesses[i] = known > 0.0 ? known : 10000.0;
    }

    // The loop's first round is the pixel's turn on every lane, so that all lanes trace together.
    if (inBounds && needed)
    {
        for (uint i = 0u; i < 4u; i++)
        {
            uint k = (turn + i) & 3u;
            uint2 px = min(block * 2u + QuarterOrder[k], size - 1u);
            if (i > 0u)
            {
                MovedCloud moved = MoveCloud((float2(px) + 0.5) / fsize, fsize, rays[k], guesses[k]);
                colors[k] = moved.Color;
                distances[k] = moved.Distance;
                if (moved.Distance > 0.0) continue;
            }
            colors[k] = TraceClouds(px, rays[k], distances[k]);
            if (distances[k] <= 0.0) distances[k] = NoCloudDistance;
        }
    }
    CurrentTile[lane.y][lane.x] = inBounds && needed ? colors[turn] : ClearCloud;
    GroupMemoryBarrierWithGroupSync();
    if (!inBounds) return;

    if (needed)
    {
        uint2 px = min(block * 2u + QuarterOrder[turn], size - 1u);
        bool cloud = distances[turn] < NoCloudDistance;
        MovedCloud moved = MoveCloud((float2(px) + 0.5) / fsize, fsize, rays[turn], cloud ? distances[turn] : guesses[turn]);
        if (moved.Distance > 0.0)
        {
            uint2 upper = min(uint2(7), lane + blocks - 1u - block);
            int2 center = int2(lane);
            float4 current = colors[turn];
            float4 l = CurrentTile[center.y][max(center.x - 1, 0)];
            float4 r = CurrentTile[center.y][min(center.x + 1, int(upper.x))];
            float4 t = CurrentTile[max(center.y - 1, 0)][center.x];
            float4 b = CurrentTile[min(center.y + 1, int(upper.y))][center.x];
            float4 slack = float4(0.02, 0.02, 0.02, 0.06);
            float4 history = clamp(moved.Color, min(current, min(min(l, r), min(t, b))) - slack,
                max(current, max(max(l, r), max(t, b))) + slack);
            // Thin cloud that some rays miss is a mix of cloud and clear sky, not a mismatch.
            bool clear = !cloud || moved.Distance >= NoCloudDistance;
            float weight = clear ? 1.0 : 1.0 - smoothstep(max(80.0, moved.Expected * 0.08), max(160.0, moved.Expected * 0.16),
                abs(moved.Distance - moved.Expected));
            // A pixel's turn comes every fourth frame, so under a moving camera it takes in more of what is new than at
            // the full rate.
            weight *= lerp(0.88, 0.4, saturate(moved.Motion * 0.08));
            colors[turn] = lerp(current, history, weight);
            if (!cloud) distances[turn] = moved.Distance;
        }
    }
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        uint2 px = block * 2u + QuarterOrder[i];
        if (any(px >= size)) continue;
        OutClouds[px] = needed ? colors[i] : ClearCloud;
        OutDistance[px] = needed ? distances[i] : 0.0;
    }
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 groupId : SV_GroupID, uint3 tid : SV_DispatchThreadID, uint3 lane : SV_GroupThreadID)
{
    uint2 size = uint2(Atmo.ScreenAndFrame.xy);
    bool inBounds = all(tid.xy < size);
    if (all(lane.xy == 0u)) TileNeeded = 0u;
    GroupMemoryBarrierWithGroupSync();
    if (Atmo.CloudWindOffset.z > 0.5 || SeesSky(groupId.xy, lane.xy)) InterlockedOr(TileNeeded, 1u);
    GroupMemoryBarrierWithGroupSync();
    if (QuarterRate)
    {
        TraceBlock(tid.xy, lane.xy, size, TileNeeded != 0u);
        return;
    }
    if (TileNeeded == 0u)
    {
        if (!inBounds) return;
        OutClouds[tid.xy] = ClearCloud;
        OutDistance[tid.xy] = 0.0;
        return;
    }

    float2 uv = (float2(tid.xy) + 0.5) / float2(size);
    float3 rd = ReconstructSkyDirection(uv, Atmo.ClipToWorldDirection);
    float meanDist = 0.0;
    float4 current = inBounds ? TraceClouds(tid.xy, rd, meanDist) : ClearCloud;

    CurrentTile[lane.y][lane.x] = current;
    GroupMemoryBarrierWithGroupSync();
    if (!inBounds) return;

    bool cloud = meanDist > 0.0;
    if (!cloud)
    {
        // Only the parallax of a moving camera depends on this.
        float known = PrevDistance.Load(int3(int2(tid.xy), 0)).r;
        meanDist = known > 0.0 ? known : 10000.0;
    }
    MovedCloud moved = MoveCloud(uv, float2(size), rd, meanDist);
    if (!cloud) meanDist = NoCloudDistance;
    if (moved.Distance > 0.0)
    {
        uint2 upper = min(uint2(7), lane.xy + size - 1u - tid.xy);
        int2 center = int2(lane.xy);
        float4 l = CurrentTile[center.y][max(center.x - 1, 0)];
        float4 r = CurrentTile[center.y][min(center.x + 1, int(upper.x))];
        float4 t = CurrentTile[max(center.y - 1, 0)][center.x];
        float4 b = CurrentTile[min(center.y + 1, int(upper.y))][center.x];
        float4 slack = float4(0.02, 0.02, 0.02, 0.06);
        float4 history = clamp(moved.Color, min(current, min(min(l, r), min(t, b))) - slack,
            max(current, max(max(l, r), max(t, b))) + slack);
        // Thin cloud that some rays miss is a mix of cloud and clear sky, not a mismatch.
        bool clear = !cloud || moved.Distance >= NoCloudDistance;
        float weight = clear ? 1.0 : 1.0 - smoothstep(max(80.0, moved.Expected * 0.08), max(160.0, moved.Expected * 0.16),
            abs(moved.Distance - moved.Expected));
        weight *= lerp(0.88, 0.55, saturate(moved.Motion * 0.08));
        current = lerp(current, history, weight);
        if (!cloud) meanDist = moved.Distance;
    }

    OutClouds[tid.xy] = current;
    OutDistance[tid.xy] = meanDist;
}
