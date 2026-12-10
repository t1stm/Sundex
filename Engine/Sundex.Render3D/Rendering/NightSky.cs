using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>
///     What the celestial sky draws beyond the atmosphere: the moon's albedo map, the Milky Way, and the stars of
///     the Yale Bright Star Catalogue with the planets after them. Built the first time a scene has a
///     <see cref="CelestialSky" />.
/// </summary>
/// <remarks>
///     Assets/Sky holds the sources. lroc_color_512.png is NASA SVS's CGI Moon Kit lroc_color_2k.jpg resized in
///     linear light; milkyway_2020_2k.png is the Deep Star Maps 2020 milkyway_2020_4k.exr, which leaves out the
///     Hipparcos and Tycho stars, halved and encoded as sRGB:
///     <c>magick milkyway_2020_4k.exr -set colorspace RGB -resize 2048x1024 -colorspace sRGB -depth 8 -strip milkyway_2020_2k.png</c>.
///     bsc5.dat.gz is the catalogue's fixed-width text from http://tdc-www.harvard.edu/catalogs/bsc5.dat.gz, laid
///     out as CDS's V/50 ReadMe describes it.
/// </remarks>
internal sealed class NightSky : IDisposable
{
    private const int MaxPlanets = 8;
    private const float HiddenMagnitude = 99f;

    [StructLayout(LayoutKind.Sequential)]
    private struct Star
    {
        public Vector4 EquatorialMagnitude;
        public Vector4 ColorSeed;
    }

    private readonly GpuBuffer<Star>.WithCPUCache _stars = new(BufferUsage.Storage);
    private readonly int _catalogueCount;
    private readonly Image<Rgba32> _moonImage;
    private readonly Image<Rgba32> _milkyWayImage;

    public NightSky(Render3DShaders shaders)
    {
        Pipeline = new Pipeline(new PipelineDescription(shaders.Stars, [], BlendMode.Additive)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual)
        });

        (_moonImage, Moon) = LoadTexture("lroc_color_512.png");
        (_milkyWayImage, MilkyWay) = LoadTexture("milkyway_2020_2k.png");
        MoonMeanAlbedo = MeanLinearLuminance(_moonImage);

        var stars = ReadCatalogue();
        _catalogueCount = stars.Count;
        for (var i = 0; i < MaxPlanets; i++)
            stars.Add(new Star { EquatorialMagnitude = new Vector4(0f, 0f, 1f, HiddenMagnitude) });
        _stars.SetData(CollectionsMarshal.AsSpan(stars));
    }

    public Pipeline Pipeline { get; }
    public GPUTexture Moon { get; }
    public GPUTexture MilkyWay { get; }
    public GpuBuffer Stars => _stars;

    /// <summary>The moon map's mean linear luminance, so its albedo can scale a mean disc radiance.</summary>
    public float MoonMeanAlbedo { get; }

    /// <summary>The number of points to draw: the catalogue, then the planets.</summary>
    public int PointCount { get; private set; }

    /// <summary>Writes the planets after the catalogue, uploading only those that moved.</summary>
    public void SetPlanets(IReadOnlyList<SkyPoint>? planets)
    {
        var count = Math.Min(planets?.Count ?? 0, MaxPlanets);
        for (var i = 0; i < MaxPlanets; i++)
        {
            var star = i < count
                ? ToStar(planets![i].Equatorial, planets[i].Magnitude, planets[i].ColorIndex, 0.5f + i * 0.0625f)
                : new Star { EquatorialMagnitude = new Vector4(0f, 0f, 1f, HiddenMagnitude) };
            if (!_stars[_catalogueCount + i].Equals(star)) _stars[_catalogueCount + i] = star;
        }
        PointCount = _catalogueCount + count;
    }

    private static List<Star> ReadCatalogue()
    {
        using var stream = Resource("bsc5.dat.gz");
        using var reader = new StreamReader(new GZipStream(stream, CompressionMode.Decompress));
        var stars = new List<Star>(9110);
        var random = new Random(5);
        while (reader.ReadLine() is { } line)
        {
            // Byte columns from the catalogue's ReadMe; a few entries (novae, clusters) carry no J2000 position.
            if (line.Length < 107 || string.IsNullOrWhiteSpace(line[75..77]) || string.IsNullOrWhiteSpace(line[102..107])) continue;
            var ra = (Number(line[75..77]) + Number(line[77..79]) / 60.0 + Number(line[79..83]) / 3600.0) * Math.PI / 12.0;
            var dec = (Number(line[84..86]) + Number(line[86..88]) / 60.0 + Number(line[88..90]) / 3600.0) * Math.PI / 180.0;
            if (line[83] == '-') dec = -dec;
            // A Sun-like colour where the catalogue has none.
            var colorIndex = line.Length >= 114 && !string.IsNullOrWhiteSpace(line[109..114]) ? (float)Number(line[109..114]) : 0.65f;
            var direction = new Vector3((float)(Math.Cos(dec) * Math.Cos(ra)), (float)(Math.Cos(dec) * Math.Sin(ra)), (float)Math.Sin(dec));
            stars.Add(ToStar(direction, (float)Number(line[102..107]), colorIndex, random.NextSingle()));
        }
        return stars;

        static double Number(string field) => double.Parse(field, CultureInfo.InvariantCulture);
    }

    private static Star ToStar(Vector3 equatorial, float magnitude, float colorIndex, float seed) => new()
    {
        EquatorialMagnitude = new Vector4(equatorial, magnitude),
        ColorSeed = new Vector4(ColorOf(colorIndex), seed)
    };

    /// <summary>
    ///     A star's linear colour at unit luminance: Ballesteros's temperature from B−V, then Planck's law at the
    ///     sRGB primaries' wavelengths, balanced so 6500 K is white.
    /// </summary>
    private static Vector3 ColorOf(float colorIndex)
    {
        var bv = Math.Clamp(colorIndex, -0.4f, 2.0f);
        var temperature = 4600f * (1f / (0.92f * bv + 1.7f) + 1f / (0.92f * bv + 0.62f));
        var c = new Vector3(Planck(610e-9f, temperature) / Planck(610e-9f, 6500f), Planck(550e-9f, temperature) / Planck(550e-9f, 6500f),
            Planck(465e-9f, temperature) / Planck(465e-9f, 6500f));
        return c / (0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z);

        static float Planck(float wavelength, float kelvin) =>
            1f / (MathF.Pow(wavelength * 1e6f, 5f) * (MathF.Exp(1.4388e-2f / (wavelength * kelvin)) - 1f));
    }

    private static (Image<Rgba32>, GPUTexture) LoadTexture(string name)
    {
        using var stream = Resource(name);
        var image = Image.Load<Rgba32>(stream);
        var texture = new GPUTexture { Width = image.Width, Height = image.Height, Format = TextureFormat.Rgba8Srgb };
        texture.QueueUploadToGPU(image.Frames.RootFrame);
        return (image, texture);
    }

    private static float MeanLinearLuminance(Image<Rgba32> image)
    {
        double sum = 0;
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
                foreach (var p in rows.GetRowSpan(y))
                    sum += 0.2126 * Linear(p.R) + 0.7152 * Linear(p.G) + 0.0722 * Linear(p.B);
        });
        return (float)(sum / (image.Width * image.Height));

        static double Linear(byte v)
        {
            var c = v / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }

    private static Stream Resource(string name) =>
        typeof(NightSky).Assembly.GetManifestResourceStream($"Sundex.Render3D.Assets.Sky.{name}")
        ?? throw new InvalidOperationException($"The night sky's {name} isn't embedded.");

    public void Dispose()
    {
        Moon.Dispose();
        MilkyWay.Dispose();
        _stars.Dispose();
        _moonImage.Dispose();
        _milkyWayImage.Dispose();
    }
}
