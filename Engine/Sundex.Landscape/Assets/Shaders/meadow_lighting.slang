module meadow_lighting;

import r3d_lighting;
import r3d_common;
import surface_noise;
import wind_field;

float meadowPatch(float2 coord, float footprint, float scale)
{
    float weight = frequencyFade(footprint / scale);
    return weight > 0.0 ? (surfacePerlin(coord / scale) - 0.5) * weight : 0.0;
}

public float3 botanicalTint(float2 worldXZ, float footprint, float moisture, float stand)
{
    float2 alongSlope = float2(dot(worldXZ, float2(0.82, 0.57)), dot(worldXZ, float2(-0.57, 0.82)));
    float broad = meadowPatch(alongSlope * float2(0.72, 1.0) + float2(93.7, 17.4), footprint, 55.0);
    float patch = meadowPatch(alongSlope + float2(-7.3, 108.2), footprint, 30.0);
    float mottle = meadowPatch(worldXZ + float2(48.2, -11.1), footprint, 12.0);
    float botanical = broad * 1.45 + patch * 0.85 + (0.5 - moisture) * 0.31;
    float dryness = smoothstep(0.05, 0.31, botanical) * frequencyFade(footprint / 55.0);
    float trough = smoothstep(0.04, 0.30, -botanical) * frequencyFade(footprint / 55.0);
    float edge = smoothstep(0.04, 0.25, stand) * (1.0 - smoothstep(0.45, 0.72, stand));
    float shrub = smoothstep(0.03, 0.22, mottle) * (0.22 + 0.78 * edge);
    float3 tint = lerp(float3(1.0), float3(1.42, 1.17, 0.67), dryness);
    tint = lerp(tint, float3(0.66, 0.78, 0.84), trough);
    return lerp(tint, float3(0.73, 0.88, 0.69), shrub);
}

public void applyDistantMeadow(inout Surface surface, inout DirectSurfaceLighting direct, inout float sunVisibility,
    float2 worldXZ, float3 groundNormal, float3 toViewer, float3 toSun, float footprint,
    float weight, float moisture, float stand, WindFieldParams windParams, Sampler2D windTex0, Sampler2D windTex1)
{
    if (weight <= 0.001) return;

    surface.BaseColor *= lerp(float3(1.0), botanicalTint(worldXZ, footprint, moisture, stand), weight);

    float wave = 0.0;
    float bandWeight = weight * frequencyFade(footprint * 0.042);
    if (bandWeight > 0.001)
    {
        float3 wind = sampleMeadowWind(windTex0, windTex1, windParams, worldXZ);
        wave = (wind.z - windParams.gustStrength * 0.66 - 0.125) * bandWeight;
        float2 lean = (wind.xy - windParams.globalWindDir * 0.83) * (0.043 * bandWeight);
        surface.Normal = normalize(surface.Normal + float3(lean.x, 0.0, lean.y));
        surface.BaseColor *= 1.0 + 0.17 * wave;
    }

    float sunFacing = dot(groundNormal, toSun);
    float lostTuftVariance = 1.0 - frequencyFade(footprint * 1.55);
    float away = saturate(0.45 - dot(groundNormal.xz, toSun.xz));
    sunVisibility *= 1.0 - 0.23 * weight * lostTuftVariance * away * (1.0 - saturate(sunFacing));
    float grazing = 1.0 - saturate(dot(surface.Normal, toViewer));
    float backlight = smoothstep(-0.12, 0.92, dot(toViewer, -toSun));
    float lobe = grazing * grazing * (0.13 + 0.87 * backlight) * (0.6 + 0.4 * saturate(sunFacing));
    direct.SunTransmission = surface.BaseColor * float3(1.30, 1.12, 0.75) * (0.21 * weight * lobe * (1.0 + wave * 0.5));
}
