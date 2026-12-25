using System.Runtime.InteropServices;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     Tiling bare soil and rock, laid out once by compute shaders: relief, normals and occlusion, and how the colour varies.
///     The colours themselves come from the surface materials when the terrain is drawn, so changing them needs no new bake.
/// </summary>
internal sealed class GroundMaps : IDisposable
{
    private const int Size = 2048;
    private const int MipLevels = 12;
    private const float Tile = 3f; // metres, as in ground_maps.slang along with the depths

    private readonly ComputePipeline _height;
    private readonly ComputePipeline _surface;
    private readonly ComputePipeline _mips;
    private readonly GPUTexture _soil = Create(TextureFormat.Rgba8Unorm, MipLevels);
    private readonly GPUTexture _soilColor = Create(TextureFormat.Rgba8Unorm, MipLevels);
    private readonly GPUTexture _rock = Create(TextureFormat.Rgba8Unorm, MipLevels);
    private readonly GPUTexture _rockColor = Create(TextureFormat.Rgba8Unorm, MipLevels);
    private bool _baked;

    internal GPUTexture Soil => _soil;
    internal GPUTexture Rock => _rock;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BakePush(uint Rock, float Tile, float Depth);

    public GroundMaps(ShaderPool shaders)
    {
        _height = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/ground_bake_height")) { Sliced = true };
        _surface = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/ground_bake_surface")) { Sliced = true };
        _mips = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/ground_bake_mips"));
    }

    public void Bake(ICommandList cmd)
    {
        if (_baked) return;
        _baked = true;
        cmd.PushLabel("Bare ground");
        using var height = Create(TextureFormat.R32Float, 1, TextureUsage.Storage);
        Bake(cmd, new BakePush(0u, Tile, 0.055f), height, _soil, _soilColor);
        Bake(cmd, new BakePush(1u, Tile, 0.16f), height, _rock, _rockColor);
        cmd.PopLabel();
    }

    private void Bake(ICommandList cmd, BakePush push, GPUTexture height, GPUTexture surface, GPUTexture color)
    {
        cmd.SetComputePipeline(_height);
        cmd.SetStorageTexture(2, height);
        cmd.SetStorageTexture(3, color);
        cmd.PushConstants(push);
        cmd.Dispatch(Size / 8, Size / 8);

        cmd.SetComputePipeline(_surface);
        cmd.SetStorageTexture(2, height);
        cmd.SetStorageTexture(3, surface);
        cmd.PushConstants(push);
        cmd.Dispatch(Size / 8, Size / 8);

        cmd.SetComputePipeline(_mips);
        for (var mip = 1; mip < MipLevels; mip++)
        {
            cmd.SetStorageTexture(2, surface, mip);
            cmd.SetStorageTexture(3, color, mip);
            cmd.SetStorageTexture(4, surface, mip - 1);
            cmd.SetStorageTexture(5, color, mip - 1);
            // The levels seen from far away would shimmer.
            cmd.PushConstants(mip <= 4 ? 0.5f : 0.15f);
            cmd.Dispatch(((Size >> mip) + 7) / 8, ((Size >> mip) + 7) / 8);
        }
    }

    public void Bind(ICommandList cmd)
    {
        cmd.SetTexture(24, _soil, Sampler.AnisotropicRepeat);
        cmd.SetTexture(25, _soilColor, Sampler.AnisotropicRepeat);
        cmd.SetTexture(26, _rock, Sampler.AnisotropicRepeat);
        cmd.SetTexture(27, _rockColor, Sampler.AnisotropicRepeat);
    }

    private static GPUTexture Create(TextureFormat format, int mipLevels,
        TextureUsage usage = TextureUsage.Storage | TextureUsage.Sampled) => new()
    {
        Width = Size,
        Height = Size,
        MipLevels = mipLevels,
        Format = format,
        Usage = usage
    };

    public void Dispose()
    {
        _soil.Dispose();
        _soilColor.Dispose();
        _rock.Dispose();
        _rockColor.Dispose();
    }
}
