using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Attributes;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;
using Sundex.Engine.Text.Fonts;
using Sundex.Slug;

namespace Sundex.Engine.Text;

[PreloadGraphicsContext]
public class TextProvider(IAssetProvider provider, IFontProvider fontProvider, string fontName)
    : IGamePreloadable, ITextProvider
{
    private static Pipeline _pipeline = null!;

    private readonly GlyphProvider _glyphProvider = new(fontProvider, fontName);

    // ponytail: one texture set per provider, so two providers over one font upload it
    // twice (~7 MiB each). Cache them per SlugFontData if that ever matters.
    private GPUTexture? _curves;
    private GPUTexture? _bands;
    private GPUTexture? _glyphs;
    private SlugFontData? _boundData;
    private volatile bool _uploadPending;

    public IAssetProvider AssetProvider { get; } = provider;

    public static void Preload(AssetProvider assetProvider)
    {
        var shader = assetProvider.ShaderPool.GetOrLoad("Assets/Shaders/Text/Batched");
        var glyphs = new VertexBufferLayout(VertexStepRate.Instance);
        TextCharacter.DescribeLayout(glyphs);
        _pipeline = new Pipeline(new PipelineDescription(shader, [new VertexBufferLayout().Push(VertexFormat.Float, 3), glyphs]));
    }

    public IGlyphProvider GlyphProvider => _glyphProvider;

    private void ScheduleUpload() => _uploadPending = true;

    public void Bind(ICommandList commands)
    {
        var data = _glyphProvider.SlugData;
        if (!ReferenceEquals(_boundData, data))
        {
            if (_boundData is not null) _boundData.GlyphAdded -= ScheduleUpload;
            _boundData = data;
            data.GlyphAdded += ScheduleUpload;
            _uploadPending = true;
        }

        if (_uploadPending || _curves is null || _bands is null || _glyphs is null)
        {
            _uploadPending = false;
            data.ReadTextures((curves, curveRows, bands, bandRows, glyphs, glyphRows) =>
            {
                Upload(ref _curves, curves, curveRows);
                Upload(ref _bands, bands, bandRows);
                Upload(ref _glyphs, glyphs, glyphRows);
            });
        }

        commands.SetPipeline(_pipeline);
        commands.SetTexture(2, _curves!, Sampler.NearestClamp);
        commands.SetTexture(3, _bands!, Sampler.NearestClamp);
        commands.SetTexture(4, _glyphs!, Sampler.NearestClamp);
        RenderMarker.Debug("Bound Slug Textures: ", fontName, MarkerType.Hidden);
    }

    private static void Upload(ref GPUTexture? texture, float[] texels, int rows)
    {
        if (texture is null || texture.Height != rows)
        {
            texture?.Dispose();
            texture = new GPUTexture
            {
                Width = SlugFontData.TextureWidth,
                Height = rows,
                Format = TextureFormat.Rgba32Float,
                MipmapMode = MipmapMode.Disabled
            };
        }

        // The upload needs the pixels in one block, and a band texture (~5 MiB) is past the size
        // ImageSharp otherwise splits into several, unless the app set this globally.
        var configuration = Configuration.Default.Clone();
        configuration.PreferContiguousImageBuffers = true;

        var image = Image.LoadPixelData(configuration, MemoryMarshal.Cast<float, RgbaVector>(texels),
            SlugFontData.TextureWidth, rows);
        texture.QueueUploadToGPU(image.Frames.RootFrame);
    }
}
