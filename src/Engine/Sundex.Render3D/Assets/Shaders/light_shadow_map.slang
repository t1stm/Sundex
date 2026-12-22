// Draws a shadow caster into one face of a point or spot light's shadow map.
import r3d_light_shadow_map;

struct CasterPush
{
    float4 Row0; // the caster's transform: world = (dot(Row0, p), dot(Row1, p), dot(Row2, p))
    float4 Row1;
    float4 Row2;
    float4 Light; // position, near plane
    uint64_t Positions;
    uint Stride; // floats from one vertex to the next
    uint Face;
};
[[vk::push_constant]] ConstantBuffer<CasterPush> Push;

[shader("vertex")]
float4 vertexMain(uint vid : SV_VertexID, uint baseVertex : SV_StartVertexLocation) : SV_Position
{
    float* v = (float*)Push.Positions + (vid + baseVertex) * Push.Stride;
    float4 p = float4(v[0], v[1], v[2], 1.0);
    // Unused leaf cards of a tree are NaN. All their corners go to one point, so nothing is drawn.
    if (any(isnan(p))) return float4(0.0, 0.0, 0.0, 1.0);
    float3 world = float3(dot(Push.Row0, p), dot(Push.Row1, p), dot(Push.Row2, p));
    float3 q = LightShadowFacePoint(world - Push.Light.xyz, Push.Face);
    return float4(q.xy, Push.Light.w, q.z);
}

[shader("fragment")]
void fragmentMain() {}
