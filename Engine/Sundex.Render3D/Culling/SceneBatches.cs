using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Scene;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

/// <summary>
///     A scene's instances grouped into batches: one mesh within one bucket (opaque, alpha-tested or blended), in
///     bucket order. Each batch owns a run of instance ID slots as long as its instance count. A batch record
///     holds its first slot, an unused word, its first meshlet and its meshlet count.
/// </summary>
internal sealed class SceneBatches(int bucketCount) : IDisposable
{
    public const int VertexCommandWords = 5;
    public const int MeshCommandWords = 3;

    private int _builtInstances = -1;

    public int BatchCount { get; private set; }
    public int InstanceCount { get; private set; }
    public (int First, int Count)[] Buckets { get; } = new (int, int)[bucketCount];
    public GpuBuffer<uint> InstanceBatch { get; } = Storage(BufferUsage.Storage);
    public GpuBuffer<uint> Batches { get; } = Storage(BufferUsage.Storage);
    public GpuBuffer<uint> VertexTemplate { get; } = Storage(BufferUsage.Storage);
    public GpuBuffer<uint> BucketCounts { get; } = Storage(BufferUsage.Storage | BufferUsage.Indirect);

    /// <summary>Rebuilds the batches when the instance count changed. Returns whether it did.</summary>
    public bool Update(ICommandList commands, GpuScene scene, MeshPool pool, MaterialTable materials, bool transparent)
    {
        // ponytail: instances never change mesh or material after AddInstance, so the count is the only trigger.
        if (scene.InstanceCount == _builtInstances) return false;
        _builtInstances = scene.InstanceCount;
        InstanceCount = scene.InstanceCount;

        var meshCount = Math.Max(1, pool.Meshes.Count);
        var keyCount = Buckets.Length * meshCount;
        var meshIds = scene.MeshIndices;
        var materialIds = scene.MaterialIndices;
        var keys = new int[meshIds.Length];
        var keySizes = new int[keyCount];
        for (var i = 0; i < meshIds.Length; i++)
        {
            var bucket = transparent || materialIds[i] >= materials.Count ||
                         materials[(int)materialIds[i]].AlphaMode != MaterialAlphaMode.Mask ? 0 : 1;
            keys[i] = bucket * meshCount + (int)meshIds[i];
            keySizes[keys[i]]++;
        }

        var keyBatch = new int[keyCount];
        var batches = new List<uint>();
        var vertexTemplate = new List<uint>();
        var slot = 0u;
        for (var b = 0; b < Buckets.Length; b++)
        {
            var first = batches.Count / 4;
            for (var m = 0; m < meshCount; m++)
            {
                var key = b * meshCount + m;
                if (keySizes[key] == 0) continue;
                keyBatch[key] = batches.Count / 4;
                var mesh = pool.Meshes[m];
                batches.AddRange([slot, 0, mesh.FirstMeshlet, mesh.MeshletCount]);
                vertexTemplate.AddRange([mesh.IndexCount, 0, mesh.FirstIndex, mesh.FirstVertex, slot]);
                slot += (uint)keySizes[key];
            }
            Buckets[b] = (first, batches.Count / 4 - first);
        }

        var instanceBatch = new uint[meshIds.Length];
        for (var i = 0; i < instanceBatch.Length; i++) instanceBatch[i] = (uint)keyBatch[keys[i]];

        BatchCount = batches.Count / 4;
        var bucketCounts = new uint[Buckets.Length];
        for (var b = 0; b < Buckets.Length; b++) bucketCounts[b] = (uint)Buckets[b].Count;

        // Empty storage buffers can't be bound, so each holds at least one element.
        InstanceBatch.SetData(instanceBatch.Length > 0 ? instanceBatch : new uint[1]);
        Batches.SetData(batches.Count > 0 ? batches.ToArray() : new uint[4]);
        VertexTemplate.SetData(vertexTemplate.Count > 0 ? vertexTemplate.ToArray() : new uint[5]);
        BucketCounts.SetData(bucketCounts);
        // Binding uploads them and sets their device addresses.
        commands.SetStorageBuffer(3, InstanceBatch, writable: false);
        commands.SetStorageBuffer(4, Batches, writable: false);
        commands.SetStorageBuffer(5, BucketCounts, writable: false);
        return true;
    }

    private static GpuBuffer<uint> Storage(BufferUsage usage) => new(usage) { Placement = MemoryPlacement.DeviceMapped };

    public void Dispose()
    {
        InstanceBatch.Dispose();
        Batches.Dispose();
        VertexTemplate.Dispose();
        BucketCounts.Dispose();
    }
}
