using System.Buffers.Binary;
using OpenTK.Mathematics;

namespace Sundex.Cook;

/// <summary>
///     Fast pure-C# 4×4 GPU block compressors for KTX2 cooking:
///     BC5 (2-channel RG normal maps, 16 bytes/block) and BC7 Mode 6 (4-channel RGBA color/ORM, 16 bytes/block).
/// </summary>
public static class BlockCompressor
{
    private static readonly int[] Bc7Weight4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    /// <summary>Compresses an RGBA8 image into BC5_UNORM (storing R and G channels for tangent-space normal maps).</summary>
    public static byte[] CompressBc5(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var blocksX = Math.Max(1, (width + 3) >> 2);
        var blocksY = Math.Max(1, (height + 3) >> 2);
        var output = new byte[blocksX * blocksY * 16];
        Span<byte> rBlock = stackalloc byte[16];
        Span<byte> gBlock = stackalloc byte[16];

        var dst = 0;
        for (var by = 0; by < blocksY; by++)
        for (var bx = 0; bx < blocksX; bx++)
        {
            for (var py = 0; py < 4; py++)
            {
                var sy = Math.Min(height - 1, by * 4 + py);
                for (var px = 0; px < 4; px++)
                {
                    var sx = Math.Min(width - 1, bx * 4 + px);
                    var srcIdx = (sy * width + sx) * 4;
                    var ti = py * 4 + px;
                    rBlock[ti] = rgba[srcIdx];
                    gBlock[ti] = rgba[srcIdx + 1];
                }
            }
            EncodeBc4Block(rBlock, output.AsSpan(dst, 8));
            EncodeBc4Block(gBlock, output.AsSpan(dst + 8, 8));
            dst += 16;
        }
        return output;
    }

    /// <summary>Compresses an RGBA8 image into BC7 Mode 6 (16 bytes per 4×4 block, 7-bit RGBA endpoints + p-bits + 4-bit indices).</summary>
    public static byte[] CompressBc7Mode6(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var blocksX = Math.Max(1, (width + 3) >> 2);
        var blocksY = Math.Max(1, (height + 3) >> 2);
        var output = new byte[blocksX * blocksY * 16];
        Span<Vector4> pixels = stackalloc Vector4[16];

        var dst = 0;
        for (var by = 0; by < blocksY; by++)
        for (var bx = 0; bx < blocksX; bx++)
        {
            for (var py = 0; py < 4; py++)
            {
                var sy = Math.Min(height - 1, by * 4 + py);
                for (var px = 0; px < 4; px++)
                {
                    var sx = Math.Min(width - 1, bx * 4 + px);
                    var srcIdx = (sy * width + sx) * 4;
                    pixels[py * 4 + px] = new Vector4(rgba[srcIdx], rgba[srcIdx + 1], rgba[srcIdx + 2], rgba[srcIdx + 3]);
                }
            }
            EncodeBc7Mode6Block(pixels, output.AsSpan(dst, 16));
            dst += 16;
        }
        return output;
    }

    private static void EncodeBc4Block(ReadOnlySpan<byte> values, Span<byte> dst)
    {
        byte minV = 255, maxV = 0;
        for (var i = 0; i < 16; i++)
        {
            if (values[i] < minV) minV = values[i];
            if (values[i] > maxV) maxV = values[i];
        }

        // 8-level interpolation mode requires e0 > e1.
        if (maxV == minV)
        {
            dst[0] = maxV;
            dst[1] = minV;
            dst[2..8].Clear();
            return;
        }

        dst[0] = maxV;
        dst[1] = minV;
        Span<int> palette = stackalloc int[8];
        palette[0] = maxV;
        palette[1] = minV;
        palette[2] = (6 * maxV + 1 * minV + 3) / 7;
        palette[3] = (5 * maxV + 2 * minV + 3) / 7;
        palette[4] = (4 * maxV + 3 * minV + 3) / 7;
        palette[5] = (3 * maxV + 4 * minV + 3) / 7;
        palette[6] = (2 * maxV + 5 * minV + 3) / 7;
        palette[7] = (1 * maxV + 6 * minV + 3) / 7;

        ulong bits = 0;
        for (var i = 0; i < 16; i++)
        {
            var v = values[i];
            var bestIdx = 0;
            var bestErr = int.MaxValue;
            for (var p = 0; p < 8; p++)
            {
                var err = Math.Abs(v - palette[p]);
                if (err < bestErr) { bestErr = err; bestIdx = p; }
            }
            bits |= ((ulong)bestIdx) << (i * 3);
        }

        for (var b = 0; b < 6; b++)
            dst[2 + b] = (byte)((bits >> (b * 8)) & 0xFF);
    }

    private static void EncodeBc7Mode6Block(ReadOnlySpan<Vector4> pixels, Span<byte> dst)
    {
        // Fit 4D bounding endpoints along the block's principal diagonal axis.
        var minP = new Vector4(255f);
        var maxP = new Vector4(0f);
        var mean = Vector4.Zero;
        for (var i = 0; i < 16; i++)
        {
            minP = Vector4.ComponentMin(minP, pixels[i]);
            maxP = Vector4.ComponentMax(maxP, pixels[i]);
            mean += pixels[i];
        }
        mean *= 1f / 16f;

        var axis = maxP - minP;
        if (axis.LengthSquared > 1e-4f)
        {
            axis.Normalize();
            var minProj = float.MaxValue;
            var maxProj = float.MinValue;
            var iMin = 0;
            var iMax = 0;
            for (var i = 0; i < 16; i++)
            {
                var proj = Vector4.Dot(pixels[i] - mean, axis);
                if (proj < minProj) { minProj = proj; iMin = i; }
                if (proj > maxProj) { maxProj = proj; iMax = i; }
            }
            minP = pixels[iMin];
            maxP = pixels[iMax];
        }

        // Quantize endpoints to 7 bits + shared LSB p-bit (total 8-bit exact precision!).
        int r0 = Math.Clamp((int)MathF.Round(minP.X), 0, 255);
        int g0 = Math.Clamp((int)MathF.Round(minP.Y), 0, 255);
        int b0 = Math.Clamp((int)MathF.Round(minP.Z), 0, 255);
        int a0 = Math.Clamp((int)MathF.Round(minP.W), 0, 255);

        int r1 = Math.Clamp((int)MathF.Round(maxP.X), 0, 255);
        int g1 = Math.Clamp((int)MathF.Round(maxP.Y), 0, 255);
        int b1 = Math.Clamp((int)MathF.Round(maxP.Z), 0, 255);
        int a1 = Math.Clamp((int)MathF.Round(maxP.W), 0, 255);

        int p0 = a0 == 255 ? 1 : a0 == 0 ? 0 : (((r0 & 1) + (g0 & 1) + (b0 & 1) + (a0 & 1)) >= 2 ? 1 : 0);
        int p1 = a1 == 255 ? 1 : a1 == 0 ? 0 : (((r1 & 1) + (g1 & 1) + (b1 & 1) + (a1 & 1)) >= 2 ? 1 : 0);

        // Round each 7-bit endpoint toward the chosen p-bit so opaque alpha=255 and transparent alpha=0 stay exact.
        r0 = (Math.Clamp((r0 - p0 + 1) >> 1, 0, 127) << 1) | p0;
        g0 = (Math.Clamp((g0 - p0 + 1) >> 1, 0, 127) << 1) | p0;
        b0 = (Math.Clamp((b0 - p0 + 1) >> 1, 0, 127) << 1) | p0;
        a0 = (Math.Clamp((a0 - p0 + 1) >> 1, 0, 127) << 1) | p0;

        r1 = (Math.Clamp((r1 - p1 + 1) >> 1, 0, 127) << 1) | p1;
        g1 = (Math.Clamp((g1 - p1 + 1) >> 1, 0, 127) << 1) | p1;
        b1 = (Math.Clamp((b1 - p1 + 1) >> 1, 0, 127) << 1) | p1;
        a1 = (Math.Clamp((a1 - p1 + 1) >> 1, 0, 127) << 1) | p1;

        var e0 = new Vector4(r0, g0, b0, a0);
        var e1 = new Vector4(r1, g1, b1, a1);

        var dir = e1 - e0;
        var dirLenSq = Vector4.Dot(dir, dir);
        Span<int> indices = stackalloc int[16];
        for (var i = 0; i < 16; i++)
        {
            if (dirLenSq < 1e-4f)
            {
                indices[i] = 0;
                continue;
            }
            var t = Math.Clamp(Vector4.Dot(pixels[i] - e0, dir) / dirLenSq, 0f, 1f);
            var w64 = (int)MathF.Round(t * 64f);
            var best = 0;
            var bestDiff = int.MaxValue;
            for (var k = 0; k < 16; k++)
            {
                var diff = Math.Abs(Bc7Weight4[k] - w64);
                if (diff < bestDiff) { bestDiff = diff; best = k; }
            }
            indices[i] = best;
        }

        // Anchor texel 0 must have MSB = 0 (index <= 7); swap endpoints and flip indices if needed.
        if (indices[0] >= 8)
        {
            (r0, r1) = (r1, r0);
            (g0, g1) = (g1, g0);
            (b0, b1) = (b1, b0);
            (a0, a1) = (a1, a0);
            (p0, p1) = (p1, p0);
            for (var i = 0; i < 16; i++) indices[i] = 15 - indices[i];
        }

        // Pack 128-bit BC7 Mode 6 block.
        ulong lo = 0, hi = 0;
        var bitPos = 0;
        void Put(ulong value, int bits)
        {
            for (var k = 0; k < bits; k++)
            {
                var bit = (value >> k) & 1UL;
                if (bitPos < 64) lo |= bit << bitPos;
                else hi |= bit << (bitPos - 64);
                bitPos++;
            }
        }

        Put(1UL << 6, 7);          // Mode 6: bits 0..5 = 0, bit 6 = 1
        Put((ulong)(r0 >> 1), 7);  // R0
        Put((ulong)(r1 >> 1), 7);  // R1
        Put((ulong)(g0 >> 1), 7);  // G0
        Put((ulong)(g1 >> 1), 7);  // G1
        Put((ulong)(b0 >> 1), 7);  // B0
        Put((ulong)(b1 >> 1), 7);  // B1
        Put((ulong)(a0 >> 1), 7);  // A0
        Put((ulong)(a1 >> 1), 7);  // A1
        Put((ulong)p0, 1);         // P0
        Put((ulong)p1, 1);         // P1
        Put((ulong)indices[0], 3); // Texel 0 anchor (3 bits)
        for (var i = 1; i < 16; i++)
            Put((ulong)indices[i], 4);

        BinaryPrimitives.WriteUInt64LittleEndian(dst[0..8], lo);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..16], hi);
    }

    /// <summary>Decodes BC5_UNORM blocks back into RGBA8 (R and G channels restored, B = 255, A = 255).</summary>
    public static byte[] DecompressBc5(ReadOnlySpan<byte> blocks, int width, int height)
    {
        var blocksX = Math.Max(1, (width + 3) >> 2);
        var blocksY = Math.Max(1, (height + 3) >> 2);
        var rgba = new byte[width * height * 4];
        Span<byte> rVals = stackalloc byte[16];
        Span<byte> gVals = stackalloc byte[16];

        var src = 0;
        for (var by = 0; by < blocksY; by++)
        for (var bx = 0; bx < blocksX; bx++)
        {
            DecodeBc4Block(blocks.Slice(src, 8), rVals);
            DecodeBc4Block(blocks.Slice(src + 8, 8), gVals);
            src += 16;

            for (var py = 0; py < 4; py++)
            {
                var gy = by * 4 + py;
                if (gy >= height) continue;
                for (var px = 0; px < 4; px++)
                {
                    var gx = bx * 4 + px;
                    if (gx >= width) continue;
                    var ti = py * 4 + px;
                    var dst = (gy * width + gx) * 4;
                    rgba[dst + 0] = rVals[ti];
                    rgba[dst + 1] = gVals[ti];
                    rgba[dst + 2] = 255;
                    rgba[dst + 3] = 255;
                }
            }
        }
        return rgba;
    }

    /// <summary>Decodes BC7 Mode 6 blocks into RGBA8; returns false if any block uses another BC7 mode.</summary>
    public static bool TryDecompressBc7Mode6(ReadOnlySpan<byte> blocks, int width, int height, out byte[] rgba)
    {
        var blocksX = Math.Max(1, (width + 3) >> 2);
        var blocksY = Math.Max(1, (height + 3) >> 2);
        rgba = new byte[width * height * 4];

        var src = 0;
        for (var by = 0; by < blocksY; by++)
        for (var bx = 0; bx < blocksX; bx++)
        {
            if (src + 16 > blocks.Length) return false;
            var lo = BinaryPrimitives.ReadUInt64LittleEndian(blocks.Slice(src, 8));
            var hi = BinaryPrimitives.ReadUInt64LittleEndian(blocks.Slice(src + 8, 8));
            src += 16;

            if ((lo & 0x7FUL) != 0x40UL) return false;

            var bitPos = 7;
            uint ReadBits(int count)
            {
                var val = 0u;
                for (var i = 0; i < count; i++)
                {
                    var bit = bitPos < 64 ? (lo >> bitPos) & 1UL : (hi >> (bitPos - 64)) & 1UL;
                    val |= (uint)(bit << i);
                    bitPos++;
                }
                return val;
            }

            var r0 = ReadBits(7); var r1 = ReadBits(7);
            var g0 = ReadBits(7); var g1 = ReadBits(7);
            var b0 = ReadBits(7); var b1 = ReadBits(7);
            var a0 = ReadBits(7); var a1 = ReadBits(7);
            var p0 = ReadBits(1); var p1 = ReadBits(1);
            var er0 = (int)((r0 << 1) | p0); var er1 = (int)((r1 << 1) | p1);
            var eg0 = (int)((g0 << 1) | p0); var eg1 = (int)((g1 << 1) | p1);
            var eb0 = (int)((b0 << 1) | p0); var eb1 = (int)((b1 << 1) | p1);
            var ea0 = (int)((a0 << 1) | p0); var ea1 = (int)((a1 << 1) | p1);

            for (var idx = 0; idx < 16; idx++)
            {
                var q = (int)ReadBits(idx == 0 ? 3 : 4);
                var w = Bc7Weight4[q];
                var gx = bx * 4 + (idx & 3);
                var gy = by * 4 + (idx >> 2);
                if (gx >= width || gy >= height) continue;
                var dst = (gy * width + gx) * 4;
                rgba[dst + 0] = (byte)(((64 - w) * er0 + w * er1 + 32) >> 6);
                rgba[dst + 1] = (byte)(((64 - w) * eg0 + w * eg1 + 32) >> 6);
                rgba[dst + 2] = (byte)(((64 - w) * eb0 + w * eb1 + 32) >> 6);
                rgba[dst + 3] = (byte)(((64 - w) * ea0 + w * ea1 + 32) >> 6);
            }
        }
        return true;
    }

    private static void DecodeBc4Block(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int e0 = src[0];
        int e1 = src[1];
        Span<byte> palette = stackalloc byte[8];
        palette[0] = (byte)e0;
        palette[1] = (byte)e1;
        if (e0 > e1)
        {
            palette[2] = (byte)((6 * e0 + 1 * e1 + 3) / 7);
            palette[3] = (byte)((5 * e0 + 2 * e1 + 3) / 7);
            palette[4] = (byte)((4 * e0 + 3 * e1 + 3) / 7);
            palette[5] = (byte)((3 * e0 + 4 * e1 + 3) / 7);
            palette[6] = (byte)((2 * e0 + 5 * e1 + 3) / 7);
            palette[7] = (byte)((1 * e0 + 6 * e1 + 3) / 7);
        }
        else
        {
            palette[2] = (byte)((4 * e0 + 1 * e1 + 2) / 5);
            palette[3] = (byte)((3 * e0 + 2 * e1 + 2) / 5);
            palette[4] = (byte)((2 * e0 + 3 * e1 + 2) / 5);
            palette[5] = (byte)((1 * e0 + 4 * e1 + 2) / 5);
            palette[6] = 0;
            palette[7] = 255;
        }

        ulong bits = 0;
        for (var b = 0; b < 6; b++)
            bits |= ((ulong)src[2 + b]) << (b * 8);

        for (var i = 0; i < 16; i++)
            dst[i] = palette[(int)((bits >> (i * 3)) & 7UL)];
    }
}
