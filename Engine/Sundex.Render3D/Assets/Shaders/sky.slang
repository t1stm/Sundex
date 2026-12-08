// Physically-based sky dome (from precomputed 256x128 Rayleigh+Mie+Ozone LUT), analytic sun disc,
// and temporally-reprojected volumetric cloud composite drawn at the reversed-Z far plane.
import sundex;
import r3d_atmosphere;

[[vk::binding(2, 0)]] Sampler2D SkyLut;
[[vk::binding(3, 0)]] Sampler2D CloudsTex;

struct SkyPush
{
    float4x4 ClipToWorldDirection;
    float4 SunDirEnabled; // xyz = SunDir (toward ground), w = 1 if physical atmosphere enabled else 0
    float4 SunColorInt;   // rgb = SunColor, w = SunIntensity
};
[[vk::push_constant]] ConstantBuffer<SkyPush> Push;

struct SkyVertex
{
    float4 Pos : SV_Position;
    float2 Uv : TEXCOORD0;
};

[shader("vertex")]
SkyVertex vertexMain(uint vid : SV_VertexID)
{
    float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
    SkyVertex o;
    o.Pos = float4(pts[vid], 0.0, 1.0); // depth 0 is the far plane in reversed Z
    o.Uv = SkyNdcToUv(pts[vid]);
    return o;
}

// A separable cubic B-spline removes the bilinear grid's slope breaks with four filtered taps.
float4 UpsampleClouds(float2 uv, float2 size)
{
    float2 p = uv * size - 0.5;
    float2 base = floor(p);
    float2 f = p - base;
    float2 g = 1.0 - f;
    float2 w0 = g * g * g / 6.0;
    float2 w1 = (4.0 + f * f * (3.0 * f - 6.0)) / 6.0;
    float2 w2 = (4.0 + g * g * (3.0 * g - 6.0)) / 6.0;
    float2 w3 = f * f * f / 6.0;
    float2 a = w0 + w1;
    float2 b = w2 + w3;
    float2 lo = (base - 0.5 + w1 / a) / size;
    float2 hi = (base + 1.5 + w3 / b) / size;
    float4 row0 = CloudsTex.SampleLevel(lo, 0.0) * a.x
                + CloudsTex.SampleLevel(float2(hi.x, lo.y), 0.0) * b.x;
    float4 row1 = CloudsTex.SampleLevel(float2(lo.x, hi.y), 0.0) * a.x
                + CloudsTex.SampleLevel(hi, 0.0) * b.x;
    return row0 * a.y + row1 * b.y;
}

[shader("fragment")]
float4 fragmentMain(SkyVertex i) : SV_Target0
{
    float3 dir = ReconstructSkyDirection(i.Uv, Push.ClipToWorldDirection);
    float3 toSun = -normalize(Push.SunDirEnabled.xyz);

    if (Push.SunDirEnabled.w < 0.5)
    {
        // Lightweight fallback gradient when Atmosphere.Enabled == false.
        float3 horizon = float3(0.58, 0.72, 0.88);
        float3 zenith  = float3(0.14, 0.30, 0.62);
        float3 ground  = float3(0.20, 0.19, 0.18);
        float3 sky = dir.y >= 0.0
            ? lerp(horizon, zenith, pow(saturate(dir.y), 0.6))
            : lerp(horizon, ground, saturate(-dir.y * 6.0));
        float sunDot = saturate(dot(dir, toSun));
        sky += float3(1.0, 0.85, 0.6) * (pow(sunDot, 1500.0) * 40.0 + pow(sunDot, 12.0) * 0.25);
        return float4(sky, 1.0);
    }

    // 1. Physical Rayleigh + Mie + Ozone sky dome from precomputed 256x128 LUT.
    float3 sky = SkyLut.SampleLevel(DirectionToSkyLutUv(dir), 0.0).rgb;

    // 2. Evaluate the original soft-edged solar disc and corona at full resolution.
    float sunDot = dot(dir, toSun);
    float sunVis = smoothstep(-0.02, 0.04, toSun.y) * smoothstep(-0.005, 0.015, dir.y);
    float disc = smoothstep(0.99975, 0.99992, sunDot);
    float corona = pow(saturate(sunDot), 320.0) * 1.4;
    float3 sunTint = lerp(float3(1.0, 0.55, 0.22), Push.SunColorInt.rgb, smoothstep(0.0, 0.35, toSun.y));
    sky += sunTint * ((disc * 32.0 + corona) * Push.SunColorInt.w * 0.35 * sunVis);

    // 3. Composite temporally-reprojected volumetric clouds (RGB = in-scattered light, A = transmittance).
    float2 cloudSize;
    CloudsTex.GetDimensions(cloudSize.x, cloudSize.y);
    float4 clouds = UpsampleClouds(i.Uv, cloudSize);
    float3 finalSky = sky * clouds.a + clouds.rgb;
    return float4(finalSky, 1.0);
}
