using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Graph;

public sealed partial class RenderGraph
{
    private sealed class PoolBucket<T>
    {
        public readonly List<T> Items = [];
        public int Used;
    }

    private readonly Dictionary<TransientTexture, PoolBucket<GPUTexture>> _texPool = [];
    private readonly Dictionary<TransientBuffer, PoolBucket<GpuOnlyBuffer>> _bufPool = [];
    private readonly List<PoolBucket<GPUTexture>> _texBuckets = [];
    private readonly List<PoolBucket<GpuOnlyBuffer>> _bufBuckets = [];
    private readonly List<TransientTexture> _staleTextures = [];
    private readonly List<TransientBuffer> _staleBuffers = [];
    private readonly List<GPUTexture?> _resolvedTextures = [];
    private readonly List<GpuBuffer?> _resolvedBuffers = [];
    private readonly List<GpuAccelerationStructure?> _resolvedAccelerationStructures = [];

    internal void PreparePooledResources()
    {
        _resolvedTextures.Clear();
        _resolvedBuffers.Clear();
        _resolvedAccelerationStructures.Clear();
        foreach (var bucket in _texBuckets) bucket.Used = 0;
        foreach (var bucket in _bufBuckets) bucket.Used = 0;

        foreach (var desc in _resources)
        {
            switch (desc.Kind)
            {
                case GraphResourceKind.Texture:
                    _resolvedTextures.Add(ResolvePooledTexture(desc));
                    _resolvedBuffers.Add(null);
                    _resolvedAccelerationStructures.Add(null);
                    break;
                case GraphResourceKind.Buffer:
                    _resolvedTextures.Add(null);
                    _resolvedBuffers.Add(ResolvePooledBuffer(desc));
                    _resolvedAccelerationStructures.Add(null);
                    break;
                case GraphResourceKind.AccelerationStructure:
                    _resolvedTextures.Add(null);
                    _resolvedBuffers.Add(null);
                    _resolvedAccelerationStructures.Add(desc.ImportedAccelerationStructure);
                    break;
                default:
                    _resolvedTextures.Add(null);
                    _resolvedBuffers.Add(null);
                    _resolvedAccelerationStructures.Add(null);
                    break;
            }
        }

        EvictUnused();
    }

    private GPUTexture ResolvePooledTexture(in GraphResourceDesc desc)
    {
        if (desc.IsImported) return desc.ImportedTexture!;

        if (!_texPool.TryGetValue(desc.TextureDesc, out var bucket))
        {
            bucket = new PoolBucket<GPUTexture>();
            _texPool[desc.TextureDesc] = bucket;
            _texBuckets.Add(bucket);
        }
        if (bucket.Used < bucket.Items.Count) return bucket.Items[bucket.Used++];

        var td = desc.TextureDesc;
        var texture = new GPUTexture
        {
            Width = td.Width,
            Height = td.Height,
            Format = td.Format,
            Usage = td.Usage,
            Samples = td.Samples,
            MipmapMode = td.MipmapMode,
            Dimension = td.Dimension,
            DepthOrLayers = td.DepthOrLayers
        };
        bucket.Items.Add(texture);
        bucket.Used++;
        return texture;
    }

    private GpuBuffer ResolvePooledBuffer(in GraphResourceDesc desc)
    {
        if (desc.IsImported) return desc.ImportedBuffer!;

        if (!_bufPool.TryGetValue(desc.BufferDesc, out var bucket))
        {
            bucket = new PoolBucket<GpuOnlyBuffer>();
            _bufPool[desc.BufferDesc] = bucket;
            _bufBuckets.Add(bucket);
        }
        if (bucket.Used < bucket.Items.Count) return bucket.Items[bucket.Used++];

        var buffer = new GpuOnlyBuffer(desc.BufferDesc.Usage, desc.BufferDesc.ByteSize);
        bucket.Items.Add(buffer);
        bucket.Used++;
        return buffer;
    }

    // Frees pooled resources this frame didn't use, such as the old sizes after a resize.
    private void EvictUnused()
    {
        _staleTextures.Clear();
        foreach (var (key, bucket) in _texPool)
            if (bucket.Used == 0) _staleTextures.Add(key);
        foreach (var key in _staleTextures)
        {
            var bucket = _texPool[key];
            foreach (var texture in bucket.Items) texture.Dispose();
            _texPool.Remove(key);
            _texBuckets.Remove(bucket);
        }

        _staleBuffers.Clear();
        foreach (var (key, bucket) in _bufPool)
            if (bucket.Used == 0) _staleBuffers.Add(key);
        foreach (var key in _staleBuffers)
        {
            var bucket = _bufPool[key];
            foreach (var buffer in bucket.Items) buffer.Dispose();
            _bufPool.Remove(key);
            _bufBuckets.Remove(bucket);
        }
    }
}
