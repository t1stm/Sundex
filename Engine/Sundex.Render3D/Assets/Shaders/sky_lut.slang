// Computes the 256x128 physical Rayleigh + Mie + Ozone sky-view LUT (Hillaire 2020 parameterization),
// lit by the sun and, at night, the moon.
import r3d_atmosphere;

struct LutUniforms
{
    float4 SunDirIntensity;  // xyz = way sunlight travels, w = intensity
    float4 SunColorMie;      // rgb = sun colour, w = Mie anisotropy
    float4 SkyIntensity;
    float4 MoonDirIntensity; // xyz = way moonlight travels, w = intensity; 0 without a moon
    float4 MoonColor;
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
    float3 skyRd = SkyViewRay(dir);
    float3 toSun = -normalize(Atmo.SunDirIntensity.xyz);
    float mieG = Atmo.SunColorMie.w;

    float3 sky = SkyInScatter(skyRd, toSun, Atmo.SunColorMie.rgb * Atmo.SunDirIntensity.w, mieG)
               + NightSkyFloor * (1.0 - SunVisibility(toSun.y));
    if (Atmo.MoonDirIntensity.w > 0.0)
        sky += SkyInScatter(skyRd, -normalize(Atmo.MoonDirIntensity.xyz), Atmo.MoonColor.rgb * Atmo.MoonDirIntensity.w, mieG);
    sky = BlendSkyIntoGround(sky, dir) * Atmo.SkyIntensity.x;
    OutSkyLut[tid.xy] = float4(min(sky, 64.0), 1.0);
}
