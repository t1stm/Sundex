using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Core.Renderer.Planes;

/// <summary>
///     Render targets by size, least recently used first, so a few sizes serve every frame without
///     allocating. <see cref="Rent" /> reuses a size in place; <see cref="Acquire" />/<see cref="Release" />
///     checks out distinct targets so multiple live offscreen captures of the same size never collide.
///     Past the capacity, the oldest idle target is disposed.
/// </summary>
public sealed class RenderTargetPool(int capacity)
{
    private readonly List<GPUTexture> _textures = [];

    public GPUTexture Rent(Vector2i size)
    {
        GPUTexture? texture = null;
        for (var index = 0; index < _textures.Count; index++)
        {
            if (_textures[index].Width != size.X || _textures[index].Height != size.Y) continue;
            texture = _textures[index];
            _textures.RemoveAt(index);
            break;
        }

        if (texture is null)
        {
            texture = Create(size);
            if (_textures.Count == capacity)
            {
                _textures[0].Dispose();
                _textures.RemoveAt(0);
            }
        }

        _textures.Add(texture);
        return texture;
    }

    /// <summary>Checks out a texture of <paramref name="size" />, removing it from the idle pool until <see cref="Release" />.</summary>
    public GPUTexture Acquire(Vector2i size)
    {
        for (var index = _textures.Count - 1; index >= 0; index--)
        {
            if (_textures[index].Width != size.X || _textures[index].Height != size.Y) continue;
            var texture = _textures[index];
            _textures.RemoveAt(index);
            return texture;
        }

        return Create(size);
    }

    /// <summary>Returns a checked-out texture to the idle pool, disposing the oldest idle target past capacity.</summary>
    public void Release(GPUTexture texture)
    {
        if (_textures.Count >= capacity)
        {
            _textures[0].Dispose();
            _textures.RemoveAt(0);
        }

        _textures.Add(texture);
    }

    /// <summary>Disposes every idle texture, for a new graphics context.</summary>
    public void Clear()
    {
        foreach (var texture in _textures) texture.Dispose();
        _textures.Clear();
    }

    private static GPUTexture Create(Vector2i size) => new()
    {
        Width = Math.Max(1, size.X),
        Height = Math.Max(1, size.Y),
        Usage = TextureUsage.Sampled | TextureUsage.RenderTarget,
        MipmapMode = MipmapMode.Disabled
    };
}
