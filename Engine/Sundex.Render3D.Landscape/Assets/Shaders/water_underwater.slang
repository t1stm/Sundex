// Linear-HDR underwater post-process pass (DrawPostProcess between MsaaResolve and Exposure/Bloom/Tonemap).
// Applies Beer-Lambert underwater distance fog, projected dual-layer caustics, Snell's window, and
// smooth meniscus transition when the camera crosses the waterline.
import r3d_atmosphere;
import water_common;

struct WaterUnderwaterUniforms
{
    float4x4 InvViewProj;
    float4 CameraPosNear;          // xyz = cameraPos, w = nearPlane
    float4 SunDirIntensity;        // xyz = light travel direction, w = sunIntensity
    float4 SunColorAndTime;        // rgb = sunColor, w = time
    float4 ShallowColorAndClarity; // rgb = shallowColor, w = clarity
    float4 DeepColorAndSurfaceY;   // rgb = deepColor, w = waterSurfaceY
    float4 ScreenAndMeniscus;      // xy = renderSize, z = 1/width, w = 1/height
    float4 AmbientAndSubmerge;     // rgb = ambientSky * intensity, w = submergeDepth (surfaceY - camY)
};

[[vk::binding(1, 0)]] ConstantBuffer<WaterUnderwaterUniforms> Params;
[[vk::binding(2, 0)]] Sampler2D HdrInput;
[[vk::binding(3, 0)]] Sampler2D<float> SceneDepth;
[[vk::binding(4, 0)]] Sampler2D SkyLut;
[[vk::binding(5, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> HdrOutput;

float3 reconstructWorld(float2 uv, float rawDepth)
{
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 world = mul(float4(ndc, rawDepth, 1.0), Params.InvViewProj);
    return world.xyz / max(abs(world.w), 1e-6);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 size = uint2(Params.ScreenAndMeniscus.xy + 0.5);
    if (tid.x >= size.x || tid.y >= size.y)
        return;

    float2 uv = (float2(tid.xy) + 0.5) * Params.ScreenAndMeniscus.zw;
    float time = Params.SunColorAndTime.w;
    float submerge = Params.AmbientAndSubmerge.w;
    float meniscusBlend = saturate(submerge / 0.14);

    // Subtle underwater refraction wobble.
    float2 wobble = float2(
        sin(uv.y * 22.0 + time * 2.1),
        cos(uv.x * 18.0 - time * 1.7)) * (0.0022 * meniscusBlend);
    float2 sampleUv = clamp(uv + wobble, float2(0.001), float2(0.999));

    float4 src = HdrInput.SampleLevel(sampleUv, 0.0);
    if (meniscusBlend <= 1e-4)
    {
        HdrOutput[tid.xy] = src;
        return;
    }

    float rawZ = SceneDepth.SampleLevel(sampleUv, 0.0).r;
    float nearP = Params.CameraPosNear.w;
    float3 camPos = Params.CameraPosNear.xyz;
    float3 toSun = -normalize(Params.SunDirIntensity.xyz);
    float surfaceY = Params.DeepColorAndSurfaceY.w;
    float clarity = max(Params.ShallowColorAndClarity.w, 0.5);
    float3 shallowColor = Params.ShallowColorAndClarity.rgb;
    float3 deepColor = Params.DeepColorAndSurfaceY.rgb;

    // Reconstruct ray direction and world distance.
    float3 farPos = reconstructWorld(sampleUv, max(rawZ, 1e-4));
    float3 ray = farPos - camPos;
    float dist = rawZ > 1e-5 ? length(ray) : 95.0;
    float3 rayDir = ray / max(length(ray), 1e-5);

    float3 color = src.rgb;

    // 1. Projected dual-layer caustics onto submerged geometry.
    float sunUp = smoothstep(-0.02, 0.20, toSun.y);
    if (rawZ > 1e-5 && farPos.y < surfaceY && sunUp > 0.01)
    {
        float depthBelowSurface = max(surfaceY - farPos.y, 0.0);
        float cMask = exp(-depthBelowSurface * (0.35 / max(clarity * 0.25, 0.5))) * (1.0 - smoothstep(14.0, 42.0, dist));
        float caust = evalWaterCaustics(farPos.xz, time, toSun) * cMask * sunUp;
        color += Params.SunColorAndTime.rgb * (Params.SunDirIntensity.w * 0.20 * caust);
    }

    // 2. Beer-Lambert underwater exponential absorption and in-scattered water fog.
    float3 sigma = waterExtinctionCoeffs(shallowColor, deepColor, clarity * 1.4);
    float3 absorb = exp(-sigma * dist);
    float depthDarken = exp(-max(submerge, 0.0) * 0.14);
    float3 sunAmbient = Params.AmbientAndSubmerge.rgb + Params.SunColorAndTime.rgb * (Params.SunDirIntensity.w * 0.22 * sunUp);
    float3 fogColor = lerp(deepColor, shallowColor, saturate(rayDir.y * 0.5 + 0.5)) * sunAmbient * depthDarken;

    // 3. Snell's window bright refracted sky cone looking upward toward the surface.
    if (rayDir.y > 0.15)
    {
        float snell = smoothstep(0.54, 0.78, rayDir.y);
        float3 skyCol = SkyLut.SampleLevel(DirectionToSkyLutUv(rayDir), 0.0).rgb;
        float surfaceDist = max((surfaceY - camPos.y) / max(rayDir.y, 0.15), 0.0);
        float skyFade = exp(-surfaceDist * (0.28 / max(clarity * 0.3, 0.5)));
        fogColor = lerp(fogColor, skyCol * 0.85, snell * skyFade * 0.65);
    }

    float3 underwater = color * absorb + fogColor * (1.0 - absorb);
    float3 finalColor = lerp(src.rgb, underwater, meniscusBlend);
    HdrOutput[tid.xy] = float4(finalColor, src.a);
}
