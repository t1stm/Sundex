using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Measured heights, and how much forest there is, on a coarse square grid that replaces a level's generated ground
///     inside a rectangle. Around the rectangle a margin leads over to the generated ground. Immutable.
/// </summary>
/// <remarks>
///     Samples hold cubic B-spline coefficients as height steps in the low 16 bits. The high 16 say where forest is in
///     the 4 by 4 cells between a sample and the next ones along X and Z, a bit each.
///     <c>level_data.slang</c> reads the same words the same way.
/// </remarks>
public sealed class RealGround
{
    public const int MaxSide = 8192;
    public const float DefaultMargin = 4000f;

    /// <summary>Forest cells to a sample, along each side.</summary>
    public const int ForestCells = 4;

    private const uint Magic = 0x44_4E_52_47; // "GRND"
    private const uint Version = 1;

    /// <summary>How far the generated ground and the small relief added to the grid reach above and below it, in metres.</summary>
    private const float ReliefHeadroom = 12f;

    private readonly uint[] _samples;
    private byte[]? _encoded;

    private RealGround(uint[] samples, int width, int depth, Vector2 origin, float spacing, int marginCells,
        float minHeight, float heightStep, float lift, bool hasForest)
    {
        _samples = samples;
        Width = width;
        Depth = depth;
        Origin = origin;
        Spacing = spacing;
        MarginCells = marginCells;
        MinHeight = minHeight;
        HeightStep = heightStep;
        Lift = lift;
        HasForest = hasForest;
        InvSpacing = 1f / spacing;
        Margin = marginCells * spacing;
        InnerMin = origin + new Vector2(Margin);
        InnerMax = origin + new Vector2((width - 1) * spacing - Margin, (depth - 1) * spacing - Margin);
    }

    public ReadOnlySpan<uint> Samples => _samples;

    /// <summary>Samples along X and Z, margin included.</summary>
    public int Width { get; }

    public int Depth { get; }

    /// <summary>World XZ of the first sample.</summary>
    public Vector2 Origin { get; }

    /// <summary>Metres between samples.</summary>
    public float Spacing { get; }

    public int MarginCells { get; }
    public float MinHeight { get; }
    public float HeightStep { get; }

    /// <summary>How high the generated ground around the rectangle is raised, in metres.</summary>
    public float Lift { get; }

    /// <summary>Whether the samples say where forest is. Without it, the generator decides.</summary>
    public bool HasForest { get; }

    /// <summary>The rectangle the measured heights cover, in world XZ.</summary>
    public Vector2 InnerMin { get; }

    public Vector2 InnerMax { get; }
    internal float InvSpacing { get; }
    internal float Margin { get; }

    /// <summary>Heights the level's ground stays inside before sculpting.</summary>
    public LevelHeightRange HeightRange => new(
        MathF.Floor(MathF.Min(MinHeight - ReliefHeadroom, Lift + Level.MinSculptHeight)),
        MathF.Ceiling(MathF.Max(MinHeight + 65535f * HeightStep + ReliefHeadroom, Lift + Level.MaxSculptHeight)));

    /// <summary>
    ///     Builds the grid from <paramref name="width" /> by <paramref name="depth" /> heights in metres, rows along X and
    ///     the first one at the lowest Z (north), and optionally where forest is: <see cref="ForestCells" /> times as many
    ///     values each way, starting at the same place, that are not 0 where trees stand.
    /// </summary>
    /// <param name="origin">World XZ of the first height.</param>
    public static RealGround Create(ReadOnlySpan<float> heights, ReadOnlySpan<byte> forest, int width, int depth,
        Vector2 origin, float spacing, float margin = DefaultMargin)
    {
        if (width < 4 || depth < 4) throw new ArgumentException("The grid needs at least 4 by 4 heights.");
        if (heights.Length != width * depth) throw new ArgumentException("Wrong number of heights.", nameof(heights));
        if (!forest.IsEmpty && forest.Length != heights.Length * ForestCells * ForestCells)
            throw new ArgumentException("Wrong number of forest values.", nameof(forest));
        if (!(spacing > 0f) || !float.IsFinite(spacing)) throw new ArgumentOutOfRangeException(nameof(spacing));
        foreach (var height in heights)
            if (!float.IsFinite(height))
                throw new ArgumentException("Heights must be finite.", nameof(heights));

        var cells = Math.Max(2, (int)MathF.Ceiling(margin / spacing));
        var paddedWidth = width + 2 * cells;
        var paddedDepth = depth + 2 * cells;
        if (paddedWidth > MaxSide || paddedDepth > MaxSide)
            throw new ArgumentException($"The grid is over {MaxSide} samples a side with its margin.");

        var source = heights.ToArray();
        var trees = forest.ToArray();
        var padded = new float[paddedWidth * paddedDepth];
        var samples = new uint[padded.Length];
        Parallel.For(0, paddedDepth, z =>
        {
            for (var x = 0; x < paddedWidth; x++)
            {
                var i = z * paddedWidth + x;
                padded[i] = Spread(source, width, depth, x - cells, z - cells);
                if (trees.Length > 0) samples[i] = ForestBits(trees, width, depth, x - cells, z - cells) << 16;
            }
        });

        double edge = 0;
        for (var x = 0; x < width; x++) edge += source[x] + source[(depth - 1) * width + x];
        for (var z = 0; z < depth; z++) edge += source[z * width] + source[z * width + width - 1];
        var lift = (float)(edge / (2.0 * (width + depth)));

        ToSplineCoefficients(padded, paddedWidth, paddedDepth);
        float min = float.MaxValue, max = float.MinValue;
        foreach (var c in padded)
        {
            min = MathF.Min(min, c);
            max = MathF.Max(max, c);
        }
        var step = MathF.Max((max - min) / 65535f, 1e-4f);
        for (var i = 0; i < samples.Length; i++)
            samples[i] |= (uint)Math.Clamp(MathF.Round((padded[i] - min) / step), 0f, 65535f);

        return new RealGround(samples, paddedWidth, paddedDepth, origin - new Vector2(cells * spacing), spacing, cells,
            min, step, lift, trees.Length > 0);
    }

    /// <summary>
    ///     The value at a cell, or beyond the edge the average along a stretch of it that widens with the distance, so
    ///     ridges and valleys that reach the edge fan out.
    /// </summary>
    private static float Spread(float[] values, int width, int depth, int x, int z)
    {
        var outX = Math.Max(Math.Max(-x, x - (width - 1)), 0);
        var outZ = Math.Max(Math.Max(-z, z - (depth - 1)), 0);
        if (outX == 0 && outZ == 0) return values[z * width + x];
        var reach = MathF.Sqrt(outX * outX + outZ * outZ) * 0.35f;
        var sum = 0f;
        for (var j = -2; j <= 2; j++)
        for (var i = -2; i <= 2; i++)
        {
            var px = Math.Clamp(x + i * 0.5f * reach, 0f, width - 1f);
            var pz = Math.Clamp(z + j * 0.5f * reach, 0f, depth - 1f);
            var x0 = Math.Min((int)px, width - 2);
            var z0 = Math.Min((int)pz, depth - 2);
            var at = z0 * width + x0;
            sum += float.Lerp(float.Lerp(values[at], values[at + 1], px - x0),
                float.Lerp(values[at + width], values[at + width + 1], px - x0), pz - z0);
        }
        return sum / 25f;
    }

    /// <summary>The forest cells of a sample. Beyond the edge the forest is mirrored.</summary>
    private static uint ForestBits(byte[] trees, int width, int depth, int x, int z)
    {
        var bits = 0u;
        for (var j = 0; j < ForestCells; j++)
        for (var i = 0; i < ForestCells; i++)
        {
            var at = Mirror(z * ForestCells + j, depth * ForestCells) * width * ForestCells
                     + Mirror(x * ForestCells + i, width * ForestCells);
            if (trees[at] != 0) bits |= 1u << (j * ForestCells + i);
        }
        return bits;

        static int Mirror(int at, int count)
        {
            at = ((at % (2 * count)) + 2 * count) % (2 * count);
            return at < count ? at : 2 * count - 1 - at;
        }
    }

    /// <summary>Turns values into the coefficients whose cubic B-spline goes through them.</summary>
    private static void ToSplineCoefficients(float[] values, int width, int depth)
    {
        Parallel.For(0, depth, z => Filter(values, z * width, 1, width));
        Parallel.For(0, width, x => Filter(values, x, width, depth));

        static void Filter(float[] v, int start, int stride, int count)
        {
            const double pole = -0.26794919243112270; // sqrt(3) - 2
            var c = new double[count];
            for (var i = 0; i < count; i++) c[i] = v[start + i * stride] * 6.0;
            double first = 0, weight = 1;
            for (var i = 0; i < Math.Min(count, 32); i++, weight *= pole) first += c[i] * weight;
            c[0] = first;
            for (var i = 1; i < count; i++) c[i] += pole * c[i - 1];
            c[count - 1] = pole / (pole * pole - 1.0) * (c[count - 1] + pole * c[count - 2]);
            for (var i = count - 2; i >= 0; i--) c[i] = pole * (c[i + 1] - c[i]);
            for (var i = 0; i < count; i++) v[start + i * stride] = (float)c[i];
        }
    }

    /// <summary>1 inside the rectangle, falling to 0 across the margin.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float WeightAt(float x, float z)
    {
        var dx = MathF.Max(MathF.Max(InnerMin.X - x, x - InnerMax.X), 0f);
        var dz = MathF.Max(MathF.Max(InnerMin.Y - z, z - InnerMax.Y), 0f);
        if (dx == 0f && dz == 0f) return 1f;
        var t = MathF.Min(MathF.Sqrt(dx * dx + dz * dz) / Margin, 1f);
        return 1f - t * t * t * (t * (t * 6f - 15f) + 10f);
    }

    /// <summary>The measured height at world XZ and how steep it is there, as rise over run.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float HeightAt(float x, float z, out float slope)
    {
        var gx = (x - Origin.X) * InvSpacing;
        var gz = (z - Origin.Y) * InvSpacing;
        var fx = MathF.Floor(gx);
        var fz = MathF.Floor(gz);
        int ix = (int)fx, iz = (int)fz;
        fx = gx - fx;
        fz = gz - fz;
        Vector4 wx = Weights(fx), wz = Weights(fz), dx = Slopes(fx), dz = Slopes(fz);

        // Relative to one of the samples, which keeps the sums exact to well under a millimetre.
        var middle = HeightSteps(ix, iz);
        float h = 0f, sx = 0f, sz = 0f;
        for (var j = 0; j < 4; j++)
        {
            float a = HeightSteps(ix - 1, iz + j - 1) - middle, b = HeightSteps(ix, iz + j - 1) - middle;
            float c = HeightSteps(ix + 1, iz + j - 1) - middle, d = HeightSteps(ix + 2, iz + j - 1) - middle;
            var row = a * wx.X + b * wx.Y + c * wx.Z + d * wx.W;
            h += row * wz[j];
            sz += row * dz[j];
            sx += (a * dx.X + b * dx.Y + c * dx.Z + d * dx.W) * wz[j];
        }
        slope = MathF.Sqrt(sx * sx + sz * sz) * HeightStep * InvSpacing;
        return MinHeight + middle * HeightStep + h * HeightStep;
    }

    /// <summary>Forest cover at world XZ, 0 to 1, blended between the nearest forest cells.</summary>
    public float ForestAt(float x, float z)
    {
        var gx = (x - Origin.X) * InvSpacing * ForestCells - 0.5f;
        var gz = (z - Origin.Y) * InvSpacing * ForestCells - 0.5f;
        var fx = MathF.Floor(gx);
        var fz = MathF.Floor(gz);
        int ix = (int)fx, iz = (int)fz;
        fx = gx - fx;
        fz = gz - fz;
        return float.Lerp(float.Lerp(Cover(ix, iz), Cover(ix + 1, iz), fx),
            float.Lerp(Cover(ix, iz + 1), Cover(ix + 1, iz + 1), fx), fz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Sample(int x, int z) =>
        _samples[Math.Clamp(z, 0, Depth - 1) * Width + Math.Clamp(x, 0, Width - 1)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float HeightSteps(int x, int z) => Sample(x, z) & 0xFFFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Cover(int x, int z) => (Sample(x >> 2, z >> 2) >> (16 + (z & 3) * ForestCells + (x & 3))) & 1u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Weights(float t)
    {
        var s = 1f - t;
        return new Vector4(s * s * s, (3f * t - 6f) * t * t + 4f, (3f * s - 6f) * s * s + 4f, t * t * t) * (1f / 6f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector4 Slopes(float t)
    {
        var s = 1f - t;
        return new Vector4(-0.5f * s * s, (1.5f * t - 2f) * t, (2f - 1.5f * s) * s, 0.5f * t * t);
    }

    /// <summary>Whether two grids hold the same ground.</summary>
    public static bool Same(RealGround? a, RealGround? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.Width == b.Width && a.Depth == b.Depth
                                  && a.Origin == b.Origin && a.Spacing == b.Spacing && a.MarginCells == b.MarginCells
                                  && a.MinHeight == b.MinHeight && a.HeightStep == b.HeightStep && a.Lift == b.Lift
                                  && a.HasForest == b.HasForest && a._samples.AsSpan().SequenceEqual(b._samples));

    /// <summary>The file contents: a header, then each byte of the samples in a plane of its own, compressed.</summary>
    public byte[] Encode()
    {
        if (_encoded is { } done) return done;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(Width);
            writer.Write(Depth);
            writer.Write(MarginCells);
            writer.Write(HasForest ? 1 : 0);
            writer.Write(Origin.X);
            writer.Write(Origin.Y);
            writer.Write(Spacing);
            writer.Write(MinHeight);
            writer.Write(HeightStep);
            writer.Write(Lift);
        }
        var count = _samples.Length;
        var planes = new byte[count * 4];
        for (var i = 0; i < count; i++)
        {
            // Heights as the difference from what their neighbours suggest, which is small.
            var delta = (ushort)((ushort)_samples[i] - Predict(_samples, i));
            planes[i] = (byte)delta;
            planes[count + i] = (byte)(delta >> 8);
            planes[2 * count + i] = (byte)(_samples[i] >> 16);
            planes[3 * count + i] = (byte)(_samples[i] >> 24);
        }
        using (var brotli = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            brotli.Write(planes);
        return _encoded = stream.ToArray();
    }

    /// <summary>Reads what <see cref="Encode" /> wrote, throwing <see cref="InvalidDataException" /> for anything else.</summary>
    public static RealGround Decode(byte[] file)
    {
        const int headerBytes = 48;
        if (file.Length < headerBytes) throw new InvalidDataException("The ground file is cut short.");
        var ints = MemoryMarshal.Cast<byte, int>(file.AsSpan(0, headerBytes));
        var floats = MemoryMarshal.Cast<byte, float>(file.AsSpan(0, headerBytes));
        if ((uint)ints[0] != Magic) throw new InvalidDataException("Not a ground file.");
        if ((uint)ints[1] != Version) throw new InvalidDataException($"Unknown ground file version {ints[1]}.");
        int width = ints[2], depth = ints[3], margin = ints[4];
        if (width is < 8 or > MaxSide || depth is < 8 or > MaxSide || margin < 2
            || 2 * margin > Math.Min(width, depth) - 4)
            throw new InvalidDataException("The ground file has an invalid size.");
        for (var i = 6; i < 12; i++)
            if (!float.IsFinite(floats[i]))
                throw new InvalidDataException("The ground file has invalid numbers.");
        if (floats[8] <= 0f || floats[10] <= 0f) throw new InvalidDataException("The ground file has invalid numbers.");
        var hasForest = ints[5] != 0;
        var origin = new Vector2(floats[6], floats[7]);
        float spacing = floats[8], minHeight = floats[9], step = floats[10], lift = floats[11];

        var count = width * depth;
        var planes = new byte[count * 4];
        try
        {
            using var brotli = new BrotliStream(new MemoryStream(file, headerBytes, file.Length - headerBytes), CompressionMode.Decompress);
            brotli.ReadExactly(planes);
            if (brotli.ReadByte() >= 0) throw new InvalidDataException("The ground file is too long.");
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("The ground file is cut short.", e);
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidDataException("The ground file is damaged.", e);
        }
        var samples = new uint[count];
        for (var i = 0; i < count; i++)
            samples[i] = (ushort)(Predict(samples, i) + planes[i] + (planes[count + i] << 8)) | ((uint)planes[2 * count + i] << 16)
                         | ((uint)planes[3 * count + i] << 24);
        return new RealGround(samples, width, depth, origin, spacing, margin, minHeight, step, lift, hasForest)
        {
            _encoded = file
        };

        ushort Predict(uint[] values, int i) => RealGround.Predict(values, i, width);
    }

    private ushort Predict(uint[] values, int i) => Predict(values, i, Width);

    private static ushort Predict(uint[] values, int i, int width)
    {
        var x = i % width;
        if (i < width) return x == 0 ? (ushort)0 : (ushort)values[i - 1];
        return x == 0 ? (ushort)values[i - width] : (ushort)(values[i - 1] + values[i - width] - values[i - width - 1]);
    }
}
