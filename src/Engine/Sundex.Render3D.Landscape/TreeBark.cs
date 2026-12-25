using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     The tiling bark of oak and spruce trees, laid out once by compute shaders: its relief, normals and occlusion, and the tone of
///     each plate. The colours come from the bark material when it's drawn, so changing them needs no new bake.
/// </summary>
internal sealed class TreeBark : IDisposable
{
    // A piece is 1 m wide and 2 m high (BarkTile in tree_bark.slang), so a texel is about 1 mm.
    private const int Width = 1024;
    private const int Height = 2048;
    private const int MipLevels = 11;

    private readonly ComputePipeline _height;
    private readonly ComputePipeline _surface;
    private readonly ComputePipeline _mips;
    private readonly GPUTexture _oak = Create(TextureFormat.Rgba8Unorm, MipLevels);
    private readonly GPUTexture _oakTone = Create(TextureFormat.R8Unorm, MipLevels);
    private readonly GPUTexture _spruce = Create(TextureFormat.Rgba8Unorm, MipLevels);
    private readonly GPUTexture _spruceTone = Create(TextureFormat.R8Unorm, MipLevels);
    private bool _baked;

    public TreeBark(ShaderPool shaders)
    {
        _height = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/tree_bark_height")) { Sliced = true };
        _surface = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/tree_bark_surface")) { Sliced = true };
        _mips = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/tree_bark_mips"));
    }

    public void Bake(ICommandList cmd)
    {
        if (_baked) return;
        _baked = true;
        cmd.PushLabel("Procedural bark");
        using var height = Create(TextureFormat.R32Float, 1, TextureUsage.Storage);
        Bake(cmd, 0u, height, _oak, _oakTone);
        Bake(cmd, 2u, height, _spruce, _spruceTone);
        cmd.PopLabel();
    }

    private void Bake(ICommandList cmd, uint species, GPUTexture height, GPUTexture surface, GPUTexture tone)
    {
        cmd.SetComputePipeline(_height);
        cmd.SetStorageTexture(2, height);
        cmd.SetStorageTexture(3, tone);
        cmd.PushConstants(species);
        cmd.Dispatch(Width / 8, Height / 8);

        cmd.SetComputePipeline(_surface);
        cmd.SetStorageTexture(2, height);
        cmd.SetStorageTexture(3, surface);
        cmd.PushConstants(species);
        cmd.Dispatch(Width / 8, Height / 8);

        cmd.SetComputePipeline(_mips);
        for (var mip = 1; mip < MipLevels; mip++)
        {
            cmd.SetStorageTexture(2, surface, mip);
            cmd.SetStorageTexture(3, tone, mip);
            cmd.SetStorageTexture(4, surface, mip - 1);
            cmd.SetStorageTexture(5, tone, mip - 1);
            // The levels seen from far away would shimmer.
            cmd.PushConstants(mip <= 3 ? 0.6f : 0.2f);
            cmd.Dispatch(((Width >> mip) + 7) / 8, ((Height >> mip) + 7) / 8);
        }
    }

    /// <summary>Binds the bark for a pass that draws stems for the camera, with its tones if the pass shades them.</summary>
    public void Bind(ICommandList cmd, bool shaded)
    {
        cmd.SetTexture(17, _oak, Sampler.AnisotropicRepeat);
        cmd.SetTexture(19, _spruce, Sampler.AnisotropicRepeat);
        if (!shaded) return;
        cmd.SetTexture(18, _oakTone, Sampler.AnisotropicRepeat);
        cmd.SetTexture(20, _spruceTone, Sampler.AnisotropicRepeat);
    }

    private static GPUTexture Create(TextureFormat format, int mipLevels,
        TextureUsage usage = TextureUsage.Storage | TextureUsage.Sampled) => new()
    {
        Width = Width,
        Height = Height,
        MipLevels = mipLevels,
        Format = format,
        Usage = usage
    };

    public void Dispose()
    {
        _oak.Dispose();
        _oakTone.Dispose();
        _spruce.Dispose();
        _spruceTone.Dispose();
    }
}
