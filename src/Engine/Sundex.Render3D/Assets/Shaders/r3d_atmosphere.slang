// Physical Rayleigh + Mie + Ozone atmospheric scattering, shared analytical 2D cloud weather map
// (used identically by volumetric cloud raymarching and projected ground cloud shadows), and
// aerial perspective distance haze.
module r3d_atmosphere;

public static const float AtmoPi = 3.14159265359;
static const float PlanetRadiusKm = 6360.0;
static const float AtmoRadiusKm = 6460.0;
static const float RayleighScaleH = 8.0;
static const float MieScaleH = 1.2;

// Earth sea-level scattering/absorption coefficients (1/km, after Hillaire 2020 / Bruneton).
static const float3 BetaRayleigh = float3(5.802e-3, 13.558e-3, 33.100e-3);
static const float3 BetaMieScatter = float3(3.996e-3, 3.996e-3, 3.996e-3);
static const float3 BetaMieExtinct = float3(4.440e-3, 4.440e-3, 4.440e-3);
static const float3 BetaOzone = float3(0.650e-3, 1.881e-3, 0.085e-3);

public static const uint SkyLutWidth = 256u;
public static const uint SkyLutHeight = 128u;

public float2 SkyUvToNdc(float2 uv)
{
    return uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
}

public float2 SkyNdcToUv(float2 ndc)
{
    return ndc * float2(0.5, -0.5) + 0.5;
}

public float3 ReconstructSkyDirection(float2 uv, float4x4 clipToWorldDirection)
{
    // At reversed-Z depth zero, inverse projection yields a homogeneous direction at infinity.
    return normalize(mul(float4(SkyUvToNdc(uv), 0.0, 1.0), clipToWorldDirection).xyz);
}

public struct AtmosphereUniforms
{
    public float4x4 ClipToWorldDirection;
    public float4x4 PrevViewProj;
    public float4 CameraPosTime;     // xyz = camPos, w = time
    public float4 SunDirIntensity;   // xyz = direction light travels (toward ground), w = sunIntensity
    public float4 SunColorCoverage;  // rgb = sunColor, w = cloudCoverage
    public float4 CloudLayer;        // x = altitude, y = thickness, z = density
    public float4 CloudWindOffset;   // xy = accumulated wind offset XZ (m), z = 1 when clouds behind geometry are needed too, w = samples per view ray
    public float4 ScreenAndFrame;    // xy = cloudTexSize, z = frameIndex, w = resetFlag
    public float4 PrevCameraPos;
    public float4 WindDelta;        // xy = current minus previous wind offset XZ (m)
};

// Ray-sphere intersection from origin ro along unit rd against sphere centered at 0 with radius r.
public float2 RaySphereIntersect(float3 ro, float3 rd, float r)
{
    float b = dot(ro, rd);
    float c = dot(ro, ro) - r * r;
    float d = b * b - c;
    if (d < 0.0) return float2(-1.0, -1.0);
    float s = sqrt(d);
    return float2(-b - s, -b + s);
}

public float PhaseRayleigh(float cosTheta)
{
    return (3.0 / (16.0 * AtmoPi)) * (1.0 + cosTheta * cosTheta);
}

public float PhaseHG(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(1.0 + g2 - 2.0 * g * cosTheta, 1e-4);
    return (1.0 - g2) / (4.0 * AtmoPi * denom * sqrt(denom));
}

// Evaluates optical depth from point p (km from planet center) toward sunDir (unit vector toward sun).
float3 OpticalDepthToSun(float3 p, float3 toSun)
{
    float2 hit = RaySphereIntersect(p, toSun, AtmoRadiusKm);
    if (hit.y <= 0.0) return float3(100.0);
    float segLen = hit.y * 0.125; // 8 steps
    float3 odR = 0.0;
    float odM = 0.0;
    float odO = 0.0;
    for (int i = 0; i < 8; i++)
    {
        float3 sp = p + toSun * ((float(i) + 0.5) * segLen);
        float h = max(length(sp) - PlanetRadiusKm, 0.0);
        odR += exp(-h / RayleighScaleH) * segLen;
        odM += exp(-h / MieScaleH) * segLen;
        odO += max(0.0, 1.0 - abs(h - 25.0) / 15.0) * segLen;
    }
    return BetaRayleigh * odR + BetaMieExtinct * odM + BetaOzone * odO;
}

// The sky's light when neither the sun nor the moon lights it: airglow and starlight.
public static const float3 NightSkyFloor = float3(0.012, 0.018, 0.036);

// Sea-level optical depth straight up: each extinction coefficient times its scale height, and the 15 km
// integral of ozone's tent profile.
static const float3 ZenithOpticalDepth = BetaRayleigh * RayleighScaleH + BetaMieExtinct * MieScaleH + BetaOzone * 15.0;

// The share of light per channel that reaches the ground from direction dir, with Kasten and Young's air mass.
// Directions below the horizon take the horizon's value. Matches CelestialSky.Transmittance.
public float3 GroundTransmittance(float3 dir)
{
    float sinAltitude = saturate(dir.y);
    float altitudeDeg = asin(sinAltitude) * (180.0 / AtmoPi);
    float airMass = 1.0 / (sinAltitude + 0.50572 * pow(altitudeDeg + 6.07995, -1.6364));
    return exp(-ZenithOpticalDepth * airMass);
}

// How much a light lights the sky's multiple scattering and holds back the night floor, by its height.
public float SunVisibility(float toLightY)
{
    return smoothstep(-0.08, 0.06, toLightY);
}

// The view ray the sky integrates: below-horizon rays graze the horizon instead.
public float3 SkyViewRay(float3 viewDir)
{
    return normalize(float3(viewDir.x, max(viewDir.y, 0.002), viewDir.z));
}

// Integrates physically-based single scattering plus a multiple-scattering approximation of one light along a
// view ray from SkyViewRay. toLight is the unit vector pointing TOWARD the light.
public float3 SkyInScatter(float3 skyRd, float3 toLight, float3 lightRadiance, float mieG)
{
    float3 ro = float3(0.0, PlanetRadiusKm + 0.05, 0.0);
    float2 atmoHit = RaySphereIntersect(ro, skyRd, AtmoRadiusKm);
    float maxT = min(atmoHit.y, 260.0);
    const int Steps = 16;

    float cosTheta = dot(skyRd, toLight);
    float pR = PhaseRayleigh(cosTheta);
    float pM = PhaseHG(cosTheta, mieG);

    float3 transView = float3(1.0, 1.0, 1.0);
    float3 scatter = float3(0.0, 0.0, 0.0);
    // Approximate isotropic multiple scattering boost (Hillaire 2020 style) so zenith & twilight stay lush.
    float3 multiScatterTint = float3(0.16, 0.24, 0.42);
    float lightVis = SunVisibility(toLight.y);

    for (int i = 0; i < Steps; i++)
    {
        // Exponential step concentration near the horizon where density is highest.
        float t0 = float(i) / float(Steps);
        float t1 = float(i + 1) / float(Steps);
        float d0 = t0 * t0 * maxT;
        float d1 = t1 * t1 * maxT;
        float seg = d1 - d0;
        float3 sp = ro + skyRd * (0.5 * (d0 + d1));
        float h = max(length(sp) - PlanetRadiusKm, 0.0);

        float dR = exp(-h / RayleighScaleH);
        float dM = exp(-h / MieScaleH);
        float dO = max(0.0, 1.0 - abs(h - 25.0) / 15.0);

        float3 sigmaT = BetaRayleigh * dR + BetaMieExtinct * dM + BetaOzone * dO;
        float3 stepTrans = exp(-sigmaT * seg);

        // Earth shadow test for a low light.
        float2 planetHit = RaySphereIntersect(sp, toLight, PlanetRadiusKm - 0.5);
        float inLight = (planetHit.x > 0.0) ? 0.0 : 1.0;

        float3 lightTrans = exp(-OpticalDepthToSun(sp, toLight)) * inLight;
        float3 inScatter = (BetaRayleigh * (dR * pR) + BetaMieScatter * (dM * pM)) * lightTrans
                         + (BetaRayleigh * dR + BetaMieScatter * dM * 0.4) * (multiScatterTint * 0.08 * lightVis);

        // Analytic integration across the step segment.
        float3 integ = (inScatter - inScatter * stepTrans) / max(sigmaT, 1e-6);
        scatter += transView * integ;
        transView *= stepTrans;
    }

    return scatter * (lightRadiance * 5.2);
}

// Blends below-horizon rays smoothly into warm ground bounce.
public float3 BlendSkyIntoGround(float3 sky, float3 viewDir)
{
    float belowMask = saturate(-viewDir.y * 8.0);
    float3 groundCol = lerp(float3(0.08, 0.08, 0.075), sky * 0.35, 0.45);
    return lerp(sky, groundCol, belowMask);
}

// The moon's apparent radius: four times the true 0.26 deg, so its phase reads at game fields of view.
public static const float MoonSinRadius = 0.0174524; // sin(1 deg)

// What the sky pass and the stars read: the camera, the sun's disc, and the night sky.
public struct SkyUniforms
{
    public float4x4 ClipToWorldDirection;
    public float4 SunDirEnabled;     // xyz = way sunlight travels, w = 1 when the physical atmosphere is on
    public float4 SunColorInt;       // rgb = sun disc colour, w = its intensity
    public float4 MoonDirCelestial;  // xyz = way moonlight travels, w = 1 when the night sky is on
    public float4 MoonRadiance;      // rgb = lit moon disc radiance over mean albedo, w = earthshine radiance
    public float4 StarRow0;          // xyz = world direction of the J2000 equatorial x axis, w = night sky brightness
    public float4 StarRow1;          // xyz = equatorial y axis, w = luminance of the dark night sky
    public float4 StarRow2;          // xyz = north celestial pole, w = time in seconds
    public float4 Screen;            // xy = render size in pixels, z = radians per pixel, w = the fog volume's bindless index plus one, or 0
};

// A world direction in J2000 equatorial coordinates; the rotation's rows are orthonormal.
public float3 WorldToEquatorial(float3 dir, SkyUniforms sky)
{
    return float3(dot(dir, sky.StarRow0.xyz), dot(dir, sky.StarRow1.xyz), dot(dir, sky.StarRow2.xyz));
}

// ---- Shared analytical 2D cloud weather/coverage field ----
// Used identically by volumetric cloud raymarching (clouds.slang) and projected ground cloud shadows (r3d_lighting.slang).

float weatherHash(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float weatherNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = weatherHash(i);
    float b = weatherHash(i + float2(1.0, 0.0));
    float c = weatherHash(i + float2(0.0, 1.0));
    float d = weatherHash(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// Fast 2-octave macro FBM for cloud weather (called in both cloud raymarch and per-pixel cloud shadows).
float weatherFbm2(float2 p)
{
    const float2x2 rot = float2x2(0.80, -0.60, 0.60, 0.80);
    float n0 = weatherNoise(p);
    float n1 = weatherNoise(mul(p, rot) * 2.07 + float2(13.7, -9.2));
    return n0 * 0.64 + n1 * 0.36;
}

// Returns macro cloud coverage [0..1] (x) and cloud type / height [0..1] (y) at worldXZ (metres).
public float2 EvaluateCloudWeather(float2 worldXZ, float2 windOffsetXZ, float globalCoverage)
{
    if (globalCoverage <= 0.01) return float2(0.0, 0.0);
    // ~2.8 km macro cumulus field scale with lightweight single-octave domain warp.
    float2 p = (worldXZ - windOffsetXZ) * 0.00032;
    float w0 = weatherNoise(p * 0.65 + float2(4.1, 1.7)) - 0.5;
    float w1 = weatherNoise(p * 0.65 + float2(-2.9, 6.3)) - 0.5;
    float macro = weatherFbm2(p + float2(w0, w1) * 0.52);

    // Remap by globalCoverage so 0 = clear, 0.56 = distinct puffy cumulus banks, 0.85 = heavy overcast.
    float thresh = lerp(0.94, 0.14, saturate(globalCoverage));
    float cov = smoothstep(thresh, min(thresh + 0.30, 0.99), macro);
    float cloudType = saturate(w0 + 0.65);
    return float2(cov, cloudType);
}

// Projects a world-space surface point along the sun ray to the cloud base and returns sun transmittance [0..1].
public float EvaluateCloudShadow(
    float3 worldPos,
    float3 toSun,
    float2 windOffsetXZ,
    float cloudCoverage,
    float cloudShadowStrength,
    float cloudAltitude,
    float contrast = 0.0)
{
    if (cloudCoverage <= 0.01 || cloudShadowStrength <= 0.001 || toSun.y <= 0.04)
        return 1.0;

    float tCloud = max(cloudAltitude - worldPos.y, 200.0) / max(toSun.y, 0.18);
    float2 cloudXZ = worldPos.xz + toSun.xz * tCloud;
    float2 weather = EvaluateCloudWeather(cloudXZ, windOffsetXZ, cloudCoverage);
    // Soft broad cloud shadow (smoothly dims sunlight beneath thick cumulus cores).
    float shadowMask = smoothstep(0.18, 0.72, weather.x);
    if (contrast > 0.0)
        shadowMask = lerp(shadowMask, smoothstep(0.12, 0.56, weather.x), contrast);
    return 1.0 - shadowMask * cloudShadowStrength;
}

// How much haze lies along a ray between two distances from the camera, in optical depth.
public float HazeOpticalDepth(float cameraY, float rayY, float from, float to, float4 atmoFog)
{
    return ValleyHazeOpticalDepth(cameraY + rayY * from, cameraY + rayY * to, to - from, atmoFog);
}

// The same for the valley haze, between two altitudes that are dist apart.
public float ValleyHazeOpticalDepth(float y0, float y1, float dist, float4 valleyHaze)
{
    // Integrate a constant-density segment below the base, and an exponential segment above it.
    float low = min(y0, y1) - valleyHaze.z;
    float high = max(y0, y1) - valleyHaze.z;
    float below = saturate(-low / max(high - low, 1e-4));
    float lowAbove = max(low, 0.0);
    float layerSpan = max(high - lowAbove, 0.0) * max(valleyHaze.y, 0.0);
    float averageAbove = (layerSpan < 1e-3 ? 1.0 - 0.5 * layerSpan : (1.0 - exp(-layerSpan)) / layerSpan)
                       * exp(-lowAbove * max(valleyHaze.y, 0.0));
    return valleyHaze.x * dist * lerp(averageAbove, 1.0, below);
}

// Direction-matched in-scatter color: blends horizon -> zenith with warm Mie forward-scatter near the sun, which
// sunVisibility scales.
public float3 HazeColor(float3 rayDir, float3 toSun, float3 sunColor, float3 horizonColor, float3 zenithColor,
    float mieStrength, float sunVisibility)
{
    float sunGlow = pow(saturate(dot(rayDir, toSun)), 8.0) * mieStrength * smoothstep(-0.05, 0.15, toSun.y);
    float3 baseInScatter = lerp(horizonColor, zenithColor, saturate(max(rayDir.y, 0.0) * 1.4));
    return baseInScatter + sunColor * (sunGlow * 0.42 * sunVisibility);
}

public float3 ValleyHazeColor(float3 horizonColor, float3 zenithColor, float4 valleyHaze)
{
    return lerp(horizonColor, zenithColor, saturate(valleyHaze.w));
}

// Evaluates physically-inspired aerial perspective (exponential height haze + Mie forward sun glow).
public float3 ApplyAerialPerspective(
    float3 color,
    float3 worldPos,
    float3 camPos,
    float3 toSun,
    float3 sunColor,
    float3 horizonColor,
    float3 zenithColor,
    float4 atmoFog, // x = density, y = heightFalloff, z = baseHeight, w = mieStrength
    float4 valleyHaze = float4(0.0))
{
    float density = atmoFog.x;
    if (density <= 1e-6 && valleyHaze.x <= 0.0) return color;

    float3 toPoint = worldPos - camPos;
    float dist = length(toPoint);
    if (dist <= 45.0) return color; // where nearMask starts
    float3 rayDir = toPoint / dist;

    float opticalDepth = HazeOpticalDepth(camPos.y, rayDir.y, 0.0, dist, atmoFog);

    // Keep mid-distance hills crisp and rich while veiling far ridges (> 200 m) into atmospheric perspective.
    float nearMask = smoothstep(45.0, 150.0, dist);
    float fogFactor = density > 1e-6 ? saturate((1.0 - exp(-opticalDepth)) * nearMask) : 0.0;

    float3 fogColor = HazeColor(rayDir, toSun, sunColor, horizonColor, zenithColor, atmoFog.w, 1.0);

    color = lerp(color, fogColor, fogFactor);
    if (valleyHaze.x > 0.0)
    {
        float depth = ValleyHazeOpticalDepth(camPos.y, worldPos.y, dist, valleyHaze);
        float blend = (1.0 - exp(-depth)) * smoothstep(85.0, 260.0, dist);
        color = lerp(color, ValleyHazeColor(horizonColor, zenithColor, valleyHaze), blend);
    }
    return color;
}

// Sky LUT parameterization (non-linear elevation encoding gives crisp horizon detail, after Hillaire 2020).
public float2 DirectionToSkyLutUv(float3 dir)
{
    float azimuth = atan2(dir.z, dir.x); // [-pi, pi]
    float u = azimuth / (2.0 * AtmoPi) + 0.5;
    float elev = asin(clamp(dir.y, -1.0, 1.0)); // [-pi/2, pi/2]
    float s = elev >= 0.0 ? 1.0 : -1.0;
    float v = 0.5 + 0.5 * s * sqrt(abs(elev) / (0.5 * AtmoPi));
    // Repeat across azimuth, but keep the polar samples on their own edge rows.
    const float halfRow = 0.5 / float(SkyLutHeight);
    return float2(u, clamp(v, halfRow, 1.0 - halfRow));
}

public float3 SkyLutUvToDirection(float2 uv)
{
    float azimuth = (uv.x - 0.5) * (2.0 * AtmoPi);
    float adjV = uv.y * 2.0 - 1.0;
    float elev = sign(adjV) * (adjV * adjV) * (0.5 * AtmoPi);
    float ce = cos(elev);
    return float3(ce * cos(azimuth), sin(elev), ce * sin(azimuth));
}
