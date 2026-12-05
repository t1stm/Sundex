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

    [StructLayout(LayoutKind.Sequential)]
    private struct AtmosphereUniforms
    {
        public Matrix4 InvViewProj;
        public Matrix4 PrevViewProj;
        public Vector4 CameraPosTime;
        public Vector4 SunDirIntensity;
        public Vector4 SunColorCoverage;
        public Vector4 CloudLayer;
        public Vector4 CloudWindOffset;
        public Vector4 ScreenAndFrame;
    }

    private readonly ComputePipeline _skyLutPipeline;
    private readonly ComputePipeline _cloudsPipeline;
    private readonly GPUTexture _skyLut;
    private readonly GPUTexture _cloudNoise3D;
    private readonly GPUTexture?[] _clouds = new GPUTexture?[2];

    private Vector2 _windOffset;
    private int _pingPong;
    private bool _cloudsInitialized;

    public AtmosphereSystem(Render3DShaders shaders)
    {
        _skyLutPipeline = new ComputePipeline(shaders.SkyLut);
        _cloudsPipeline = new ComputePipeline(shaders.Clouds);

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

    /// <summary>Accumulated world-space cloud wind offset (metres) shared with projected cloud shadows.</summary>
    public Vector2 WindOffset => _windOffset;

    /// <summary>Ensures half-res ping-pong cloud buffers match the viewport and advances wind drift.</summary>
    public void BeginFrame(int width, int height, float dt, AtmosphereSettings settings)
    {
        _windOffset += settings.CloudWindVelocity * Math.Clamp(dt, 0f, 0.1f);

        var cw = Math.Max(1, (width + 1) / 2);
        var ch = Math.Max(1, (height + 1) / 2);
        if (_clouds[0] is not null && _clouds[0]!.Width == cw && _clouds[0]!.Height == ch) return;

        for (var i = 0; i < 2; i++)
        {
            _clouds[i]?.Dispose();
            _clouds[i] = new GPUTexture
            {
                Width = cw,
                Height = ch,
                Format = TextureFormat.Rgba16Float,
                Usage = TextureUsage.Storage | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
        }
        _cloudsInitialized = false;
    }

    /// <summary>Dispatches the 256×128 physical sky-view LUT compute pass.</summary>
    public void DispatchSkyLut(ICommandList cmd, in AtmosphereSettings settings, in Matrix4 invViewProj,
        in Matrix4 prevViewProj, Vector3 camPos, LightTable lights, float time, int frameIndex)
    {
        var u = BuildUniforms(settings, invViewProj, prevViewProj, camPos, lights, time, frameIndex, reset: false);
        cmd.SetComputePipeline(_skyLutPipeline);
        cmd.PushUniforms(1, in u);
        cmd.SetStorageTexture(2, _skyLut);
        cmd.Dispatch((SkyLutWidth + 7) / 8, (SkyLutHeight + 7) / 8);
    }

    /// <summary>Dispatches the half-resolution volumetric cloud raymarch + temporal reprojection pass.</summary>
    public void DispatchClouds(ICommandList cmd, in AtmosphereSettings settings, in Matrix4 invViewProj,
        in Matrix4 prevViewProj, Vector3 camPos, LightTable lights, float time, int frameIndex)
    {
        var prevIdx = _pingPong;
        var currIdx = 1 - _pingPong;
        var reset = !_cloudsInitialized;
        var dst = _clouds[currIdx]!;
        var prev = _clouds[prevIdx]!;

        var u = BuildUniforms(settings, invViewProj, prevViewProj, camPos, lights, time, frameIndex, reset);
        cmd.SetComputePipeline(_cloudsPipeline);
        cmd.PushUniforms(1, in u);
        cmd.SetTexture(2, _skyLut, Sampler.LinearClamp);
        cmd.SetTexture(3, _cloudNoise3D, Sampler.LinearMipmapRepeat);
        cmd.SetTexture(4, prev, Sampler.LinearClamp);
        cmd.SetStorageTexture(5, dst);
        cmd.Dispatch((dst.Width + 7) / 8, (dst.Height + 7) / 8);

        _pingPong = currIdx;
        _cloudsInitialized = true;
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

    private AtmosphereUniforms BuildUniforms(AtmosphereSettings settings, in Matrix4 invViewProj,
        in Matrix4 prevViewProj, Vector3 camPos, LightTable lights, float time, int frameIndex, bool reset)
    {
        var cw = _clouds[0]?.Width ?? 1;
        var ch = _clouds[0]?.Height ?? 1;
        return new AtmosphereUniforms
        {
            InvViewProj = invViewProj,
            PrevViewProj = prevViewProj,
            CameraPosTime = new Vector4(camPos, time),
            SunDirIntensity = new Vector4(Vector3.Normalize(lights.SunDirection), lights.SunIntensity),
            SunColorCoverage = new Vector4(lights.SunColor, settings.Enabled ? settings.CloudCoverage : 0f),
            CloudLayer = new Vector4(settings.CloudAltitude, settings.CloudThickness, settings.CloudDensity, settings.CloudShadowStrength),
            CloudWindOffset = new Vector4(_windOffset.X, _windOffset.Y, settings.MieAnisotropy, settings.SkyIntensity),
            ScreenAndFrame = new Vector4(cw, ch, frameIndex, reset ? 1f : 0f)
        };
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
    }
}
