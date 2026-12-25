// Alpha-blended geometry, lit like the opaque pass.
import sundex;
import r3d_common;
import r3d_lighting;
import r3d_forward;
#ifdef RT_REFLECTIONS
import r3d_atmosphere;
import r3d_rt_gather_common;
import r3d_rt_reflection;
#endif

[shader("vertex")]
ForwardVertex vertexMain(uint vid : SV_VertexID, uint iid : SV_InstanceID,
    uint baseVertex : SV_StartVertexLocation, uint baseInstance : SV_StartInstanceLocation)
{
    return BuildForwardVertex(vid + baseVertex, LoadInstanceId(baseInstance + iid));
}

[shader("fragment")]
float4 fragmentMain(ForwardVertex i) : SV_Target0
{
    MaterialRecord mat = Materials[i.Material];
    Surface s = LoadSurface(mat, i.Uv, i.Normal, i.Tangent);
#ifdef RT_REFLECTIONS
    float mirror = MirrorWeight(s.Roughness);
    float4 color = float4(Shade(s, i.WorldPos, i.Pos, 1.0, 1.0, 1.0, float3(0.0), float4(0.0, 0.0, 0.0, mirror)), s.Alpha);
    if (mirror <= 0.0) return color;

    float3 toSurface = i.WorldPos - Frame.CameraPosNear.xyz;
    float dist = length(toSurface);
    toSurface /= dist;
    float3 n = dot(s.Normal, toSurface) > 0.0 ? -s.Normal : s.Normal;
    float3 reflected;
    TraceReflection(i.WorldPos + n * 0.02, reflect(toSurface, n), dist, 0.0, reflected);
    reflected = ApplyAerialPerspective(reflected, i.WorldPos, Frame.CameraPosNear.xyz, -normalize(Frame.SunDirIntensity.xyz),
        Frame.SunColor.rgb * Frame.SunColor.w, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb, Frame.AtmosphereFog, Frame.ValleyHaze);

    // However little the surface covers what is behind it, the reflection lies over all of it.
    float3 f0 = lerp(float3(0.04), s.BaseColor, s.Metallic);
    float3 share = mirror * (f0 + (1.0 - f0) * pow(1.0 - saturate(dot(n, -toSurface)), 5.0));
    float covers = 1.0 - (1.0 - s.Alpha) * (1.0 - max(share.r, max(share.g, share.b)));
    return float4((color.rgb * s.Alpha + reflected * share) / max(covers, 1e-4), covers);
#else
    return float4(Shade(s, i.WorldPos, i.Pos), s.Alpha);
#endif
}
