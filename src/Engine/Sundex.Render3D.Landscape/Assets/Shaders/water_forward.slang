// Water surface forward shading pass (DrawTransparent):
// Gerstner waves modulated by WindField, dual-phase river flow advection, interactive ripple wakes,
// depth-guarded refraction with Beer-Lambert absorption, shoreline/crest foam, sky+cloud+SSR reflections,
// cascaded sun shadows, clustered local lights, and atmospheric aerial perspective.
import sundex;
import r3d_common;
import r3d_lighting;
import r3d_atmosphere;
import r3d_fog;
import wind_field;
import water_common;
#ifdef RT_REFLECTIONS
import r3d_rt_reflection;
#endif

[[vk::binding(10, 0)]] ConstantBuffer<WaterFrameUniforms> WaterFrame;
[[vk::binding(11, 0)]] StructuredBuffer<WaterBodyParamsGpu> WaterBodies;
[[vk::binding(12, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(13, 0)]] Sampler2D WindTex0;
[[vk::binding(14, 0)]] Sampler2D WindTex1;
[[vk::binding(15, 0)]] Sampler2D RippleTex;
[[vk::binding(16, 0)]] Sampler2D SceneColor;
[[vk::binding(17, 0)]] Sampler2D<float> SceneDepth;
[[vk::binding(18, 0)]] Sampler2D SkyLut;
[[vk::binding(19, 0)]] Sampler2D CloudsTex;

[[vk::push_constant]] ConstantBuffer<WaterDrawPush> WaterPush;

struct WaterVertIn
{
    [[vk::location(0)]] float3 Position : POSITION;
    [[vk::location(1)]] float2 FlowDir : TEXCOORD0;
    [[vk::location(2)]] float2 RiverUV : TEXCOORD1;
    [[vk::location(3)]] float2 Meta : TEXCOORD2; // y = edgeFeather
};

struct WaterVertOut
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float2 FlowDir : TEXCOORD1;
    float2 RiverUV : TEXCOORD2;
    float EdgeFeather : TEXCOORD3;
    nointerpolation uint BodyIndex : TEXCOORD4;
};

[shader("vertex")]
WaterVertOut vertexMain(WaterVertIn v)
{
    uint bodyIdx = WaterPush.BodyIndex;
    WaterBodyParamsGpu body = WaterBodies[bodyIdx];

    float3 worldPos = v.Position;
    if (WaterPush.IsOcean != 0u)
    {
        // Camera-centered ocean grid snapped to 2 m increments to prevent vertex swimming.
        float2 snapCam = floor(WaterFrame.CameraAndState.xz * 0.5) * 2.0;
        worldPos.xz += snapCam;
        worldPos.y = WaterPush.OceanElevation;
    }

    float dist = length(worldPos - WaterFrame.CameraAndState.xyz);
    float distFade = 1.0 - smoothstep(140.0, 650.0, dist);
    WindSample w = sampleWindCascaded(WindTex0, WindTex1, Wind, worldPos.xz);
    WaterWaveEval wave = evalGerstnerWaves(
        worldPos.xz,
        WaterFrame.RippleOriginAndInvSize.w,
        body.DeepColorAndWaveScale.w,
        w.velocity,
        w.gust,
        distFade);

    // Damp vertical wave displacement on narrow river banks so edges stay tucked cleanly into terrain.
    float bankMask = body.SurfaceInfo.y > 0.5 && body.SurfaceInfo.y < 1.5
        ? saturate(1.0 - abs(v.RiverUV.y) * 0.75)
        : 1.0;
    worldPos += wave.Offset * (bankMask * v.Meta.y);

    WaterVertOut o;
    o.Pos = ViewClip(worldPos);
    // As in roadClipPosition.
    if (WaterPush.IsFar != 0u) o.Pos.z *= 1.0 + 0.012 * smoothstep(400.0, 1000.0, dist);
    o.WorldPos = worldPos;
    o.FlowDir = v.FlowDir;
    o.RiverUV = v.RiverUV;
    o.EdgeFeather = v.Meta.y;
    o.BodyIndex = bodyIdx;
    return o;
}

float3 reconstructWorldPos(float2 screenUv, float rawDepth)
{
    float2 ndc = float2(screenUv.x * 2.0 - 1.0, 1.0 - screenUv.y * 2.0);
    float4 clip = float4(ndc, rawDepth, 1.0);
    float4 world = mul(clip, WaterFrame.InvViewProj);
    return world.xyz / max(abs(world.w), 1e-6);
}

float2 waterScreenUv(float4 clip)
{
    float2 ndc = clip.xy / clip.w;
    return float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
}

// False on Android: Turnip gives a pixel beside the water's edge garbage there, which bloom spreads over the picture.
[SpecializationConstant] const bool AverageQuads = true;

// The mean over the 2x2 pixels that are shaded together. Ripples scatter neighbouring reflected rays over leaves and the
// gaps between them, which shows as dots. Call it in uniform control flow, before any discard.
float4 quadAverage(float4 value, float2 pixel)
{
    float2 side = 0.5 - float2(uint2(pixel) & 1u); // to the other pixel's half way
    value += ddx_fine(value) * side.x;
    return value + ddy_fine(value) * side.y;
}

// Follows a reflected ray over SceneDepth, in steps that grow with the distance, to the shore across a lake.
float4 traceWaterSsr(float3 worldPos, float3 reflDir)
{
    const float growth = SimpleShading ? 1.6 : 1.24;
    const int steps = SimpleShading ? 14 : 34;
    float nearP = Frame.CameraPosNear.w;
    float before = 0.0;
    float t = 0.35;
    for (int i = 0; i < steps; i++)
    {
        float4 clip = ViewClip(worldPos + reflDir * t);
        if (clip.w <= nearP)
            break;
        float2 uv = waterScreenUv(clip);
        if (any(uv < 0.0) || any(uv > 1.0))
            break;
        float sceneZ = SceneDepth.SampleLevel(uv, 0.0).r;
        // Reversed-Z: the scene is closer than the ray, so the ray has passed behind something.
        if (sceneZ * clip.w > clip.z)
        {
            // What's further in front of the ray than the step is long was never reached.
            if (clip.w - nearP / sceneZ < max(0.6, (t - before) * 1.6))
            {
                float2 hit = uv;
                float near = before;
                float far = t;
                for (int j = 0; j < 5; j++)
                {
                    float middle = 0.5 * (near + far);
                    float4 c = ViewClip(worldPos + reflDir * middle);
                    float2 at = waterScreenUv(c);
                    if (SceneDepth.SampleLevel(at, 0.0).r * c.w > c.z)
                    {
                        far = middle;
                        hit = at;
                    }
                    else near = middle;
                }
                float edge = min(min(hit.x, 1.0 - hit.x) * 1.6, hit.y);
                return float4(SceneColor.SampleLevel(hit, 0.0).rgb, smoothstep(0.0, 0.08, edge));
            }
        }
        before = t;
        t *= growth;
    }
    return float4(0.0, 0.0, 0.0, 0.0);
}

float waterGgxSpecular(float3 N, float3 V, float3 L, float roughness)
{
    float nl = saturate(dot(N, L));
    float nv = max(dot(N, V), 1e-4);
    if (nl <= 0.0) return 0.0;
    float3 H = normalize(V + L);
    float nh = saturate(dot(N, H));
    float a = max(roughness * roughness, 0.002);
    float a2 = a * a;
    float dDen = (nh * a2 - nh) * nh + 1.0;
    float D = a2 / (3.14159265 * dDen * dDen);
    float gv = nl * sqrt((nv - nv * a2) * nv + a2);
    float gl = nv * sqrt((nl - nl * a2) * nl + a2);
    float Vis = 0.5 / max(gv + gl, 1e-5);
    return min(D * Vis * nl, 12.0);
}

[shader("fragment")]
float4 fragmentMain(WaterVertOut i, bool isFrontFace : SV_IsFrontFace) : SV_Target0
{
    float footprint = sqrt(max(length(ddx(i.WorldPos.xz)) * length(ddy(i.WorldPos.xz)), 1e-8));
    WaterBodyParamsGpu body = WaterBodies[i.BodyIndex];
    float3 shallowColor = body.ShallowColorAndClarity.rgb;
    float clarity = max(body.ShallowColorAndClarity.w, 0.25);
    float3 deepColor = body.DeepColorAndWaveScale.rgb;
    float waveScale = body.DeepColorAndWaveScale.w;
    float foamThreshold = body.OpticalParams.x;
    float flowSpeed = body.OpticalParams.y;
    float refractStrength = body.OpticalParams.z;
    float roughness = clamp(body.OpticalParams.w, 0.02, 0.65);

    float time = WaterFrame.RippleOriginAndInvSize.w;
    float2 screenUv = i.Pos.xy * WaterFrame.ScreenAndMisc.xy;
    float nearP = Frame.CameraPosNear.w;

    float rawSceneZ = SceneDepth.SampleLevel(screenUv, 0.0).r;
    float linWaterZ = nearP / max(i.Pos.z, 1e-6);
    float linSceneZ = rawSceneZ > 1e-6 ? nearP / rawSceneZ : linWaterZ + 80.0;
    float viewDepth = max(linSceneZ - linWaterZ, 0.0);

    float3 sceneWorld = rawSceneZ > 1e-6
        ? reconstructWorldPos(screenUv, rawSceneZ)
        : i.WorldPos - float3(0.0, 25.0, 0.0);
    float vertDepth = max(i.WorldPos.y - sceneWorld.y, 0.0);
    // It covers the ground it's drawn on.
    if (WaterPush.IsFar != 0u)
    {
        float unseen = smoothstep(400.0, 1000.0, linWaterZ);
        viewDepth = max(viewDepth, 4.0 * unseen);
        vertDepth = max(vertDepth, 2.0 * unseen);
    }
    // Combine vertical and view-ray depths so shallow glancing edges stay soft while deep drop-offs absorb accurately.
    float effDepth = min(viewDepth, max(vertDepth * 1.45, viewDepth * 0.35));

    // Soft shoreline feathering (zero hard intersection edge).
    float edgeAlpha = smoothstep(0.0, 0.045, viewDepth) * i.EdgeFeather;
    bool alive = edgeAlpha > 0.001 && isFrontFace; // the others only run for their quad's sake

    float3 toCam = Frame.CameraPosNear.xyz - i.WorldPos;
    float camDist = length(toCam);
    float3 V = toCam / max(camDist, 1e-5);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);

    // 1. Evaluate wind-modulated Gerstner + dual-phase flow/capillary detail + interactive ripple normals.
    float distFade = 1.0 - smoothstep(140.0, 650.0, camDist);
    WindSample wind = sampleWindCascaded(WindTex0, WindTex1, Wind, i.WorldPos.xz);
    WaterWaveEval wave = evalGerstnerWaves(i.WorldPos.xz, time, waveScale, wind.velocity, wind.gust, distFade);

    float variance;
    float2 detailGrad = evalDetailRippleGrad(
        i.WorldPos.xz, i.FlowDir, flowSpeed, wind.velocity, time, waveScale, wave.Gusts, footprint, variance);
    float2 interGrad = sampleInteractiveRippleGrad(RippleTex, WaterFrame.RippleOriginAndInvSize, i.WorldPos.xz);
    float3 N = normalize(float3(
        wave.Normal.x - detailGrad.x - interGrad.x,
        wave.Normal.y,
        wave.Normal.z - detailGrad.y - interGrad.y));

    // 2. Reflections: SkyLut + cloud hint + SSR raymarch with Schlick Fresnel (F0 = 0.02).
    // Waves too small to see tilt what is reflected upwards and make the water less of a mirror near the horizon.
    float unseen = sqrt(variance);
    float NdotV = saturate(dot(N, V));
    float fresnel = 0.02 + 0.98 * pow(1.0 - NdotV, 5.0 * exp(-2.69 * unseen)) / (1.0 + 22.7 * unseen * sqrt(unseen));
    float3 R = reflect(-V, N);
    R.y = 0.5 * (R.y + sqrt(R.y * R.y + 0.006)) + 0.9 * unseen;
    R = normalize(R);
    float4 reflected = float4(0.0); // w counts the pixels that have one
    if (alive)
    {
        float3 skyRay = normalize(float3(R.x, max(R.y, 0.008), R.z));
        float3 skyRefl = SkyLut.SampleLevel(DirectionToSkyLutUv(skyRay), 0.0).rgb;
        float cloudCov = Frame.CloudShadowInfo.z;
        if (cloudCov > 0.01 && R.y > 0.02)
        {
            float4 ahead = mul(float4(R, 0.0), View.ViewProjection);
            if (ahead.w > 1e-3)
            {
                float2 clUv = waterScreenUv(ahead);
                float seen = smoothstep(0.0, 0.1, min(clUv.x, 1.0 - clUv.x)) * smoothstep(-0.5, 0.0, clUv.y);
                float4 clouds = CloudsTex.SampleLevel(saturate(clUv), 0.0);
                skyRefl = lerp(skyRefl, skyRefl * clouds.a + clouds.rgb, seen);
            }
        }

        float4 ssr = traceWaterSsr(i.WorldPos, R);
        float3 offScreen = skyRefl;
#ifdef RT_REFLECTIONS
        // The scene on screen has more in it than the traced one, such as grass, so rays only fill in what isn't on screen.
        float3 traced;
        if (ssr.a < 0.999 && TraceReflection(i.WorldPos + float3(0.0, 0.02, 0.0), R, camDist, unseen, traced))
            offScreen = traced;
#endif
        float3 value = lerp(offScreen, ssr.rgb, ssr.a);
        if (all(isfinite(value))) reflected = float4(value, 1.0);
    }
    if (AverageQuads && !SimpleShading) reflected = quadAverage(reflected, i.Pos.xy);
    float3 reflection = reflected.rgb / max(reflected.a, 1e-4);

    // Only now, as quadAverage needs all four pixels of the quad.
    if (edgeAlpha <= 0.001)
        discard;

    if (!isFrontFace)
    {
        // Looking upward at the water meniscus from underwater (Snell's window + total internal reflection).
        float3 Ndown = -N;
        float cosTheta = saturate(dot(Ndown, V));
        float snell = smoothstep(0.55, 0.78, cosTheta); // ~48.6 deg air-water critical cone
        float3 skyRefr = SkyLut.SampleLevel(DirectionToSkyLutUv(float3(-V.x, max(-V.y, 0.02), -V.z)), 0.0).rgb;
        float3 underColor = lerp(deepColor * 0.45, skyRefr * 1.15, snell);
        return float4(underColor, 0.88 * edgeAlpha);
    }

    // 3. Depth-guarded refraction & Beer-Lambert optical absorption.
    float4 bend = mul(float4(-N.x, 0.0, -N.z, 0.0), View.ViewProjection);
    float2 refractOffset = float2(bend.x, -bend.y) * (5.0 * refractStrength * min(effDepth, 1.5) * 0.5 / linWaterZ);
    float2 refrUv = clamp(screenUv + refractOffset, float2(0.002), float2(0.998));
    float refrRawZ = SceneDepth.SampleLevel(refrUv, 0.0).r;
    // Foreground guard: if refracted sample is closer than water pixel (reversed-Z: refrRawZ > i.Pos.z), reject offset.
    if (refrRawZ > i.Pos.z)
    {
        refrUv = screenUv;
        refrRawZ = rawSceneZ;
    }
    float3 bgColor = SceneColor.SampleLevel(refrUv, 0.0).rgb;
    // The scene already has the fog in front of the water, which step 7 adds for all of it.
    float4 fogInFront = FogInFront(i.WorldPos);
    bgColor = max(bgColor - fogInFront.rgb, 0.0) / max(fogInFront.a, 0.05);
    float linRefrZ = refrRawZ > 1e-6 ? nearP / refrRawZ : linSceneZ;
    float refrDepth = max(linRefrZ - linWaterZ, 0.0);

    float3 sigma = waterExtinctionCoeffs(shallowColor, deepColor, clarity);
    float3 transmittance = exp(-sigma * refrDepth);
    // Light is absorbed on its way down to the bed too.
    float bedDepth = refrDepth * saturate(vertDepth / max(viewDepth, 1e-3));
    float3 toBed = exp(-sigma * bedDepth * 1.15);

    // Subtle sunlit underwater caustics on shallow beds.
    float sunUp = smoothstep(-0.02, 0.18, sunL.y);
    float shadow = SunShadow(i.WorldPos, float3(0.0, 1.0, 0.0), i.Pos.xy, 1.0, 1.0);
    float cloudShadow = EvaluateCloudShadow(
        i.WorldPos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
        Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);
    float sunVis = shadow * cloudShadow * sunUp;

    float3 refrWorld = refrRawZ > 1e-6 ? reconstructWorldPos(refrUv, refrRawZ) : sceneWorld;
    float causticsFade = smoothstep(0.05, 0.45, bedDepth) * exp(-bedDepth * 0.35) * (1.0 - smoothstep(0.02, 0.12, footprint));
    float caustics = causticsFade * sunVis > 0.002 ? evalWaterCaustics(refrWorld.xz, time, sunL) : 0.0;
    float3 bedLit = bgColor * toBed * (1.0 + causticsFade * sunVis * (7.0 * caustics - 0.35));

    // Fresh water scatters back a few percent of the light, so it's dark where the bed is out of sight.
    float3 ambientWater = Frame.AmbientSky.rgb * Frame.AmbientSky.w + Frame.SunColor.rgb * (Frame.SunDirIntensity.w * 0.24 * sunVis);
    float3 scatterColor = lerp(shallowColor * 0.20, deepColor * 0.60, 1.0 - exp(-refrDepth / clarity)) * ambientWater;
    float3 refracted = bedLit * transmittance + scatterColor * (1.0 - transmittance);

    // 4. Fresnel blend of the reflection over the refraction.
    float3 color = lerp(refracted, reflection, fresnel);

    // 5. Direct Sun/Moon GGX specular shimmer + clustered point/spot lights.
    roughness = sqrt(sqrt(roughness * roughness * roughness * roughness + 2.0 * variance));
    if (sunVis > 0.001)
    {
        float spec = waterGgxSpecular(N, V, sunL, roughness);
        color += Frame.SunColor.rgb * (Frame.SunDirIntensity.w * spec * sunVis * 0.45);
    }

    uint cluster = ClusterIndex(i.Pos.xy, linWaterZ);
    uint lCount = min(ClusterCounts[cluster], MaxLightsPerCluster);
    for (uint li = 0u; li < lCount; li++)
    {
        uint idx = ClusterIndices[cluster * MaxLightsPerCluster + li];
        float4 bounds = LightBounds[idx];
        LightShade ls = LightShades[idx];
        float3 toLight = bounds.xyz - i.WorldPos;
        float d2 = dot(toLight, toLight);
        float r = bounds.w;
        if (d2 >= r * r) continue;
        float3 L = toLight * rsqrt(max(d2, 1e-12));
        float spot = saturate(dot(-L, ls.SpotDirScale.xyz) + ls.SpotDirScale.w);
        if (spot <= 0.0) continue;
        float win = saturate(1.0 - (d2 * d2) / (r * r * r * r));
        float atten = (win * win * spot * spot) / (d2 + 1.0);
        float spec = waterGgxSpecular(N, V, L, max(roughness, 0.06));
        color += ls.ColorIntensity.rgb * (ls.ColorIntensity.w * atten * (spec * 0.65 + 0.08 * saturate(dot(N, L))));
    }

    // 6. Shoreline & wave-crest foam.
    if (foamThreshold > 0.001)
    {
        float foamNoise = evalShoreFoam(i.WorldPos.xz, i.FlowDir, flowSpeed, time);
        // Small waves leave little foam on the shore. In rivers it gathers where fast water runs over a shallow bed.
        bool river = body.SurfaceInfo.y > 0.5 && body.SurfaceInfo.y < 1.5;
        float churn = river ? smoothstep(1.2, 3.4, flowSpeed) : saturate(waveScale * 1.1);
        float shoreMask = 1.0 - smoothstep(0.0, foamThreshold, vertDepth);
        float shoreBand = smoothstep(0.70, 1.05, shoreMask * 0.35 + foamNoise * 0.80) * shoreMask * shoreMask
                        * smoothstep(0.0, 0.03, viewDepth) * churn;
        float rapids = river ? smoothstep(0.66, 0.92, foamNoise) * churn * (1.0 - smoothstep(0.15, 0.6, vertDepth)) : 0.0;
        float crestFoam = smoothstep(0.45, 0.85, wave.Crest * foamNoise) * 0.55;
        float rippleFoam = smoothstep(0.18, 0.55, length(interGrad)) * 0.35;
        float foam = saturate(max(max(shoreBand, rapids), max(crestFoam, rippleFoam)));
        float3 foamLit = float3(0.92, 0.96, 0.98) * (Frame.AmbientSky.rgb * Frame.AmbientSky.w + Frame.SunColor.rgb * (Frame.SunDirIntensity.w * 0.35 * sunVis) + 0.08);
        color = lerp(color, foamLit, foam * 0.85);
    }

    // 7. Aerial perspective so distant water merges cleanly into atmospheric haze.
    color = ApplyHaze(color, i.WorldPos);

    return float4(color, edgeAlpha);
}
