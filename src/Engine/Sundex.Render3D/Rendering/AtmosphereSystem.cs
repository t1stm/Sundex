using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>
///     Manages the physical Rayleigh+Mie+Ozone sky-view LUT (256×128 RGBA16F), a startup-synthesized
///     64³ tiling Perlin-Worley 3D noise volume (1 MiB), and half-resolution ping-ponged temporally-reprojected
///     volumetric cloud buffers.
/// </summary>
internal sealed class AtmosphereSystem : IDisposable
{
    private const int SkyLutWidth = 256;
    private const int SkyLutHeight = 128;
    private const int Noise3DSize = 64;
    private const float SkyLutEpsilon = 1e-5f;

    [StructLayout(LayoutKind.Sequential)]
    private struct AtmosphereUniforms
    {
        public Matrix4 ClipToWorldDirection;
        public Matrix4 PrevViewProj;
        public Vector4 CameraPosTime;
        public Vector4 SunDirIntensity;
        public Vector4 SunColorCoverage;
        public Vector4 CloudLayer;
        public Vector4 CloudWindOffset;
        public Vector4 ScreenAndFrame;
        public Vector4 PrevCameraPos;
        public Vector4 WindDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LutUniforms
    {
        public Vector4 SunDirIntensity;
        public Vector4 SunColorMie;
        public Vector4 SkyIntensity;
        public Vector4 MoonDirIntensity;
        public Vector4 MoonColor;
    }

    /// <summary>Where the celestial sun stops lighting the clouds: 3.4° under the horizon.</summary>
    private const float CloudSunsetY = -0.06f;

    private readonly ComputePipeline _skyLutPipeline;
    private readonly ComputePipeline _cloudsPipeline;
    private readonly ComputePipeline _cloudsQuarterPipeline;
    private readonly GPUTexture _skyLut;
    private readonly GPUTexture _cloudNoise3D;
    private readonly GPUTexture?[] _clouds = new GPUTexture?[2];

    private readonly GPUTexture?[] _cloudDistances = new GPUTexture?[2];

    private Matrix4 _lastCloudViewProj;
    private AtmosphereUniforms _lastCloudUniforms;
    private Vector2 _windOffset;
    private int _pingPong;
    private bool _cloudsInitialized;
    private bool _lastCloudQuarterRate;
    private bool _skyLutValid;
    private LutUniforms _lastLut;

    public AtmosphereSystem(Render3DShaders shaders)
    {
        _skyLutPipeline = new ComputePipeline(shaders.SkyLut);
        _cloudsPipeline = new ComputePipeline(shaders.Clouds);
        _cloudsQuarterPipeline = new ComputePipeline(shaders.Clouds, default(ShaderConstants).With("QuarterRate", true));

        _skyLut = new GPUTexture
        {
            Width = SkyLutWidth,
            Height = SkyLutHeight,
            Format = TextureFormat.Rgba16Float,
            Usage = TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        _cloudNoise3D = CreateCloudNoise3D();
    }

    /// <summary>Precomputed physical sky dome LUT (256×128 RGBA16F).</summary>
    public GPUTexture SkyLut => _skyLut;

    /// <summary>Current frame's half-resolution volumetric cloud buffer (RGB = radiance, A = transmittance).</summary>
    public GPUTexture CurrentClouds => _clouds[_pingPong]!;

    /// <summary>The buffer that this frame's <see cref="DispatchClouds" /> writes, for use before it runs.</summary>
    public GPUTexture NextClouds => _clouds[1 - _pingPong]!;

    /// <summary>Accumulated world-space cloud wind offset (metres) shared with projected cloud shadows.</summary>
    public Vector2 WindOffset => _windOffset;

    /// <summary>Ensures half-res ping-pong cloud buffers match the viewport and advances wind drift.</summary>
    public void BeginFrame(int width, int height, float dt, AtmosphereSettings settings)
    {
        _windOffset += settings.CloudWindVelocity * Math.Clamp(dt, 0f, 0.1f);
        if (!settings.Enabled) _cloudsInitialized = false;

        var cw = Math.Max(1, (width + 1) / 2);
        var ch = Math.Max(1, (height + 1) / 2);
        if (_clouds[0] is not null && _clouds[0]!.Width == cw && _clouds[0]!.Height == ch) return;

        for (var i = 0; i < 2; i++)
        {
            _clouds[i]?.Dispose();
            _cloudDistances[i]?.Dispose();
            _clouds[i] = new GPUTexture
            {
                Width = cw,
                Height = ch,
                Format = TextureFormat.Rgba16Float,
                Usage = TextureUsage.Storage | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            _cloudDistances[i] = new GPUTexture
            {
                Width = cw,
                Height = ch,
                Format = TextureFormat.R16Float,
                Usage = TextureUsage.Storage | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
        }
        _cloudsInitialized = false;
    }

    /// <summary>Forgets the last frame's clouds, as a camera cut needs.</summary>
    public void ResetClouds() => _cloudsInitialized = false;

    /// <summary>Marks the cached sky LUT stale so it is rebaked on the next frame.</summary>
    public void InvalidateSkyLut() => _skyLutValid = false;

    /// <summary>Returns whether any input to <c>sky_lut.slang</c> changed beyond epsilon or the LUT has not been baked yet.</summary>
    public bool IsSkyLutDirty(AtmosphereSettings settings, LightTable lights)
    {
        if (!_skyLutValid) return true;
        var u = LutInputs(settings, lights);
        return !Close(u.SunDirIntensity, _lastLut.SunDirIntensity) || !Close(u.SunColorMie, _lastLut.SunColorMie)
            || !Close(u.SkyIntensity, _lastLut.SkyIntensity) || !Close(u.MoonDirIntensity, _lastLut.MoonDirIntensity)
            || !Close(u.MoonColor, _lastLut.MoonColor);

        static bool Close(Vector4 a, Vector4 b) =>
            MathF.Abs(a.X - b.X) <= SkyLutEpsilon && MathF.Abs(a.Y - b.Y) <= SkyLutEpsilon
            && MathF.Abs(a.Z - b.Z) <= SkyLutEpsilon && MathF.Abs(a.W - b.W) <= SkyLutEpsilon;
    }

    /// <summary>Dispatches the 256×128 physical sky-view LUT compute pass.</summary>
    public void DispatchSkyLut(ICommandList cmd, AtmosphereSettings settings, LightTable lights)
    {
        var u = LutInputs(settings, lights);
        cmd.SetComputePipeline(_skyLutPipeline);
        cmd.PushUniforms(1, in u);
        cmd.SetStorageTexture(2, _skyLut);
        cmd.Dispatch((SkyLutWidth + 7) / 8, (SkyLutHeight + 7) / 8);
        _lastLut = u;
        _skyLutValid = true;
    }

    // The celestial sky lights the LUT with the true sun and the moon; without it the scene's sun light does.
    private static LutUniforms LutInputs(AtmosphereSettings settings, LightTable lights)
    {
        var u = new LutUniforms { SkyIntensity = new Vector4(settings.SkyIntensity, 0f, 0f, 0f) };
        if (settings.Celestial is { } sky)
        {
            u.SunDirIntensity = new Vector4(NormalizedSunDirection(sky.SunDirection), 1f);
            u.SunColorMie = new Vector4(sky.SunRadiance, settings.MieAnisotropy);
            u.MoonDirIntensity = new Vector4(NormalizedSunDirection(sky.MoonDirection), 1f);
            u.MoonColor = new Vector4(sky.MoonRadiance, 0f);
        }
        else
        {
            u.SunDirIntensity = new Vector4(NormalizedSunDirection(lights.SunDirection), lights.SunIntensity);
            u.SunColorMie = new Vector4(lights.SunColor, settings.MieAnisotropy);
        }
        return u;
    }

    /// <summary>
    ///     Dispatches the half-resolution volumetric cloud raymarch + temporal reprojection pass. Without
    ///     <paramref name="behindGeometry" /> only the parts where <paramref name="depth" /> shows the sky get clouds.
    /// </summary>
    public void DispatchClouds(ICommandList cmd, AtmosphereSettings settings, in Matrix4 clipToWorldDirection,
        in Matrix4 viewProj, Vector3 camPos, LightTable lights, float time, int frameIndex, GPUTexture depth,
        bool behindGeometry)
    {
        var prevIdx = _pingPong;
        var currIdx = 1 - _pingPong;
        var dst = _clouds[currIdx]!;
        var cloudLayer = new Vector4(settings.CloudAltitude, settings.CloudThickness, settings.CloudDensity, 0f);
        var sunDirIntensity = new Vector4(NormalizedSunDirection(lights.SunDirection), lights.SunIntensity);
        var sunColorCoverage = new Vector4(lights.SunColor, settings.CloudCoverage);
        // The sun lights the clouds through the air until it is well below the horizon, past the key light's fade.
        if (settings.Celestial is { } sky && -NormalizedSunDirection(sky.SunDirection).Y > CloudSunsetY)
        {
            var sunDir = NormalizedSunDirection(sky.SunDirection);
            sunDirIntensity = new Vector4(sunDir, 1f);
            sunColorCoverage = new Vector4(sky.SunRadiance * CelestialSky.Transmittance(-sunDir), settings.CloudCoverage);
        }
        // A change of light converges through the history's neighbourhood clamp, so only new clouds or another rate
        // reset.
        var quarterRate = settings.CloudQuarterRate;
        var reset = !_cloudsInitialized || quarterRate != _lastCloudQuarterRate || cloudLayer != _lastCloudUniforms.CloudLayer
                                        || settings.CloudCoverage != _lastCloudUniforms.SunColorCoverage.W;
        var u = new AtmosphereUniforms
        {
            ClipToWorldDirection = clipToWorldDirection,
            PrevViewProj = _lastCloudViewProj,
            CameraPosTime = new Vector4(camPos, time),
            SunDirIntensity = sunDirIntensity,
            SunColorCoverage = sunColorCoverage,
            CloudLayer = cloudLayer,
            CloudWindOffset = new Vector4(_windOffset.X, _windOffset.Y, behindGeometry ? 1f : 0f, settings.CloudSteps),
            ScreenAndFrame = new Vector4(dst.Width, dst.Height, frameIndex, reset ? 1f : 0f),
            PrevCameraPos = _lastCloudUniforms.CameraPosTime,
            WindDelta = new Vector4(_windOffset.X - _lastCloudUniforms.CloudWindOffset.X,
                _windOffset.Y - _lastCloudUniforms.CloudWindOffset.Y, 0f, 0f)
        };

        cmd.SetComputePipeline(quarterRate ? _cloudsQuarterPipeline : _cloudsPipeline);
        cmd.PushUniforms(1, in u);
        cmd.SetTexture(2, _skyLut, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(3, _cloudNoise3D, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(4, _clouds[prevIdx]!, Sampler.LinearClamp);
        cmd.SetStorageTexture(5, dst);
        cmd.SetTexture(6, _cloudDistances[prevIdx]!, Sampler.NearestClamp);
        cmd.SetStorageTexture(7, _cloudDistances[currIdx]!);
        cmd.SetTexture(8, depth, Sampler.NearestClamp);
        cmd.Dispatch(CloudGroups(dst.Width, quarterRate), CloudGroups(dst.Height, quarterRate));

        _lastCloudViewProj = viewProj;
        _lastCloudUniforms = u;
        _pingPong = currIdx;
        _cloudsInitialized = true;
        _lastCloudQuarterRate = quarterRate;
    }

    /// <summary>
    ///     How many 8x8 groups of the cloud shader cover <paramref name="size" /> pixels along one side. At a quarter of the
    ///     rate each thread has a 2x2 block.
    /// </summary>
    internal static int CloudGroups(int size, bool quarterRate)
    {
        var side = quarterRate ? 16 : 8;
        return (size + side - 1) / side;
    }

    /// <summary>
    ///     Approximates physical horizon and zenith linear colours from sun elevation so aerial perspective fog
    ///     and scene ambient tint match the physical sky LUT seamlessly.
    /// </summary>
    public static (Vector3 Horizon, Vector3 Zenith) EstimateSkyColors(Vector3 sunDirection, Vector3 sunColor,
        float sunIntensity, float skyIntensity)
    {
        var sunElev = Math.Clamp(-Vector3.Normalize(sunDirection).Y, -0.2f, 1f);
        var dayT = SmoothStep(0.02f, 0.42f, sunElev);
        var goldenT = SmoothStep(-0.04f, 0.14f, sunElev) * (1f - SmoothStep(0.14f, 0.45f, sunElev));
        var nightT = 1f - SmoothStep(-0.08f, 0.06f, sunElev);

        var horizonDay = new Vector3(0.38f, 0.52f, 0.70f);
        var horizonGolden = new Vector3(0.76f, 0.46f, 0.24f);
        var horizonNight = new Vector3(0.02f, 0.03f, 0.055f);
        var horizon = Vector3.Lerp(horizonNight, horizonDay, dayT) + horizonGolden * (goldenT * 0.55f);

        var zenithDay = new Vector3(0.11f, 0.24f, 0.54f);
        var zenithGolden = new Vector3(0.14f, 0.20f, 0.38f);
        var zenithNight = new Vector3(0.01f, 0.016f, 0.035f);
        var zenith = Vector3.Lerp(zenithNight, zenithDay, dayT) + zenithGolden * (goldenT * 0.25f);

        var scale = MathF.Max(sunIntensity * 0.25f, 0.15f) * skyIntensity * (1f - nightT * 0.6f);
        return (horizon * sunColor * scale, zenith * scale);
    }

    /// <summary>
    ///     Horizon and zenith colours for the celestial sky: one estimate per body, sun and moon, over the night
    ///     floor of <c>r3d_atmosphere.slang</c>.
    /// </summary>
    public static (Vector3 Horizon, Vector3 Zenith) EstimateSkyColors(CelestialSky sky, float skyIntensity)
    {
        var (sunHorizon, sunZenith) = EstimateBodyColors(sky.SunDirection, sky.SunRadiance, skyIntensity);
        var (moonHorizon, moonZenith) = EstimateBodyColors(sky.MoonDirection, sky.MoonRadiance, skyIntensity);
        var floor = NightSkyFloor * skyIntensity;
        return (sunHorizon + moonHorizon + floor, sunZenith + moonZenith + floor);
    }

    /// <summary>
    ///     How bright the celestial sky's estimated colours are next to a clear sky under a sun 60° up, clamped
    ///     to 1. It scales the ambient light so it follows the sky at night.
    /// </summary>
    public static float EstimateSkyBrightness(CelestialSky sky, float skyIntensity, Vector3 horizon, Vector3 zenith)
    {
        var (dayHorizon, dayZenith) = EstimateBodyColors(new Vector3(0f, -MathF.Sqrt(3f) / 2f, -0.5f), sky.SunRadiance, skyIntensity);
        var day = Luminance(dayHorizon + dayZenith);
        return day > 0f ? Math.Clamp(Luminance(horizon + zenith) / day, 0f, 1f) : 1f;
    }

    /// <summary>The sky's light with neither sun nor moon up; <c>NightSkyFloor</c> in <c>r3d_atmosphere.slang</c>.</summary>
    internal static readonly Vector3 NightSkyFloor = new(0.012f, 0.018f, 0.036f);

    private static float Luminance(Vector3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    // The lit-sky part of EstimateSkyColors for one body, with the same warm shift at low altitude.
    private static (Vector3 Horizon, Vector3 Zenith) EstimateBodyColors(Vector3 direction, Vector3 radiance, float skyIntensity)
    {
        var elevation = Math.Clamp(-Vector3.Normalize(direction).Y, -0.2f, 1f);
        var dayT = SmoothStep(0.02f, 0.42f, elevation);
        var goldenT = SmoothStep(-0.04f, 0.14f, elevation) * (1f - SmoothStep(0.14f, 0.45f, elevation));
        var intensity = MathF.Max(radiance.X, MathF.Max(radiance.Y, radiance.Z));
        if (intensity <= 0f) return default;

        var elevationDeg = MathHelper.RadiansToDegrees(MathF.Asin(elevation));
        var warmT = 1f - Math.Clamp((elevationDeg - 6f) / 28f, 0f, 1f);
        var tint = Vector3.Lerp(radiance / intensity, new Vector3(1.0f, 0.66f, 0.36f), warmT);
        var horizon = new Vector3(0.38f, 0.52f, 0.70f) * dayT + new Vector3(0.76f, 0.46f, 0.24f) * (goldenT * 0.55f);
        var zenith = new Vector3(0.11f, 0.24f, 0.54f) * dayT + new Vector3(0.14f, 0.20f, 0.38f) * (goldenT * 0.25f);
        var scale = intensity * 0.25f * skyIntensity;
        return (horizon * tint * scale, zenith * scale);
    }

    /// <summary>
    ///     Synthesizes a tiling 64³ RGBA8 3D Perlin-Worley + 3-octave Worley noise volume in parallel on CPU (~25 ms).
    ///     R = Perlin-Worley billowy base shape, G/B/A = 3 increasing-frequency inverted Worley octaves.
    /// </summary>
    private static GPUTexture CreateCloudNoise3D()
    {
        const int n = Noise3DSize;
        var data = new byte[n * n * n * 4];

        Parallel.For(0, n, z =>
        {
            var fz = (z + 0.5f) / n;
            for (var y = 0; y < n; y++)
            {
                var fy = (y + 0.5f) / n;
                var row = (z * n + y) * n;
                for (var x = 0; x < n; x++)
                {
                    var fx = (x + 0.5f) / n;
                    var p = new Vector3(fx, fy, fz);

                    var perlin = TilingPerlinFbm3D(p, 4, 3);
                    var w0 = 1f - TilingWorley3D(p, 4, 101);
                    var w1 = 1f - TilingWorley3D(p, 8, 211);
                    var w2 = 1f - TilingWorley3D(p, 16, 307);

                    // Schneider Perlin-Worley blend: dilates Perlin with billowy Worley cellular domes.
                    var perlinWorley = Math.Clamp(Remap(perlin, 1f - w0, 1f, 0f, 1f), 0f, 1f);

                    var o = (row + x) * 4;
                    data[o] = (byte)(perlinWorley * 255f + 0.5f);
                    data[o + 1] = (byte)(Math.Clamp(w0, 0f, 1f) * 255f + 0.5f);
                    data[o + 2] = (byte)(Math.Clamp(w1, 0f, 1f) * 255f + 0.5f);
                    data[o + 3] = (byte)(Math.Clamp(w2, 0f, 1f) * 255f + 0.5f);
                }
            }
        });

        var tex = new GPUTexture
        {
            Width = n,
            Height = n,
            DepthOrLayers = n,
            Dimension = TextureDimension.Texture3D,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };
        tex.QueueUpload(0, 0, data);
        return tex;
    }

    private static float TilingWorley3D(Vector3 p, int cells, int salt)
    {
        var sp = p * cells;
        int ix = (int)MathF.Floor(sp.X), iy = (int)MathF.Floor(sp.Y), iz = (int)MathF.Floor(sp.Z);
        var minDistSq = 10f;
        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
        {
            var cx = Wrap(ix + dx, cells);
            var cy = Wrap(iy + dy, cells);
            var cz = Wrap(iz + dz, cells);
            var jitter = Hash3(cx, cy, cz, salt);
            var feature = new Vector3(ix + dx + jitter.X, iy + dy + jitter.Y, iz + dz + jitter.Z);
            var dSq = (feature - sp).LengthSquared;
            if (dSq < minDistSq) minDistSq = dSq;
        }
        return MathF.Sqrt(Math.Clamp(minDistSq, 0f, 1f));
    }

    private static float TilingPerlinFbm3D(Vector3 p, int baseFreq, int octaves)
    {
        float sum = 0f, total = 0f, amp = 0.5f;
        var freq = baseFreq;
        for (var o = 0; o < octaves; o++)
        {
            sum += TilingValue3D(p, freq, 17 + o * 31) * amp;
            total += amp;
            freq *= 2;
            amp *= 0.5f;
        }
        return sum / total;
    }

    private static float TilingValue3D(Vector3 p, int freq, int salt)
    {
        var sp = p * freq;
        int x0 = (int)MathF.Floor(sp.X), y0 = (int)MathF.Floor(sp.Y), z0 = (int)MathF.Floor(sp.Z);
        float fx = Fade(sp.X - x0), fy = Fade(sp.Y - y0), fz = Fade(sp.Z - z0);
        int wx0 = Wrap(x0, freq), wy0 = Wrap(y0, freq), wz0 = Wrap(z0, freq);
        int wx1 = Wrap(x0 + 1, freq), wy1 = Wrap(y0 + 1, freq), wz1 = Wrap(z0 + 1, freq);

        var c000 = Hash1(wx0, wy0, wz0, salt);
        var c100 = Hash1(wx1, wy0, wz0, salt);
        var c010 = Hash1(wx0, wy1, wz0, salt);
        var c110 = Hash1(wx1, wy1, wz0, salt);
        var c001 = Hash1(wx0, wy0, wz1, salt);
        var c101 = Hash1(wx1, wy0, wz1, salt);
        var c011 = Hash1(wx0, wy1, wz1, salt);
        var c111 = Hash1(wx1, wy1, wz1, salt);

        var x00 = float.Lerp(c000, c100, fx);
        var x10 = float.Lerp(c010, c110, fx);
        var x01 = float.Lerp(c001, c101, fx);
        var x11 = float.Lerp(c011, c111, fx);
        return float.Lerp(float.Lerp(x00, x10, fy), float.Lerp(x01, x11, fy), fz);
    }

    private static Vector3 NormalizedSunDirection(Vector3 dir) =>
        dir.LengthSquared > 1e-12f ? Vector3.Normalize(dir) : -Vector3.UnitY;

    private static int Wrap(int v, int period)
    {
        var m = v % period;
        return m < 0 ? m + period : m;
    }

    private static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);
    private static float Remap(float v, float lo, float hi, float nLo, float nHi) =>
        nLo + Math.Clamp((v - lo) / MathF.Max(hi - lo, 1e-5f), 0f, 1f) * (nHi - nLo);
    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / MathF.Max(e1 - e0, 1e-5f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Hash1(int x, int y, int z, int salt)
    {
        var h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647 + salt * 1442695041);
        h = (h ^ (h >> 13)) * 1274126177u;
        return (h ^ (h >> 16)) * (1f / uint.MaxValue);
    }

    private static Vector3 Hash3(int x, int y, int z, int salt) => new(
        Hash1(x, y, z, salt),
        Hash1(x, y, z, salt + 73),
        Hash1(x, y, z, salt + 157));

    public void Dispose()
    {
        _skyLut.Dispose();
        _cloudNoise3D.Dispose();
        foreach (var c in _clouds) c?.Dispose();
        foreach (var d in _cloudDistances) d?.Dispose();
    }
}
