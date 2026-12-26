// Haze between the camera and what it sees: from the fog volume (volumetric_fog) up to FogReach, then analytic.
module r3d_fog;

import r3d_common;
__exported import r3d_fog_volume;
import r3d_atmosphere;

// The volume's fog in front of a point, without the haze behind the volume.
public float4 FogInFront(float3 worldPos)
{
    uint texture = uint(Frame.Cluster.w);
    if (texture == 0u) return float4(0.0, 0.0, 0.0, 1.0);
    float3 v = mul(float4(worldPos, 1.0), Frame.ViewMatrix).xyz;
    float viewDepth = max(-v.z, 1e-4);
    return LoadFog(texture, SkyNdcToUv(v.xy * Frame.ScreenProj.zw / viewDepth), viewDepth);
}

// A surface's color as the camera sees it through the air.
public float3 ApplyHaze(float3 color, float3 worldPos)
{
    float3 camPos = Frame.CameraPosNear.xyz;
    float3 toSun = -normalize(Frame.SunDirIntensity.xyz);
    float3 sunColor = Frame.SunColor.rgb * Frame.SunColor.w;
    if (Frame.Cluster.w <= 0.0)
        return ApplyAerialPerspective(color, worldPos, camPos, toSun, sunColor, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb,
            Frame.AtmosphereFog, Frame.ValleyHaze);

    float viewDepth = -mul(float4(worldPos, 1.0), Frame.ViewMatrix).z;
    if (viewDepth > FogReach)
    {
        float3 ray = worldPos - camPos;
        float dist = length(ray);
        ray /= dist;
        float start = dist * (FogReach / viewDepth);
        color = lerp(HazeColor(ray, toSun, sunColor, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog.w, 1.0),
            color, exp(-HazeOpticalDepth(camPos.y, ray.y, start, dist, Frame.AtmosphereFog)));
        color = lerp(ValleyHazeColor(Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.ValleyHaze),
            color, exp(-ValleyHazeOpticalDepth(camPos.y + ray.y * start, worldPos.y, dist - start, Frame.ValleyHaze)));
    }
    float4 fog = FogInFront(worldPos);
    return color * fog.a + fog.rgb;
}
