using System.Runtime.InteropServices;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private const int ShadowTilesPerSide = ShadowCascades.Resolution / 32;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShadowTilePush
    {
        public uint Cascade, TilesPerSide, Pad0, Pad1;
    }

    // Decides whether this frame builds tiles, and whether the lit shaders may read them.
    private void PrepareShadowTiles()
    {
        _buildShadowTiles = ShadowTiles && _drawnCascades != 0;
        if (!ShadowTiles)
        {
            // A cascade drawn meanwhile would leave its tiles behind.
            _shadowTilesReady = false;
            _shadowTilesRaw?.Dispose();
            _shadowTilesRaw = null;
            _shadowTiles?.Dispose();
            _shadowTiles = null;
            _shadowTilesIndex = -1;
            return;
        }
        if (_shadowTiles is null)
        {
            _shadowTilesRaw = CreateShadowTiles();
            _shadowTiles = CreateShadowTiles();
            _shadowTilesIndex = _device.RegisterBindless(_shadowTiles);
        }
        if (_shadowTilesIndex < 0) _buildShadowTiles = false;
        // Until a frame draws every cascade, some tiles may be missing.
        if (_buildShadowTiles && _drawnCascades == AllCascades) _shadowTilesReady = true;
    }

    private static GPUTexture CreateShadowTiles() => new()
    {
        Width = ShadowTilesPerSide * ShadowCascades.CascadeCount,
        Height = ShadowTilesPerSide,
        Format = TextureFormat.Rgba32Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    private void BuildShadowTiles(ICommandList cmd, GPUTexture shadowMap)
    {
        cmd.SetComputePipeline(_shadowTilesPipeline ??= new ComputePipeline(_shaders.ShadowTiles));
        cmd.SetTexture(2, shadowMap, Sampler.NearestClamp);
        cmd.SetStorageTexture(3, _shadowTilesRaw!);
        for (var c = 0; c < ShadowCascades.CascadeCount; c++)
        {
            if ((_drawnCascades & (1u << c)) == 0) continue;
            cmd.PushConstants(new ShadowTilePush { Cascade = (uint)c, TilesPerSide = ShadowTilesPerSide });
            cmd.Dispatch(ShadowTilesPerSide, ShadowTilesPerSide);
        }

        cmd.SetComputePipeline(_shadowTilesWidenPipeline ??= new ComputePipeline(_shaders.ShadowTilesWiden));
        cmd.SetStorageTexture(3, _shadowTilesRaw!);
        cmd.SetStorageTexture(4, _shadowTiles!);
        cmd.PushConstants(new ShadowTilePush { TilesPerSide = ShadowTilesPerSide });
        cmd.Dispatch(ShadowTilesPerSide / 8, ShadowTilesPerSide / 8, ShadowCascades.CascadeCount);
    }
}
