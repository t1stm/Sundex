// Computes the 256x128 physical Rayleigh + Mie + Ozone sky-view LUT (Hillaire 2020 parameterization).
import r3d_atmosphere;

[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereUniforms> Atmo;
[[vk::binding(2, 0)]] RWTexture2D<float4> OutSkyLut;

static const uint LutWidth = 256u;
static const uint LutHeight = 128u;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= LutWidth || tid.y >= LutHeight) return;

    float2 uv = (float2(tid.xy) + 0.5) / float2(float(LutWidth), float(LutHeight));
    float3 dir = SkyLutUvToDirection(uv);
    float3 toSun = -normalize(Atmo.SunDirIntensity.xyz);
    float3 sunCol = Atmo.SunColorCoverage.rgb;
    float sunInt = Atmo.SunDirIntensity.w;
    float mieG = Atmo.CloudWindOffset.z;
    float skyInt = Atmo.CloudWindOffset.w;

    float3 sky = EvaluatePhysicalSky(dir, toSun, sunCol, sunInt, mieG) * skyInt;
    OutSkyLut[tid.xy] = float4(min(sky, 64.0), 1.0);
}
