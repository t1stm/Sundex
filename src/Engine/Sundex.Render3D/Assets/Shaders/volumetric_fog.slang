// Light that the air scatters to the camera, in view-aligned cells up to FogReach: the haze of ApplyAerialPerspective with
// the sun's shadows in it, and the beams of point and spot lights. After Wronski 2014 (cells aligned with the view) and
// Hillaire 2015 (the light along a slice in closed form).
import r3d_common;
import r3d_atmosphere;
import r3d_fog;
import r3d_lighting;
import r3d_light_shadow_map;

struct FogInfo
{
    float3 Jitter;       // where in its cell each one looks for the sun this frame: 0.25 or 0.75 on each axis
    float Blend;         // how much of the sun's visibility is new, 1 without history
    float LampStrength;  // 1 is what the haze's density gives
    float ShadedHaze;    // how much of its light the haze keeps in the shade
    float LampMapNear;
    float LampMapResolution;
    float SunShadows;    // 0 when the sun casts no shadows, so that nothing keeps it out of rooms
};
[[vk::binding(10, 0)]] ConstantBuffer<FogInfo> Info;
[[vk::binding(11, 0)]] Sampler3D SunBefore;         // how much of the sun reaches each cell, last frame
[[vk::binding(12, 0)]] RWTexture3D<float> SunNow;
[[vk::binding(13, 0)]] RWTexture2D<float4> OutFog;  // slices side by side: scattered light, transmittance
[[vk::binding(14, 0)]] Sampler2DArrayShadow LampMaps;
[[vk::binding(15, 0)]] StructuredBuffer<uint> MapOfLight;
[[vk::binding(16, 0)]] Sampler3D LampRayTex; // r3d_rt_fog_lamps
[[vk::binding(17, 0)]] Sampler3D SkyRayTex; // r3d_rt_fog_sky

[SpecializationConstant] const bool LampShadows = false; // whether 14 and 15 hold the lamps' shadow maps
[SpecializationConstant] const bool LampRays = false; // whether 16 is there, which then takes their place
[SpecializationConstant] const bool SkyRays = false; // whether 17 is there

static const float LampAnisotropy = 0.65;
static const uint FirstSamples = 4u;

float3 ViewToWorld(float3 v) { return mul((float3x3)Frame.ViewMatrix, v); }

float3 CellPoint(float2 cell, float viewDepth, float2 size)
{
    float2 ndc = SkyUvToNdc(cell / size);
    return Frame.CameraPosNear.xyz + ViewToWorld(float3(ndc / Frame.ScreenProj.zw, -1.0)) * viewDepth;
}

float SunVisibility(uint3 cell, float2 size, float3 center)
{
    float4 clip = mul(float4(center, 1.0), Frame.PrevViewProj);
    float3 before = float3(SkyNdcToUv(clip.xy / max(clip.w, 1e-4)), FogSliceOf(clip.w) / float(FogSlices));
    bool known = Info.Blend < 1.0 && clip.w > 0.0 && all(before >= 0.0) && all(before <= 1.0);
    uint samples = known ? 1u : FirstSamples;
    float sun = 0.0;
    for (uint i = 0u; i < samples; i++)
    {
        // Four corners of a cube that together have every pair of coordinates once.
        float3 at = frac(Info.Jitter + 0.5 * float3(uint3(i & 1u, i >> 1u, (i ^ (i >> 1u)) & 1u)));
        sun += SunReachesAir(CellPoint(float2(cell.xy) + at.xy, FogSliceDepth(float(cell.z) + at.z), size));
    }
    sun /= float(samples);
    return known ? lerp(SunBefore.SampleLevel(before, 0.0).r, sun, Info.Blend) : sun;
}

// The point and spot lights' light that the slice from start to end along the ray scatters to the camera, per unit of the
// haze's density and averaged over the slice. No beam may pass through a wall: with shadow maps only lamps that have one
// count, and with rays LampsReaching has to scale the sum.
float3 LampLight(uint cluster, float3 ray, float start, float end)
{
    float3 sum = float3(0.0);
    if (!LampShadows && !LampRays) return sum;
    float3 camPos = Frame.CameraPosNear.xyz;
    uint count = min(ClusterCounts[cluster], MaxLightsPerCluster);
    for (uint i = 0u; i < count; i++)
    {
        uint index = ClusterIndices[cluster * MaxLightsPerCluster + i];
        float4 bounds = LightBounds[index];
        float3 toLamp = bounds.xyz - camPos;
        float closest = dot(toLamp, ray);
        float missSq = max(dot(toLamp, toLamp) - closest * closest, 0.0);
        float radiusSq = bounds.w * bounds.w;
        uint map = LampShadows ? MapOfLight[index] : 0u;
        if (missSq >= radiusSq || map == NoLightShadowMap) continue;

        // The part of the slice within reach. Everything but the inverse square is taken at its middle.
        float halfChord = sqrt(radiusSq - missSq);
        float a = max(start, closest - halfChord);
        float b = min(end, closest + halfChord);
        if (a >= b) continue;
        float t = 0.5 * (a + b);
        float3 fromLamp = camPos + ray * t - bounds.xyz;
        float dSq = dot(fromLamp, fromLamp);
        float window = saturate(1.0 - (dSq * dSq) / (radiusSq * radiusSq));
        LightShade shade = LightShades[index];
        float dist = sqrt(max(dSq, 1e-6));
        float3 travel = fromLamp / dist;
        float spot = saturate(dot(travel, shade.SpotDirScale.xyz) + shade.SpotDirScale.w);
        // Lamps beyond the reach of the shadows have none, so they fade in on the way there.
        float fade = 1.0 - smoothstep(Frame.LightShadowFadeStart, Frame.LightShadowFadeEnd, length(toLamp) - bounds.w);
        float share = fade * window * window * spot * spot * PhaseHG(-dot(travel, ray), LampAnisotropy);
        if (share <= 0.0) continue;
        if (LampShadows && !LightShadowMapVisible(LampMaps, map, fromLamp, Info.LampMapNear, Info.LampMapResolution)) continue;

        // 1 / (d^2 + 1) integrated along the slice, so that a lamp smaller than a slice doesn't blink as it moves through.
        float k = sqrt(missSq + 1.0);
        float average = (atan((b - closest) / k) - atan((a - closest) / k)) / (k * (end - start));
        sum += shade.ColorIntensity.rgb * (shade.ColorIntensity.w * share * average);
    }
    return sum * Info.LampStrength;
}

// The share of the lamps' light that nothing blocks.
float LampsReaching(float3 at)
{
    if (!LampRays) return 1.0;
    float2 lamps = LampRayTex.SampleLevel(at, 0.0).rg;
    return lamps.g > 1e-6 ? saturate(lamps.r / lamps.g) : 0.0;
}

// How much of the sky's light the haze gets. Between houses it keeps nearly all, as their walls send light back. What comes
// through windows counts for little.
float SkyReaching(float3 at)
{
    return SkyRays ? smoothstep(0.0, 0.5, SkyRayTex.SampleLevel(at, 0.0).r) : 1.0;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint3 cells;
    SunNow.GetDimensions(cells.x, cells.y, cells.z);
    if (any(tid.xy >= cells.xy)) return;
    float2 size = float2(cells.xy);
    float2 center = float2(tid.xy) + 0.5;
    float2 fragCoord = center / size * Frame.ScreenProj.xy;

    float3 camPos = Frame.CameraPosNear.xyz;
    float3 ray = CellPoint(center, 1.0, size) - camPos;
    float perDepth = length(ray); // meters along the ray for each meter of view depth
    ray /= perDepth;
    float3 toSun = -normalize(Frame.SunDirIntensity.xyz);
    float3 sunColor = Frame.SunColor.rgb * Frame.SunColor.w;
    float3 inShade = HazeColor(ray, toSun, sunColor, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog.w, 0.0)
        * Info.ShadedHaze;
    float3 inSun = HazeColor(ray, toSun, sunColor, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog.w, 1.0);
    float3 valley = ValleyHazeColor(Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.ValleyHaze);
    // Clouds soften shadows. They don't darken the haze, as they don't beyond the volume. A sun or moon that hardly shines
    // casts none, and at 0 its shadow maps aren't drawn anymore.
    float shadowDepth = saturate(Frame.SunDirIntensity.w) * EvaluateCloudShadow(camPos, toSun, Frame.CloudShadowInfo.xy,
        Frame.CloudShadowInfo.z, Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);

    float3 light = float3(0.0);
    float transmittance = 1.0;
    float near = 0.0;
    for (uint z = 0u; z < FogSlices; z++)
    {
        float far = FogSliceDepth(float(z) + 1.0);
        float middle = 0.5 * (near + far);
        float3 p = camPos + ray * (perDepth * middle);
        float sun = SunVisibility(uint3(tid.xy, z), size, p);
        SunNow[uint3(tid.xy, z)] = sun;
        // Beyond the volume the haze is all lit, so its shadows fade out before.
        float shadowed = shadowDepth * (1.0 - smoothstep(0.75 * FogReach, FogReach, middle));
        float direct = sun * shadowed * Info.SunShadows;
        sun = 1.0 - (1.0 - sun) * shadowed;

        float start = perDepth * near;
        float end = perDepth * far;
        float haze = HazeOpticalDepth(camPos.y, ray.y, start, end, Frame.AtmosphereFog);
        float low = ValleyHazeOpticalDepth(camPos.y + ray.y * start, camPos.y + ray.y * end, end - start, Frame.ValleyHaze);
        float depth = haze + low;
        if (depth > 1e-7)
        {
            uint cluster = ClusterIndex(fragCoord, middle);
            float3 at = float3(center / size, (float(z) + 0.5) / float(FogSlices));
            float sky = SkyReaching(at);
            // All but the sun's own rays comes from the sky, also what clouds add in the shade.
            float3 rays = (haze * (inSun - inShade) + low * valley * (1.0 - Info.ShadedHaze)) * direct;
            float3 all = haze * lerp(inShade, inSun, sun) + low * valley * lerp(Info.ShadedHaze, 1.0, sun);
            float3 ambient = (rays + (all - rays) * sky) / depth;
            // Indoors the sky isn't what lights the air.
            float4 probe = ProbeLight(p, cluster);
            float3 source = lerp(ambient, probe.rgb, probe.a) + LampLight(cluster, ray, start, end)
                * LampsReaching(at);
            float passes = exp(-depth);
            light += source * (transmittance * (1.0 - passes));
            transmittance *= passes;
        }
        uint2 tile = uint2(z % FogTilesPerRow, z / FogTilesPerRow) * cells.xy;
        OutFog[tile + tid.xy] = float4(min(light, 64.0), transmittance);
        near = far;
    }
}
