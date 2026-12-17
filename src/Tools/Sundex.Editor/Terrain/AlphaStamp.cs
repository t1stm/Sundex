using System.Buffers.Binary;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Sundex.Editor.Terrain;

/// <summary>
///     Grayscale 2D heightmap alpha brush stamp (loaded from 8/16-bit PNG, 16/32-bit RAW, or uncompressed EXR,
///     or created from a procedural preset) with rotated bilinear sampling.
/// </summary>
public sealed class AlphaStamp
{
    private readonly float[] _values;

    public AlphaStamp(string name, int width, int height, float[] values)
    {
        if (width <= 0 || height <= 0 || values.Length != width * height)
            throw new ArgumentException("Invalid stamp dimensions.");
        Name = name;
        Width = width;
        Height = height;
        _values = values;
    }

    public string Name { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Samples the stamp at normalized brush coordinates u, v in [-1, 1] with clockwise rotation in degrees.</summary>
    public float Sample(float u, float v, float rotationDeg = 0f)
    {
        if (rotationDeg != 0f)
        {
            var rad = rotationDeg * (MathF.PI / 180f);
            var c = MathF.Cos(rad);
            var s = MathF.Sin(rad);
            (u, v) = (u * c - v * s, u * s + v * c);
        }

        var su = (u * 0.5f + 0.5f) * (Width - 1);
        var sv = (v * 0.5f + 0.5f) * (Height - 1);
        if (su < 0f || sv < 0f || su > Width - 1 || sv > Height - 1) return 0f;

        var x0 = (int)MathF.Floor(su);
        var y0 = (int)MathF.Floor(sv);
        var x1 = Math.Min(x0 + 1, Width - 1);
        var y1 = Math.Min(y0 + 1, Height - 1);
        var fx = su - x0;
        var fy = sv - y0;

        var a = _values[y0 * Width + x0];
        var b = _values[y0 * Width + x1];
        var c0 = _values[y1 * Width + x0];
        var d = _values[y1 * Width + x1];
        return float.Lerp(float.Lerp(a, b, fx), float.Lerp(c0, d, fx), fy);
    }

    /// <summary>Loads a grayscale stamp from a PNG, RAW (16-bit LE / 32-bit float), or uncompressed EXR file.</summary>
    public static AlphaStamp Load(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(path);
        if (ext is ".raw" or ".r16" or ".r32")
        {
            var (w, h, data) = HeightmapIO.ReadRawNormalized(path, isFloat32: ext == ".r32");
            return new AlphaStamp(name, w, h, data);
        }
        if (ext == ".exr")
        {
            var (w, h, data) = HeightmapIO.ReadExr(path);
            NormalizeInPlace(data);
            return new AlphaStamp(name, w, h, data);
        }

        using var img = Image.Load<L16>(path);
        var values = new float[img.Width * img.Height];
        img.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                var rowBase = y * accessor.Width;
                for (var x = 0; x < accessor.Width; x++)
                    values[rowBase + x] = row[x].PackedValue * (1f / 65535f);
            }
        });
        return new AlphaStamp(name, img.Width, img.Height, values);
    }

    public static AlphaStamp CreatePreset(string presetName, int size = 64)
    {
        var values = new float[size * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var u = (x / (float)(size - 1)) * 2f - 1f;
            var v = (y / (float)(size - 1)) * 2f - 1f;
            var r = MathF.Sqrt(u * u + v * v);
            float h = presetName.ToLowerInvariant() switch
            {
                "crater" => r >= 1f ? 0f : (r < 0.55f ? -(1f - (r / 0.55f) * (r / 0.55f)) * 0.7f
                    : MathF.Sin((r - 0.55f) / 0.45f * MathF.PI) * 0.45f),
                "mesa" => r >= 1f ? 0f : r <= 0.55f ? 1f : 1f - Smooth((r - 0.55f) / 0.45f),
                "ridge" => r >= 1f ? 0f : MathF.Max(0f, 1f - MathF.Abs(v) * 1.4f) * (1f - Smooth(MathF.Max(0f, r - 0.2f) / 0.8f)),
                _ => r >= 1f ? 0f : 1f - r // cone
            };
            values[y * size + x] = h;
        }
        return new AlphaStamp(presetName, size, size, values);

        static float Smooth(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }

    private static void NormalizeInPlace(float[] values)
    {
        if (values.Length == 0) return;
        float min = float.MaxValue, max = float.MinValue;
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] < min) min = values[i];
            if (values[i] > max) max = values[i];
        }
        var span = max - min;
        if (span <= 1e-6f) return;
        if (min >= 0f && max <= 1f) return;
        var inv = 1f / span;
        for (var i = 0; i < values.Length; i++)
            values[i] = (values[i] - min) * inv;
    }
}
