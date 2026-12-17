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
        var cur = mip0;

        while (curW > 1 || curH > 1)
        {
            var nextW = Math.Max(1, curW >> 1);
            var nextH = Math.Max(1, curH >> 1);
            var next = new byte[nextW * nextH * 4];

            for (var y = 0; y < nextH; y++)
            {
                for (var x = 0; x < nextW; x++)
                {
                    var sx0 = Math.Min(curW - 1, x * 2);
                    var sx1 = Math.Min(curW - 1, x * 2 + 1);
                    var sy0 = Math.Min(curH - 1, y * 2);
                    var sy1 = Math.Min(curH - 1, y * 2 + 1);

                    var i00 = (sy0 * curW + sx0) * 4;
                    var i10 = (sy0 * curW + sx1) * 4;
                    var i01 = (sy1 * curW + sx0) * 4;
                    var i11 = (sy1 * curW + sx1) * 4;
                    var dst = (y * nextW + x) * 4;

                    for (var c = 0; c < 4; c++)
                        next[dst + c] = (byte)((cur[i00 + c] + cur[i10 + c] + cur[i01 + c] + cur[i11 + c] + 2) >> 2);
                }
            }

            rawMips.Add((next, nextW, nextH));
            cur = next;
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
}
