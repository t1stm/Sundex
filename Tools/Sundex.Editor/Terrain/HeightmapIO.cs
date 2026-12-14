using System.Buffers.Binary;
using System.Text;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Terrain;

/// <summary>
///     Imports and exports 16-bit PNG, 16/32-bit RAW, and uncompressed OpenEXR heightmaps plus RGBA PNG splatmaps
///     for fixed-bounds <see cref="Level" /> instances.
/// </summary>
public static class HeightmapIO
{
    /// <summary>
    ///     Exports the terrain heightfield of a fixed-bounds level.
    ///     Supports <c>.png</c> (16-bit grayscale), <c>.raw</c>/<c>.r16</c> (16-bit unsigned LE),
    ///     <c>.r32</c> (32-bit float LE), and <c>.exr</c> (uncompressed 32-bit float single-channel OpenEXR).
    /// </summary>
    public static void ExportHeightmap(
        World world,
        Level level,
        string filePath,
        float? minHeight = null,
        float? maxHeight = null)
    {
        if (level.Bounds is not { } bounds)
            throw new InvalidOperationException("Heightmap export requires a fixed-bounds level.");

        var width = bounds.WidthChunks * LevelChunk.Side;
        var depth = bounds.DepthChunks * LevelChunk.Side;
        var ox = bounds.MinChunk.X * LevelChunk.Side;
        var oz = bounds.MinChunk.Y * LevelChunk.Side;

        var heights = new float[width * depth];
        for (var z = 0; z < depth; z++)
        for (var x = 0; x < width; x++)
            heights[z * width + x] = world.EvalHeight(ox + x, oz + z);

        var minH = minHeight ?? level.HeightRange.Min;
        var maxH = maxHeight ?? level.HeightRange.Max;
        if (maxH <= minH) throw new ArgumentException("maxHeight must be greater than minHeight.");

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".r32")
        {
            var bytes = new byte[heights.Length * sizeof(float)];
            for (var i = 0; i < heights.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), heights[i]);
            File.WriteAllBytes(filePath, bytes);
            return;
        }
        if (ext is ".raw" or ".r16")
        {
            var invSpan = 1f / (maxH - minH);
            var bytes = new byte[heights.Length * sizeof(ushort)];
            for (var i = 0; i < heights.Length; i++)
            {
                var u16 = (ushort)Math.Clamp(MathF.Round((heights[i] - minH) * invSpan * 65535f), 0f, 65535f);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), u16);
            }
            File.WriteAllBytes(filePath, bytes);
            return;
        }
        if (ext == ".exr")
        {
            WriteExr(filePath, width, depth, heights);
            return;
        }

        // Default: 16-bit grayscale PNG
        var inv = 1f / (maxH - minH);
        using var img = new Image<L16>(width, depth);
        img.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < depth; y++)
            {
                var row = accessor.GetRowSpan(y);
                var rowBase = y * width;
                for (var x = 0; x < width; x++)
                {
                    var u16 = (ushort)Math.Clamp(MathF.Round((heights[rowBase + x] - minH) * inv * 65535f), 0f, 65535f);
                    row[x] = new L16(u16);
                }
            }
        });
        img.SaveAsPng(filePath, new PngEncoder { BitDepth = PngBitDepth.Bit16, ColorType = PngColorType.Grayscale });
    }

    /// <summary>
    ///     Imports a 16-bit PNG, 16/32-bit RAW, or uncompressed EXR heightmap into a fixed-bounds level,
    ///     returning an undoable <see cref="ChunkEditCommand" />.
    /// </summary>
    public static ChunkEditCommand? ImportHeightmap(
        World world,
        Level level,
        string filePath,
        float? minHeight = null,
        float? maxHeight = null)
    {
        if (level.Bounds is not { } bounds)
            throw new InvalidOperationException("Heightmap import requires a fixed-bounds level.");

        var minH = minHeight ?? level.HeightRange.Min;
        var maxH = maxHeight ?? level.HeightRange.Max;
        if (maxH <= minH) throw new ArgumentException("maxHeight must be greater than minHeight.");

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        int srcW, srcH;
        float[] srcValues;
        var isAbsoluteMeters = false;

        if (ext == ".r32")
        {
            (srcW, srcH, srcValues) = ReadRawAbsoluteFloat(filePath);
            isAbsoluteMeters = true;
        }
        else if (ext is ".raw" or ".r16")
        {
            (srcW, srcH, srcValues) = ReadRawNormalized(filePath, isFloat32: false);
        }
        else if (ext == ".exr")
        {
            (srcW, srcH, srcValues) = ReadExr(filePath);
            isAbsoluteMeters = true;
        }
        else
        {
            using var img = Image.Load<L16>(filePath);
            srcW = img.Width;
            srcH = img.Height;
            srcValues = new float[srcW * srcH];
            img.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < srcH; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var rowBase = y * srcW;
                    for (var x = 0; x < srcW; x++)
                        srcValues[rowBase + x] = row[x].PackedValue * (1f / 65535f);
                }
            });
        }

        var dstW = bounds.WidthChunks * LevelChunk.Side;
        var dstH = bounds.DepthChunks * LevelChunk.Side;
        var ox = bounds.MinChunk.X * LevelChunk.Side;
        var oz = bounds.MinChunk.Y * LevelChunk.Side;
        var range = level.HeightRange;
        var changes = new List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)>();

        for (var cz = bounds.MinChunk.Y; cz < bounds.MaxChunk.Y; cz++)
        for (var cx = bounds.MinChunk.X; cx < bounds.MaxChunk.X; cx++)
        {
            var coord = new Vector2i(cx, cz);
            var before = level.TryGetChunk(coord);
            var (heights, surfaces) = before is not null ? before.CloneBuffers() : LevelChunk.CreateEmptyBuffers();

            for (var lz = 0; lz < LevelChunk.Side; lz++)
            for (var lx = 0; lx < LevelChunk.Side; lx++)
            {
                var wx = cx * LevelChunk.Side + lx;
                var wz = cz * LevelChunk.Side + lz;
                var gx = wx - ox;
                var gz = wz - oz;
                var raw = SampleBilinear(srcValues, srcW, srcH, gx, gz, dstW, dstH);
                var worldH = isAbsoluteMeters ? raw : minH + raw * (maxH - minH);
                worldH = Math.Clamp(worldH, range.Min, range.Max);
                var baseH = world.EvalBaseHeight(wx, wz);
                var delta = worldH - baseH;
                heights[(lz << 5) | lx] = MathF.Abs(delta) < 1e-6f ? 0f : delta;
            }

            var next = new LevelChunk(coord, heights, surfaces, 0);
            if (level.TrySetChunk(coord, next, heightChanged: true, surfaceChanged: false))
            {
                var after = level.TryGetChunk(coord);
                if (!ReferenceEquals(before, after))
                    changes.Add((coord, before, after));
            }
        }

        return changes.Count > 0 ? new ChunkEditCommand(level, "Import heightmap", changes) : null;
    }

    /// <summary>Exports painted material weights for up to 4 materials as an RGBA PNG splatmap.</summary>
    public static void ExportSplatmap(
        Level level,
        string filePath,
        byte rMat = SurfaceMaterialTable.BuiltInGrass,
        byte gMat = SurfaceMaterialTable.BuiltInDirt,
        byte bMat = SurfaceMaterialTable.BuiltInStone,
        byte aMat = SurfaceMaterialTable.BuiltInForestFloor)
    {
        if (level.Bounds is not { } bounds)
            throw new InvalidOperationException("Splatmap export requires a fixed-bounds level.");

        var width = bounds.WidthChunks * LevelChunk.Side;
        var depth = bounds.DepthChunks * LevelChunk.Side;
        var ox = bounds.MinChunk.X * LevelChunk.Side;
        var oz = bounds.MinChunk.Y * LevelChunk.Side;

        using var img = new Image<Rgba32>(width, depth);
        img.ProcessPixelRows(accessor =>
        {
            for (var z = 0; z < depth; z++)
            {
                var row = accessor.GetRowSpan(z);
                for (var x = 0; x < width; x++)
                {
                    var packed = level.SampleSurfacePackedGrid(ox + x, oz + z);
                    float wr = 0f, wg = 0f, wb = 0f, wa = 0f;
                    if (packed != 0u)
                    {
                        var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(packed);
                        var cF = cover * (1f / 255f);
                        var bF = blendB * (1f / 255f);
                        Accum(matA, cF * (1f - bF));
                        Accum(matB, cF * bF);
                    }
                    row[x] = new Rgba32(ToByte(wr), ToByte(wg), ToByte(wb), ToByte(wa));

                    void Accum(byte id, float w)
                    {
                        if (id == rMat) wr += w;
                        else if (id == gMat) wg += w;
                        else if (id == bMat) wb += w;
                        else if (id == aMat) wa += w;
                    }
                }
            }
        });
        img.SaveAsPng(filePath);

        static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
    }

    /// <summary>Imports an RGBA PNG splatmap into a fixed-bounds level, mapping channels (R,G,B,A) to 4 surface materials.</summary>
    public static ChunkEditCommand? ImportSplatmap(
        Level level,
        string filePath,
        byte rMat = SurfaceMaterialTable.BuiltInGrass,
        byte gMat = SurfaceMaterialTable.BuiltInDirt,
        byte bMat = SurfaceMaterialTable.BuiltInStone,
        byte aMat = SurfaceMaterialTable.BuiltInForestFloor)
    {
        if (level.Bounds is not { } bounds)
            throw new InvalidOperationException("Splatmap import requires a fixed-bounds level.");

        using var img = Image.Load<Rgba32>(filePath);
        var srcW = img.Width;
        var srcH = img.Height;
        var pixels = new Rgba32[srcW * srcH];
        img.CopyPixelDataTo(pixels);

        var dstW = bounds.WidthChunks * LevelChunk.Side;
        var dstH = bounds.DepthChunks * LevelChunk.Side;
        var ox = bounds.MinChunk.X * LevelChunk.Side;
        var oz = bounds.MinChunk.Y * LevelChunk.Side;
        ReadOnlySpan<byte> ids = [rMat, gMat, bMat, aMat];
        var changes = new List<(Vector2i Coord, LevelChunk? Before, LevelChunk? After)>();

        for (var cz = bounds.MinChunk.Y; cz < bounds.MaxChunk.Y; cz++)
        for (var cx = bounds.MinChunk.X; cx < bounds.MaxChunk.X; cx++)
        {
            var coord = new Vector2i(cx, cz);
            var before = level.TryGetChunk(coord);
            var (heights, surfaces) = before is not null ? before.CloneBuffers() : LevelChunk.CreateEmptyBuffers();

            for (var lz = 0; lz < LevelChunk.Side; lz++)
            for (var lx = 0; lx < LevelChunk.Side; lx++)
            {
                var gx = cx * LevelChunk.Side + lx - ox;
                var gz = cz * LevelChunk.Side + lz - oz;
                var sx = Math.Clamp((int)MathF.Floor((gx + 0.5f) / dstW * srcW), 0, srcW - 1);
                var sy = Math.Clamp((int)MathF.Floor((gz + 0.5f) / dstH * srcH), 0, srcH - 1);
                var px = pixels[sy * srcW + sx];
                Span<float> w = [px.R / 255f, px.G / 255f, px.B / 255f, px.A / 255f];
                var sum = w[0] + w[1] + w[2] + w[3];
                if (sum <= 1e-4f)
                {
                    surfaces[(lz << 5) | lx] = 0u;
                    continue;
                }

                // Pick the two strongest valid paintable channels.
                int best1 = -1, best2 = -1;
                float w1 = -1f, w2 = -1f;
                for (var c = 0; c < 4; c++)
                {
                    if (w[c] <= 0f || level.Materials[ids[c]] is not { Paintable: true }) continue;
                    if (w[c] > w1) { best2 = best1; w2 = w1; best1 = c; w1 = w[c]; }
                    else if (w[c] > w2) { best2 = c; w2 = w[c]; }
                }
                if (best1 < 0)
                {
                    surfaces[(lz << 5) | lx] = 0u;
                    continue;
                }

                var matA = ids[best1];
                var matB = best2 >= 0 ? ids[best2] : matA;
                var topSum = w1 + MathF.Max(0f, w2);
                var blendB = best2 >= 0 && topSum > 1e-5f
                    ? (byte)Math.Clamp(MathF.Round(w2 / topSum * 255f), 0f, 255f)
                    : (byte)0;
                var cover = (byte)Math.Clamp(MathF.Round(Math.Clamp(sum, 0f, 1f) * 255f), 1f, 255f);
                if (blendB == 0) matB = matA;
                surfaces[(lz << 5) | lx] = LevelChunk.PackSurface(matA, matB, blendB, cover);
            }

            var next = new LevelChunk(coord, heights, surfaces, 0);
            if (level.TrySetChunk(coord, next, heightChanged: false, surfaceChanged: true))
            {
                var after = level.TryGetChunk(coord);
                if (!ReferenceEquals(before, after))
                    changes.Add((coord, before, after));
            }
        }

        return changes.Count > 0 ? new ChunkEditCommand(level, "Import splatmap", changes) : null;
    }

    internal static (int Width, int Height, float[] Values) ReadRawNormalized(string path, bool isFloat32)
    {
        var bytes = File.ReadAllBytes(path);
        var stride = isFloat32 ? 4 : 2;
        if (bytes.Length == 0 || bytes.Length % stride != 0)
            throw new InvalidDataException($"Invalid RAW heightmap size ({bytes.Length} bytes).");
        var count = bytes.Length / stride;
        var side = (int)MathF.Round(MathF.Sqrt(count));
        if (side * side != count)
            throw new InvalidDataException($"RAW heightmap must be square (got {count} samples).");
        var values = new float[count];
        if (isFloat32)
        {
            for (var i = 0; i < count; i++)
                values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4, 4));
        }
        else
        {
            for (var i = 0; i < count; i++)
                values[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2)) * (1f / 65535f);
        }
        return (side, side, values);
    }

    private static (int Width, int Height, float[] Values) ReadRawAbsoluteFloat(string path) =>
        ReadRawNormalized(path, isFloat32: true);

    /// <summary>Writes a standard uncompressed single-channel FLOAT OpenEXR scanline image.</summary>
    public static void WriteExr(string path, int width, int height, ReadOnlySpan<float> values)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);

        // Magic + version 2 (single-part scanline)
        bw.Write(20000630u);
        bw.Write(2u);

        // channels attribute: one FLOAT channel named "Y"
        WriteAttrHeader(bw, "channels", "chlist", 1 + 1 + 16 + 1);
        bw.Write((byte)'Y');
        bw.Write((byte)0);
        bw.Write(2); // FLOAT
        bw.Write(0); // pLinear + reserved
        bw.Write(1); // xSampling
        bw.Write(1); // ySampling
        bw.Write((byte)0); // end of chlist

        WriteAttrHeader(bw, "compression", "compression", 1);
        bw.Write((byte)0); // NO_COMPRESSION

        WriteAttrHeader(bw, "dataWindow", "box2i", 16);
        bw.Write(0); bw.Write(0); bw.Write(width - 1); bw.Write(height - 1);

        WriteAttrHeader(bw, "displayWindow", "box2i", 16);
        bw.Write(0); bw.Write(0); bw.Write(width - 1); bw.Write(height - 1);

        WriteAttrHeader(bw, "lineOrder", "lineOrder", 1);
        bw.Write((byte)0); // INCREASING_Y

        WriteAttrHeader(bw, "pixelAspectRatio", "float", 4);
        bw.Write(1f);

        WriteAttrHeader(bw, "screenWindowCenter", "v2f", 8);
        bw.Write(0f); bw.Write(0f);

        WriteAttrHeader(bw, "screenWindowWidth", "float", 4);
        bw.Write(1f);

        bw.Write((byte)0); // end of header

        var offsetTableStart = fs.Position;
        var scanlineBytes = width * sizeof(float);
        var chunkStride = 8 + scanlineBytes;
        var firstChunkOffset = (ulong)(offsetTableStart + (long)height * 8);
        for (var y = 0; y < height; y++)
            bw.Write(firstChunkOffset + (ulong)y * (ulong)chunkStride);

        var rowBuf = new byte[scanlineBytes];
        for (var y = 0; y < height; y++)
        {
            bw.Write(y);
            bw.Write(scanlineBytes);
            var row = values.Slice(y * width, width);
            for (var x = 0; x < width; x++)
                BinaryPrimitives.WriteSingleLittleEndian(rowBuf.AsSpan(x * 4, 4), row[x]);
            bw.Write(rowBuf);
        }

        static void WriteAttrHeader(BinaryWriter w, string name, string type, int size)
        {
            w.Write(Encoding.ASCII.GetBytes(name));
            w.Write((byte)0);
            w.Write(Encoding.ASCII.GetBytes(type));
            w.Write((byte)0);
            w.Write(size);
        }
    }

    /// <summary>Reads an uncompressed single- or multi-channel FLOAT/HALF scanline OpenEXR image (first channel).</summary>
    public static (int Width, int Height, float[] Values) ReadExr(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.ASCII);

        var magic = br.ReadUInt32();
        if (magic != 20000630u) throw new InvalidDataException("Not an OpenEXR file.");
        _ = br.ReadUInt32(); // version/flags

        int minX = 0, minY = 0, maxX = -1, maxY = -1;
        byte compression = 0;
        var channels = new List<(string Name, int PixelType)>();

        while (true)
        {
            var name = ReadNullTerm(br);
            if (name.Length == 0) break;
            var type = ReadNullTerm(br);
            var size = br.ReadInt32();
            var end = fs.Position + size;

            if (name == "dataWindow" && size == 16)
            {
                minX = br.ReadInt32();
                minY = br.ReadInt32();
                maxX = br.ReadInt32();
                maxY = br.ReadInt32();
            }
            else if (name == "compression" && size >= 1)
            {
                compression = br.ReadByte();
            }
            else if (name == "channels")
            {
                while (fs.Position < end)
                {
                    var chName = ReadNullTerm(br);
                    if (chName.Length == 0) break;
                    var pixelType = br.ReadInt32();
                    _ = br.ReadInt32(); // pLinear + reserved
                    _ = br.ReadInt32(); // xSampling
                    _ = br.ReadInt32(); // ySampling
                    channels.Add((chName, pixelType));
                }
            }
            fs.Position = end;
        }

        if (compression != 0)
            throw new NotSupportedException($"Only uncompressed OpenEXR files are supported (compression={compression}).");
        if (maxX < minX || maxY < minY || channels.Count == 0)
            throw new InvalidDataException("Invalid OpenEXR dataWindow or channels.");

        var width = maxX - minX + 1;
        var height = maxY - minY + 1;
        var offsets = new ulong[height];
        for (var y = 0; y < height; y++)
            offsets[y] = br.ReadUInt64();

        var firstPixelType = channels[0].PixelType; // 1 = HALF, 2 = FLOAT
        var values = new float[width * height];
        for (var y = 0; y < height; y++)
        {
            fs.Position = (long)offsets[y];
            var lineY = br.ReadInt32() - minY;
            var dataSize = br.ReadInt32();
            var raw = br.ReadBytes(dataSize);
            if (lineY < 0 || lineY >= height) continue;
            var dst = lineY * width;
            if (firstPixelType == 2 && raw.Length >= width * 4)
            {
                for (var x = 0; x < width; x++)
                    values[dst + x] = BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(x * 4, 4));
            }
            else if (firstPixelType == 1 && raw.Length >= width * 2)
            {
                for (var x = 0; x < width; x++)
                    values[dst + x] = (float)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(x * 2, 2));
            }
            else
            {
                throw new NotSupportedException($"Unsupported OpenEXR channel pixelType {firstPixelType}.");
            }
        }
        return (width, height, values);

        static string ReadNullTerm(BinaryReader r)
        {
            var sb = new StringBuilder();
            while (true)
            {
                var b = r.ReadByte();
                if (b == 0) return sb.ToString();
                sb.Append((char)b);
            }
        }
    }

    private static float SampleBilinear(float[] src, int srcW, int srcH, int gx, int gz, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
            return src[gz * srcW + gx];
        var u = dstW > 1 ? gx / (float)(dstW - 1) * (srcW - 1) : 0f;
        var v = dstH > 1 ? gz / (float)(dstH - 1) * (srcH - 1) : 0f;
        var x0 = Math.Clamp((int)MathF.Floor(u), 0, srcW - 1);
        var y0 = Math.Clamp((int)MathF.Floor(v), 0, srcH - 1);
        var x1 = Math.Min(x0 + 1, srcW - 1);
        var y1 = Math.Min(y0 + 1, srcH - 1);
        var fx = u - x0;
        var fy = v - y0;
        return float.Lerp(
            float.Lerp(src[y0 * srcW + x0], src[y0 * srcW + x1], fx),
            float.Lerp(src[y1 * srcW + x0], src[y1 * srcW + x1], fx),
            fy);
    }
}
