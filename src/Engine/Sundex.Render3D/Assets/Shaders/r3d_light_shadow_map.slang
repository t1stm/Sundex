// The shadow maps of the point and spot lights: six square faces around a light, 90 degrees each, with reversed depth.
module r3d_light_shadow_map;

// A point relative to the light as a face sees it: right, up, and how far ahead of the light it is. The faces are
// +X, -X, +Y, -Y, +Z and -Z. Must match LightShadowCubes.FaceSees.
public float3 LightShadowFacePoint(float3 fromLight, uint face)
{
    uint axis = face >> 1u;
    float2 side = axis == 0u ? fromLight.zy : axis == 1u ? fromLight.xz : fromLight.xy;
    return float3(side, (face & 1u) == 0u ? fromLight[axis] : -fromLight[axis]);
}

public uint LightShadowFace(float3 fromLight)
{
    float3 a = abs(fromLight);
    uint axis = a.x >= a.y && a.x >= a.z ? 0u : a.y >= a.z ? 1u : 2u;
    return axis * 2u + (fromLight[axis] < 0.0 ? 1u : 0u);
}
