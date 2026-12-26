// Physically-based sky dome (from precomputed 256x128 Rayleigh+Mie+Ozone LUT), analytic sun disc, the moon
// and the Milky Way, and temporally-reprojected volumetric cloud composite drawn at the reversed-Z far plane.
import sundex;
import r3d_atmosphere;
import r3d_fog_volume;

[[vk::binding(1, 0)]] ConstantBuffer<SkyUniforms> Push;
[[vk::binding(2, 0)]] Sampler2D SkyLut;
[[vk::binding(3, 0)]] Sampler2D CloudsTex;
[[vk::binding(4, 0)]] Sampler2D MoonAlbedo;  // LROC colour, plate carree centred on 0 deg longitude
[[vk::binding(5, 0)]] Sampler2D MilkyWay;    // J2000 plate carree centred on 0h, right ascension to the left

static const float MilkyWayTexelRadians = AtmoPi / 1024.0;
static const float MilkyWayScale = 0.05;
static const float3 EarthshineTint = float3(0.82, 0.9, 1.0);
static const float3 LumaWeights = float3(0.2126, 0.7152, 0.0722);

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

// The moon's disc, shaded by the true sun, over the Milky Way. background is the sky's own light here.
float3 NightSky(float3 dir, float3 toSun, float3 background)
{
    float horizon = smoothstep(-0.005, 0.015, dir.y);
    float3 toMoon = -normalize(Push.MoonDirCelestial.xyz);
    float cosMoon = dot(dir, toMoon);
    float3 offset = dir - toMoon * cosMoon;
    float rho = length(offset) / MoonSinRadius;
    // Derivatives before any branch.
    float edge = max(fwidth(rho), 1e-3);
    float cover = cosMoon > 0.0 ? saturate((1.0 - rho) / edge + 0.5) : 0.0;
    float3 light = 0.0;

    if (cover > 0.0)
    {
        // The sphere's normal on the side facing us; libration is left out.
        offset *= min(rho, 1.0) / max(rho, 1e-6);
        float mu = sqrt(saturate(1.0 - min(rho * rho, 1.0)));
        float3 normal = offset / MoonSinRadius - toMoon * mu;
        float3 pole = Push.StarRow2.xyz;
        float3 north = normalize(pole - toMoon * dot(pole, toMoon));
        float3 east = cross(toMoon, north);
        float lon = atan2(dot(normal, east), dot(normal, -toMoon));
        float lat = asin(clamp(dot(normal, north), -1.0, 1.0));
        // The visible half of the map, 256 texels across, spans the disc's pixels.
        float lod = max(log2(256.0 * Push.Screen.z / (2.0 * MoonSinRadius)), 0.0);
        float3 albedo = MoonAlbedo.SampleLevel(float2(0.5 + lon / (2.0 * AtmoPi), 0.5 - lat / AtmoPi), lod).rgb;

        // Lommel-Seeliger gives the phase and terminator; 1 over a full moon. The phase's light spreads over the
        // lit fraction, and earthshine lights the rest.
        float mu0 = dot(normal, toSun);
        float lit = mu0 > 0.0 ? 2.0 * mu0 / (mu0 + mu) : 0.0;
        float litFraction = 0.5 - 0.5 * dot(toSun, toMoon);
        light = albedo * (Push.MoonRadiance.rgb * (lit / max(litFraction, 0.03))
                          + EarthshineTint * (Push.MoonRadiance.w * (1.0 - litFraction)));
        light *= cover;
    }

    // The Milky Way fades as the sky's own light rises, the same contrast that hides faint stars.
    float darkness = 1.0 - smoothstep(1.15, 2.0, dot(background, LumaWeights) / Push.StarRow1.w);
    float brightness = Push.StarRow0.w * darkness * (1.0 - cover);
    if (brightness > 0.0)
    {
        float3 eq = WorldToEquatorial(dir, Push);
        float2 uv = float2(0.5 - atan2(eq.y, eq.x) / (2.0 * AtmoPi), 0.5 - asin(clamp(eq.z, -1.0, 1.0)) / AtmoPi);
        // An explicit level: implicit derivatives break at the right ascension seam.
        float lod = max(log2(Push.Screen.z / MilkyWayTexelRadians), 0.0);
        light += MilkyWay.SampleLevel(uv, lod).rgb * (MilkyWayScale * brightness) * GroundTransmittance(dir);
    }
    return light * horizon;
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
    bool celestial = Push.MoonDirCelestial.w > 0.5;
    // The celestial sun's colour already went through the air.
    float3 sunTint = celestial ? Push.SunColorInt.rgb
                           : lerp(float3(1.0, 0.55, 0.22), Push.SunColorInt.rgb, smoothstep(0.0, 0.35, toSun.y));
    float3 background = sky;
    sky += sunTint * ((disc * 32.0 + corona) * Push.SunColorInt.w * 0.35 * sunVis);
    if (celestial) sky += NightSky(dir, toSun, background);

    // 3. Composite temporally-reprojected volumetric clouds (RGB = in-scattered light, A = transmittance).
    float2 cloudSize;
    CloudsTex.GetDimensions(cloudSize.x, cloudSize.y);
    float4 clouds = UpsampleClouds(i.Uv, cloudSize);
    float3 finalSky = sky * clouds.a + clouds.rgb;
    // The volume's lamps and shadows show against the sky too.
    float4 fog = LoadFog(uint(Push.Screen.w), i.Uv, FogReach);
    return float4(finalSky * fog.a + fog.rgb, 1.0);
}
