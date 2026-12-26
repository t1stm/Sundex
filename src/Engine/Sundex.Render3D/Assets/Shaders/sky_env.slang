// The sky as rough surfaces reflect it: sky_lut's picture filtered by GGX, in the same layout, one roughness per mip
// (Karis 2013's split sum, with the normal, view and reflected directions taken as one). Below the horizon it holds the
// ground's ambient light. r3d_lighting's SkyReflection reads it.
import r3d_atmosphere;

[[vk::binding(2, 0)]] Sampler2D SkyLut;
[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> Destination;

struct SkyEnvPush
{
    float3 Ground;     // the ambient light from below, in scene radiance
    float Roughness;
    uint2 Size;
    uint Samples;
    uint Pad;
};
[[vk::push_constant]] ConstantBuffer<SkyEnvPush> Push;

float3 Sky(float3 dir)
{
    float3 sky = SkyLut.SampleLevel(DirectionToSkyLutUv(float3(dir.x, max(dir.y, 0.0), dir.z)), 0.0).rgb;
    return lerp(sky, Push.Ground, saturate(-dir.y * 8.0)); // the ramp of BlendSkyIntoGround
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= Push.Size)) return;
    float3 n = SkyLutUvToDirection((float2(tid.xy) + 0.5) / float2(Push.Size));
    float3 up = abs(n.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 right = normalize(cross(up, n));
    float3 forward = cross(n, right);
    float a2 = Push.Roughness * Push.Roughness;
    a2 *= a2;

    float3 sum = 0.0;
    float weight = 0.0;
    for (uint i = 0u; i < Push.Samples; i++)
    {
        float2 xi = float2((float(i) + 0.5) / float(Push.Samples), float(reversebits(i)) * 2.3283064365386963e-10);
        float cosH = sqrt((1.0 - xi.x) / (1.0 + (a2 - 1.0) * xi.x));
        float sinH = sqrt(max(1.0 - cosH * cosH, 0.0));
        float phi = 2.0 * AtmoPi * xi.y;
        float cosL = 2.0 * cosH * cosH - 1.0;
        if (cosL <= 0.0) continue;
        float3 l = (right * cos(phi) + forward * sin(phi)) * (2.0 * cosH * sinH) + n * cosL;
        sum += Sky(l) * cosL;
        weight += cosL;
    }
    Destination[tid.xy] = float4(sum / max(weight, 1e-4), 1.0);
}
