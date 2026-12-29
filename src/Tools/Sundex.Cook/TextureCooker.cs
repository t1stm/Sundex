using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Cook;

public enum TextureCompression
{
    Auto,
    None,
    Bc7,
    Bc5
}

public static class TextureCooker
{
    private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();

    // 6-tap Kaiser-windowed sinc weights (alpha = 4.0) for 2:1 downsampling at offsets -2, -1, 0, +1, +2, +3
    // relative to 2*x (distances ±0.25, ±0.75, ±1.25 destination texels). Preserves crisp masonry/tile edges
    // while keeping ringing negligible.
    private static readonly float[] KaiserWeights = BuildKaiserWeights();

    private static float[] BuildSrgbToLinearLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            var s = i / 255f;
            lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }

    private static float[] BuildKaiserWeights()
    {
        const float radius = 1.5f;
        const float alpha = 4.0f;
        var i0Alpha = BesselI0(alpha);
        float[] distances = [-1.25f, -0.75f, -0.25f, 0.25f, 0.75f, 1.25f];
        var weights = new float[distances.Length];
        var sum = 0f;
        for (var i = 0; i < distances.Length; i++)
        {
            var x = distances[i];
            var sinc = MathF.Sin(MathF.PI * x) / (MathF.PI * x);
            var t = x / radius;
            var window = BesselI0(alpha * MathF.Sqrt(MathF.Max(0f, 1f - t * t))) / i0Alpha;
            weights[i] = sinc * window;
            sum += weights[i];
        }
        for (var i = 0; i < weights.Length; i++)
            weights[i] /= sum;
        return weights;
    }

    private static float BesselI0(float x)
    {
        var sum = 1f;
        var term = 1f;
        var halfX = x * 0.5f;
        for (var k = 1; k <= 12; k++)
        {
            var r = halfX / k;
            term *= r * r;
            sum += term;
        }
        return sum;
    }

    private static byte LinearToSrgbByte(float linear)
    {
        var c = Math.Clamp(linear, 0f, 1f);
        var s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }

    private static byte FloatToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    public static Ktx2Image Cook(string imagePath, bool srgb = true, bool isNormalMap = false,
        TextureCompression compression = TextureCompression.Auto)
    {
        using var img = Image.Load<Rgba32>(imagePath);
        return CookImage(img, srgb, isNormalMap, compression);
    }

    public static Ktx2Image Cook(ReadOnlySpan<byte> encodedBytes, bool srgb = true, bool isNormalMap = false,
        TextureCompression compression = TextureCompression.Auto)
    {
        using var img = Image.Load<Rgba32>(encodedBytes);
        return CookImage(img, srgb, isNormalMap, compression);
    }

    private static Ktx2Image CookImage(Image<Rgba32> img, bool srgb, bool isNormalMap, TextureCompression compression)
    {
        var w = img.Width;
        var h = img.Height;
        var mip0 = new byte[w * h * 4];
        img.CopyPixelDataTo(mip0);
        return CookRgba8(mip0, w, h, srgb, isNormalMap, compression);
    }

    public static Ktx2Image CookRgba8(byte[] mip0, int width, int height, bool srgb = true, bool isNormalMap = false,
        TextureCompression compression = TextureCompression.Auto)
    {
        var rawMips = new List<(byte[] Data, int W, int H)> { (mip0, width, height) };
        var curW = width;
        var curH = height;
        var curFloat = DecodeToFloat(mip0, width, height, srgb, isNormalMap);

        while (curW > 1 || curH > 1)
        {
            var nextW = Math.Max(1, curW >> 1);
            var nextH = Math.Max(1, curH >> 1);
            var nextFloat = srgb && !isNormalMap
                ? DownsampleKaiser(curFloat, curW, curH, nextW, nextH)
                : DownsampleBox(curFloat, curW, curH, nextW, nextH, isNormalMap);

            var nextBytes = EncodeFromFloat(nextFloat, nextW, nextH, srgb, isNormalMap);
            rawMips.Add((nextBytes, nextW, nextH));
            curFloat = nextFloat;
            curW = nextW;
            curH = nextH;
        }

        var mode = compression switch
        {
            TextureCompression.None => TextureCompression.None,
            TextureCompression.Bc5 => TextureCompression.Bc5,
            TextureCompression.Bc7 => TextureCompression.Bc7,
            _ => (width >= 4 && height >= 4)
                ? (isNormalMap ? TextureCompression.Bc5 : TextureCompression.Bc7)
                : TextureCompression.None
        };

        var mips = new byte[rawMips.Count][];
        TextureFormat format;
        if (mode == TextureCompression.Bc5)
        {
            format = TextureFormat.Bc5Unorm;
            for (var i = 0; i < rawMips.Count; i++)
                mips[i] = BlockCompressor.CompressBc5(rawMips[i].Data, rawMips[i].W, rawMips[i].H);
        }
        else if (mode == TextureCompression.Bc7)
        {
            format = srgb ? TextureFormat.Bc7Srgb : TextureFormat.Bc7Unorm;
            for (var i = 0; i < rawMips.Count; i++)
                mips[i] = BlockCompressor.CompressBc7Mode6(rawMips[i].Data, rawMips[i].W, rawMips[i].H);
        }
        else
        {
            format = srgb ? TextureFormat.Rgba8Srgb : TextureFormat.Rgba8Unorm;
            for (var i = 0; i < rawMips.Count; i++)
                mips[i] = rawMips[i].Data;
        }

        return new Ktx2Image
        {
            Format = format,
            Width = width,
            Height = height,
            MipLevels = mips
        };
    }

    /// <summary>
    ///     Rebuilds mip levels 1..N from an existing KTX2's mip 0 using linear sRGB Kaiser filtering (sRGB color maps)
    ///     or tangent-space normal renormalization (BC5 normal maps), keeping mip 0 bytes untouched to avoid generation loss.
    ///     Returns null when the texture format does not need remipping or cannot be decoded.
    /// </summary>
    public static Ktx2Image? Remip(Ktx2Image source)
    {
        if (source.MipLevels.Length <= 1) return null;

        byte[] mip0Rgba;
        bool srgb;
        bool isNormalMap;
        TextureCompression compression;

        switch (source.Format)
        {
            case TextureFormat.Bc5Unorm:
                mip0Rgba = BlockCompressor.DecompressBc5(source.MipLevels[0], source.Width, source.Height);
                srgb = false;
                isNormalMap = true;
                compression = TextureCompression.Bc5;
                break;
            case TextureFormat.Bc7Srgb:
                if (!BlockCompressor.TryDecompressBc7Mode6(source.MipLevels[0], source.Width, source.Height, out mip0Rgba))
                    return null;
                srgb = true;
                isNormalMap = false;
                compression = TextureCompression.Bc7;
                break;
            case TextureFormat.Rgba8Srgb:
                mip0Rgba = source.MipLevels[0];
                srgb = true;
                isNormalMap = false;
                compression = TextureCompression.None;
                break;
            default:
                return null;
        }

        var recooked = CookRgba8(mip0Rgba, source.Width, source.Height, srgb, isNormalMap, compression);
        recooked.MipLevels[0] = source.MipLevels[0];
        return recooked;
    }

    private static float[] DecodeToFloat(byte[] bytes, int width, int height, bool srgb, bool isNormalMap)
    {
        var count = width * height;
        var dst = new float[count * 4];
        if (isNormalMap)
        {
            for (var i = 0; i < count; i++)
            {
                var p = i * 4;
                var nx = bytes[p + 0] * (2f / 255f) - 1f;
                var ny = bytes[p + 1] * (2f / 255f) - 1f;
                var nz = MathF.Sqrt(MathF.Max(0f, 1f - nx * nx - ny * ny));
                dst[p + 0] = nx;
                dst[p + 1] = ny;
                dst[p + 2] = nz;
                dst[p + 3] = 1f;
            }
        }
        else if (srgb)
        {
            var lut = SrgbToLinearLut;
            for (var i = 0; i < count; i++)
            {
                var p = i * 4;
                dst[p + 0] = lut[bytes[p + 0]];
                dst[p + 1] = lut[bytes[p + 1]];
                dst[p + 2] = lut[bytes[p + 2]];
                dst[p + 3] = bytes[p + 3] * (1f / 255f);
            }
        }
        else
        {
            for (var i = 0; i < count * 4; i++)
                dst[i] = bytes[i] * (1f / 255f);
        }
        return dst;
    }

    private static byte[] EncodeFromFloat(float[] src, int width, int height, bool srgb, bool isNormalMap)
    {
        var count = width * height;
        var dst = new byte[count * 4];
        if (isNormalMap)
        {
            for (var i = 0; i < count; i++)
            {
                var p = i * 4;
                dst[p + 0] = FloatToByte(src[p + 0] * 0.5f + 0.5f);
                dst[p + 1] = FloatToByte(src[p + 1] * 0.5f + 0.5f);
                dst[p + 2] = FloatToByte(src[p + 2] * 0.5f + 0.5f);
                dst[p + 3] = 255;
            }
        }
        else if (srgb)
        {
            for (var i = 0; i < count; i++)
            {
                var p = i * 4;
                dst[p + 0] = LinearToSrgbByte(src[p + 0]);
                dst[p + 1] = LinearToSrgbByte(src[p + 1]);
                dst[p + 2] = LinearToSrgbByte(src[p + 2]);
                dst[p + 3] = FloatToByte(src[p + 3]);
            }
        }
        else
        {
            for (var i = 0; i < count * 4; i++)
                dst[i] = FloatToByte(src[i]);
        }
        return dst;
    }

    private static float[] DownsampleBox(float[] src, int srcW, int srcH, int dstW, int dstH, bool isNormalMap)
    {
        var dst = new float[dstW * dstH * 4];
        for (var y = 0; y < dstH; y++)
        {
            var sy0 = Math.Min(srcH - 1, y * 2);
            var sy1 = Math.Min(srcH - 1, y * 2 + 1);
            for (var x = 0; x < dstW; x++)
            {
                var sx0 = Math.Min(srcW - 1, x * 2);
                var sx1 = Math.Min(srcW - 1, x * 2 + 1);
                var i00 = (sy0 * srcW + sx0) * 4;
                var i10 = (sy0 * srcW + sx1) * 4;
                var i01 = (sy1 * srcW + sx0) * 4;
                var i11 = (sy1 * srcW + sx1) * 4;
                var o = (y * dstW + x) * 4;

                var c0 = 0.25f * (src[i00 + 0] + src[i10 + 0] + src[i01 + 0] + src[i11 + 0]);
                var c1 = 0.25f * (src[i00 + 1] + src[i10 + 1] + src[i01 + 1] + src[i11 + 1]);
                var c2 = 0.25f * (src[i00 + 2] + src[i10 + 2] + src[i01 + 2] + src[i11 + 2]);
                var c3 = 0.25f * (src[i00 + 3] + src[i10 + 3] + src[i01 + 3] + src[i11 + 3]);

                if (isNormalMap)
                {
                    var lenSq = c0 * c0 + c1 * c1 + c2 * c2;
                    if (lenSq > 1e-8f)
                    {
                        var inv = 1f / MathF.Sqrt(lenSq);
                        c0 *= inv;
                        c1 *= inv;
                        c2 *= inv;
                    }
                    else
                    {
                        c0 = 0f;
                        c1 = 0f;
                        c2 = 1f;
                    }
                }

                dst[o + 0] = c0;
                dst[o + 1] = c1;
                dst[o + 2] = c2;
                dst[o + 3] = c3;
            }
        }
        return dst;
    }

    private static float[] DownsampleKaiser(float[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var weights = KaiserWeights;
        var horiz = new float[dstW * srcH * 4];
        for (var y = 0; y < srcH; y++)
        {
            var rowSrc = y * srcW;
            var rowDst = y * dstW;
            for (var x = 0; x < dstW; x++)
            {
                var o = (rowDst + x) * 4;
                if (srcW == dstW)
                {
                    var s = (rowSrc + x) * 4;
                    horiz[o + 0] = src[s + 0];
                    horiz[o + 1] = src[s + 1];
                    horiz[o + 2] = src[s + 2];
                    horiz[o + 3] = src[s + 3];
                    continue;
                }

                var r = 0f;
                var g = 0f;
                var b = 0f;
                var a = 0f;
                var baseX = x * 2 - 2;
                for (var t = 0; t < 6; t++)
                {
                    var sx = Math.Clamp(baseX + t, 0, srcW - 1);
                    var s = (rowSrc + sx) * 4;
                    var w = weights[t];
                    r += src[s + 0] * w;
                    g += src[s + 1] * w;
                    b += src[s + 2] * w;
                    a += src[s + 3] * w;
                }
                horiz[o + 0] = r;
                horiz[o + 1] = g;
                horiz[o + 2] = b;
                horiz[o + 3] = a;
            }
        }

        var dst = new float[dstW * dstH * 4];
        for (var y = 0; y < dstH; y++)
        {
            var rowDst = y * dstW;
            for (var x = 0; x < dstW; x++)
            {
                var o = (rowDst + x) * 4;
                if (srcH == dstH)
                {
                    var s = (y * dstW + x) * 4;
                    dst[o + 0] = Math.Clamp(horiz[s + 0], 0f, 1f);
                    dst[o + 1] = Math.Clamp(horiz[s + 1], 0f, 1f);
                    dst[o + 2] = Math.Clamp(horiz[s + 2], 0f, 1f);
                    dst[o + 3] = Math.Clamp(horiz[s + 3], 0f, 1f);
                    continue;
                }

                var r = 0f;
                var g = 0f;
                var b = 0f;
                var a = 0f;
                var baseY = y * 2 - 2;
                for (var t = 0; t < 6; t++)
                {
                    var sy = Math.Clamp(baseY + t, 0, srcH - 1);
                    var s = (sy * dstW + x) * 4;
                    var w = weights[t];
                    r += horiz[s + 0] * w;
                    g += horiz[s + 1] * w;
                    b += horiz[s + 2] * w;
                    a += horiz[s + 3] * w;
                }
                dst[o + 0] = Math.Clamp(r, 0f, 1f);
                dst[o + 1] = Math.Clamp(g, 0f, 1f);
                dst[o + 2] = Math.Clamp(b, 0f, 1f);
                dst[o + 3] = Math.Clamp(a, 0f, 1f);
            }
        }
        return dst;
    }
}
