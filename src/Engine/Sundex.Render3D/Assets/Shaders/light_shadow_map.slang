// Draws a shadow caster into one face of a point or spot light's shadow map.
import sundex_bindless;
import r3d_rt_common;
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
    int AlphaTexture; // cuts out triangles of RtVertex, or -1
    int Pad;
};
[[vk::push_constant]] ConstantBuffer<CasterPush> Push;

static const uint ClampSampler = 0u; // Sampler.LinearClamp

struct CasterVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
};

[shader("vertex")]
CasterVertex vertexMain(uint vid : SV_VertexID, uint baseVertex : SV_StartVertexLocation)
{
    CasterVertex o;
    o.Uv = float2(0.0);
    float* v = (float*)Push.Positions + (vid + baseVertex) * Push.Stride;
    float4 p = float4(v[0], v[1], v[2], 1.0);
    // Unused leaf cards of a tree are NaN. All their corners go to one point, so nothing is drawn.
    if (any(isnan(p)))
    {
        o.Pos = float4(0.0, 0.0, 0.0, 1.0);
        return o;
    }
    if (Push.AlphaTexture >= 0) o.Uv = UnpackRtHalfUV(asuint(v[4]));
    float3 world = float3(dot(Push.Row0, p), dot(Push.Row1, p), dot(Push.Row2, p));
    float3 q = LightShadowFacePoint(world - Push.Light.xyz, Push.Face);
    o.Pos = float4(q.xy, Push.Light.w, q.z);
    return o;
}

[shader("fragment")]
void fragmentMain(CasterVertex i)
{
    // Far cards read averaged alpha, which needles rarely bring to a half.
    if (Push.AlphaTexture >= 0
        && sxTextures[Push.AlphaTexture].Sample(sxSamplers[ClampSampler], i.Uv).a < 0.35) discard;
}
