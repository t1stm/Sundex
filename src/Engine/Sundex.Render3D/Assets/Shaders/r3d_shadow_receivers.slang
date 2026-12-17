// Where the sun's shadow cascades are read, after s&box's ShadowReceivers (MIT): the camera's frustum, between its
// near plane and the farthest depth of each cascade's box, widened by a margin. A caster whose bounds, swept the way
// the light travels, can't reach that space shades no pixel through the cascade, so a cascade may leave it out. Then
// the cascade only holds every caster for points in that space (ShadowReceiverContains).
module r3d_shadow_receivers;

public struct ShadowReceivers
{
    public float4 Planes[4]; // the frustum's side planes, normals in, moved out by the margin
    public float4 Depth;     // xyz = the camera's forward, w = -dot(forward, camera): a point's view depth is dot(xyz, p) + w
    public float4 Range;     // x = the nearest receiver depth; y, z, w = the farthest for cascades 0, 1 and 2
    public float4 Light;     // xyz = the way the light travels; w = how many cascades, from the first, leave casters out
};

public bool ShadowReceiverCulls(ShadowReceivers r, uint cascade) { return float(cascade) < r.Light.w; }

// Whether the cascade holds every caster that shadows p.
public bool ShadowReceiverContains(ShadowReceivers r, uint cascade, float3 p)
{
    if (!ShadowReceiverCulls(r, cascade)) return true;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
        if (dot(r.Planes[i].xyz, p) + r.Planes[i].w < 0.0) return false;
    float depth = dot(r.Depth.xyz, p) + r.Depth.w;
    return depth >= r.Range.x && depth <= r.Range[cascade + 1u];
}

// Whether a sphere's shadow can reach the cascade's receivers: not when the sphere is outside one of their bounds
// and moving the way the light travels never brings it closer.
public bool ShadowReceiverReachable(ShadowReceivers r, uint cascade, float3 center, float radius)
{
    if (!ShadowReceiverCulls(r, cascade)) return true;
    float3 light = r.Light.xyz;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        if (dot(r.Planes[i].xyz, light) <= 0.0 && dot(r.Planes[i].xyz, center) + r.Planes[i].w + radius < 0.0)
            return false;
    }
    float depth = dot(r.Depth.xyz, center) + r.Depth.w;
    float along = dot(r.Depth.xyz, light);
    if (along <= 0.0 && depth + radius < r.Range.x) return false;
    if (along >= 0.0 && depth - radius > r.Range[cascade + 1u]) return false;
    return true;
}
