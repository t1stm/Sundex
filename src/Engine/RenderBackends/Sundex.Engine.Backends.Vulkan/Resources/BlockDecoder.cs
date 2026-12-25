using System.Buffers.Binary;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

/// <summary>Unpacks block-compressed textures for GPUs that can't sample them, such as those of many phones.</summary>
// ponytail: only the blocks that Sundex.Cook writes, which are BC5 and BC7 mode 6. Others need their own decoder.
internal static class BlockDecoder
{
    private static ReadOnlySpan<byte> Weights => [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    /// <summary>The format that <see cref="Decode" /> gives for a block-compressed one, or the same format for any other.</summary>
    public static TextureFormat Unpacked(TextureFormat format) => format switch
    {
        TextureFormat.Bc5Unorm => TextureFormat.Rg8Unorm,
        TextureFormat.Bc7Unorm => TextureFormat.Rgba8Unorm,
        TextureFormat.Bc7Srgb => TextureFormat.Rgba8Srgb,
        TextureFormat.Bc1Srgb or TextureFormat.Bc4Unorm or TextureFormat.Bc6hUfloat =>
            throw new NotSupportedException($"This GPU can't sample {format} textures."),
        _ => format
    };

    /// <summary>Unpacks one mip level of one layer into tightly packed texels.</summary>
    public static byte[] Decode(TextureFormat format, ReadOnlySpan<byte> blocks, int width, int height)
    {
        var size = format == TextureFormat.Bc5Unorm ? 2 : 4;
        int across = (width + 3) / 4, down = (height + 3) / 4;
        if (blocks.Length < across * down * 16)
            throw new InvalidDataException($"A {width}x{height} {format} level needs {across * down * 16} bytes, not {blocks.Length}.");

        var texels = new byte[width * height * size];
        Span<byte> block = stackalloc byte[64];
        for (var by = 0; by < down; by++)
        for (var bx = 0; bx < across; bx++)
        {
            var source = blocks.Slice((by * across + bx) * 16, 16);
            if (size == 2)
            {
                DecodeChannel(source[..8], block);
                DecodeChannel(source[8..], block[1..]);
            }
            else DecodeColor(source, block);

            var row = Math.Min(4, width - bx * 4) * size;
            for (var y = 0; y < Math.Min(4, height - by * 4); y++)
                block.Slice(y * 4 * size, row).CopyTo(texels.AsSpan(((by * 4 + y) * width + bx * 4) * size));
        }
        return texels;
    }

    private static void DecodeChannel(ReadOnlySpan<byte> source, Span<byte> texels)
    {
        int a = source[0], b = source[1];
        Span<byte> values = [(byte)a, (byte)b, 0, 0, 0, 0, 0, 255];
        var steps = a > b ? 7 : 5;
        for (var i = 1; i < steps; i++) values[i + 1] = (byte)(((steps - i) * a + i * b + steps / 2) / steps);

        var indices = BinaryPrimitives.ReadUInt64LittleEndian(source) >> 16;
        for (var i = 0; i < 16; i++, indices >>= 3) texels[i * 2] = values[(int)(indices & 7)];
    }

    private static void DecodeColor(ReadOnlySpan<byte> source, Span<byte> texels)
    {
        if ((source[0] & 127) != 64) throw new NotSupportedException("This GPU needs BC7 textures that hold only mode 6 blocks.");
        var low = BinaryPrimitives.ReadUInt64LittleEndian(source);
        var high = BinaryPrimitives.ReadUInt64LittleEndian(source[8..]);

        // Two 7-bit ends per channel, then the lowest bit that each end's channels share.
        int lowBit0 = (int)(low >> 63), lowBit1 = (int)(high & 1);
        Span<byte> colors = stackalloc byte[64];
        for (var c = 0; c < 4; c++)
        {
            var from = (int)(low >> (7 + c * 14) & 127) << 1 | lowBit0;
            var to = (int)(low >> (14 + c * 14) & 127) << 1 | lowBit1;
            for (var i = 0; i < 16; i++) colors[i * 4 + c] = (byte)(((64 - Weights[i]) * from + Weights[i] * to + 32) >> 6);
        }

        // The first texel's index has 3 bits, the others 4.
        var indices = high >> 1;
        for (var i = 0; i < 16; i++)
        {
            colors.Slice((int)(indices & (i == 0 ? 7UL : 15UL)) * 4, 4).CopyTo(texels[(i * 4)..]);
            indices >>= i == 0 ? 3 : 4;
        }
    }
}
