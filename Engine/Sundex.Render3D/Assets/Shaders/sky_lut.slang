// Computes the 256x128 physical Rayleigh + Mie + Ozone sky-view LUT (Hillaire 2020 parameterization).
import r3d_atmosphere;

struct LutUniforms
{
    float4 SunDirIntensity;
    float4 SunColorMie;
    float4 SkyIntensity;
};

[[vk::binding(1, 0)]] ConstantBuffer<LutUniforms> Atmo;
[[vk::binding(2, 0)]] RWTexture2D<float4> OutSkyLut;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= SkyLutWidth || tid.y >= SkyLutHeight) return;

    float2 uv = (float2(tid.xy) + 0.5) / float2(float(SkyLutWidth), float(SkyLutHeight));
    float3 dir = SkyLutUvToDirection(uv);
    float3 toSun = -normalize(Atmo.SunDirIntensity.xyz);
    float3 sunCol = Atmo.SunColorMie.rgb;
    float sunInt = Atmo.SunDirIntensity.w;
    float mieG = Atmo.SunColorMie.w;
    float skyInt = Atmo.SkyIntensity.x;

    float3 sky = EvaluatePhysicalSky(dir, toSun, sunCol, sunInt, mieG) * skyInt;
    OutSkyLut[tid.xy] = float4(min(sky, 64.0), 1.0);
}
