// Camera-facing soft discs, six vertices each, pulled from the AoSoA(64) particle buffer.
import sundex;

struct DrawPush
{
    uint64_t Particles;
    uint Count;
    uint Pad;
    float4 Right;   // camera right, size
    float4 Up;      // camera up
    float4 Color;   // rgb, intensity
};
[[vk::push_constant]] ConstantBuffer<DrawPush> Push;

struct ParticleVertex
{
    float4 Pos : SV_Position;
    float2 Corner : TEXCOORD0;
    float Fade : TEXCOORD1;
};

[shader("vertex")]
ParticleVertex vertexMain(uint vid : SV_VertexID)
{
    uint i = vid / 6u;
    static const float2 corners[6] = { float2(-1, -1), float2(1, -1), float2(1, 1), float2(-1, -1), float2(1, 1), float2(-1, 1) };
    float2 corner = corners[vid % 6u];

    uint posAddress = sxComputeAddress(2u, 32u, 64u, 16u, 0u, Push.Count, i);
    uint velAddress = sxComputeAddress(2u, 32u, 64u, 16u, 16u, Push.Count, i);
    float4 posAge = asfloat(((uint4*)(Push.Particles + posAddress))[0]);
    float4 velLife = asfloat(((uint4*)(Push.Particles + velAddress))[0]);
    float t = velLife.w > 0.0 ? saturate(posAge.w / velLife.w) : 1.0;

    ParticleVertex o;
    float3 world = posAge.xyz + (corner.x * Push.Right.xyz + corner.y * Push.Up.xyz) * Push.Right.w;
    o.Pos = mul(float4(world, 1.0), View.ViewProjection);
    o.Corner = corner;
    o.Fade = smoothstep(0.0, 0.15, t) * (1.0 - smoothstep(0.6, 1.0, t));
    return o;
}

[shader("fragment")]
float4 fragmentMain(ParticleVertex i) : SV_Target0
{
    float a = saturate(1.0 - dot(i.Corner, i.Corner));
    return float4(Push.Color.rgb * Push.Color.w * a * a * i.Fade, 1.0);
}
