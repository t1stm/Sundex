// The Yale Bright Star Catalogue and the planets as soft points at the far plane, added over the sky and its
// clouds. Each star fades out when the sky behind it is too bright for its magnitude.
import sundex;
import r3d_atmosphere;

struct Star
{
    float4 EquatorialMagnitude; // xyz = J2000 equatorial direction, w = visual magnitude
    float4 ColorSeed;           // rgb = linear colour of unit luminance, w = random in [0, 1)
};

[[vk::binding(1, 0)]] ConstantBuffer<SkyUniforms> Sky;
[[vk::binding(2, 0)]] Sampler2D SkyLut;
[[vk::binding(3, 0)]] Sampler2D CloudsTex;
[[vk::binding(6, 0)]] StructuredBuffer<Star> Stars;

static const float PointRadiusPixels = 1.6;
static const float MagnitudeZeroRadiance = 2.5;  // peak of a magnitude 0 star
static const float DarkSkyLimit = 6.5;           // faintest magnitude against the dark night sky
static const float LimitPerDecade = 4.5;         // magnitudes lost per tenfold brighter sky

struct StarVertex
{
    float4 Pos : SV_Position;
    float2 Corner : TEXCOORD0;
    nointerpolation float3 Radiance : TEXCOORD1;
};

[shader("vertex")]
StarVertex vertexMain(uint vid : SV_VertexID)
{
    static const float2 corners[6] = { float2(-1, -1), float2(1, -1), float2(1, 1), float2(-1, -1), float2(1, 1), float2(-1, 1) };
    Star star = Stars[vid / 6u];
    float2 corner = corners[vid % 6u];
    float3 eq = star.EquatorialMagnitude.xyz;
    float3 dir = eq.x * Sky.StarRow0.xyz + eq.y * Sky.StarRow1.xyz + eq.z * Sky.StarRow2.xyz;

    StarVertex o;
    o.Corner = corner;
    o.Radiance = 0.0;
    float4 clip = mul(float4(dir, 0.0), View.ViewProjection);
    if (dir.y < -0.01 || clip.w <= 0.0)
    {
        o.Pos = float4(0.0, 0.0, -1.0, 1.0); // behind the camera or under the ground: clipped
        return o;
    }

    // The sky behind the star sets the faintest magnitude seen; the LUT is cheaper than the full sky here.
    float background = dot(SkyLut.SampleLevel(DirectionToSkyLutUv(dir), 0.0).rgb, float3(0.2126, 0.7152, 0.0722));
    float limit = DarkSkyLimit - LimitPerDecade * log10(max(background / Sky.StarRow1.w, 1.0));
    float magnitude = star.EquatorialMagnitude.w;
    float visible = saturate(limit - magnitude);
    // The moon's disc, dark side too, hides what is behind it.
    if (dot(dir, -normalize(Sky.MoonDirCelestial.xyz)) > sqrt(1.0 - MoonSinRadius * MoonSinRadius)) visible = 0.0;

    // Scintillation: stronger through more air, so near the horizon.
    float twinkle = 1.0 + (0.35 - 0.3 * saturate(dir.y * 3.0))
                        * sin(Sky.StarRow2.w * (11.0 + 7.0 * star.ColorSeed.w) + star.ColorSeed.w * 60.0);
    float2 ndc = clip.xy / clip.w;
    float clouds = CloudsTex.SampleLevel(SkyNdcToUv(ndc), 0.0).a;
    o.Radiance = star.ColorSeed.rgb * (MagnitudeZeroRadiance * pow(10.0, -0.4 * magnitude) * visible * twinkle * clouds
                                       * Sky.StarRow0.w) * GroundTransmittance(dir);

    clip.xy += corner * (PointRadiusPixels * 2.0 / Sky.Screen.xy) * clip.w;
    clip.z = 0.0; // the reversed-Z far plane, where the sky is
    o.Pos = clip;
    return o;
}

[shader("fragment")]
float4 fragmentMain(StarVertex i) : SV_Target0
{
    float falloff = exp(-4.0 * dot(i.Corner, i.Corner));
    return float4(i.Radiance * falloff, 1.0);
}
