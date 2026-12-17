using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Scene;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

/// <summary>
///     A scene's instances grouped into batches: one mesh within one bucket (opaque, alpha-tested or blended), in
///     bucket order. Each batch owns a run of instance ID slots, one for every instance that can draw its mesh:
///     its own instances, and those of the meshes it is a level of detail for. A batch record holds its first
///     slot, its next level's batch plus one (0 for none), its first meshlet and its meshlet count.
/// </summary>
internal sealed class SceneBatches(int bucketCount) : IDisposable
{
    public const int VertexCommandWords = 5;
    public const int MeshCommandWords = 3;

    private GpuScene? _builtScene;
    private long _builtStructureVersion = -1;
    private int _builtLodVersion = -1;

    public int BatchCount { get; private set; }
    public int InstanceCount { get; private set; }

    /// <summary>Instance ID slots over every batch, at least <see cref="InstanceCount" />.</summary>
    public int SlotCount { get; private set; }

    public (int First, int Count)[] Buckets { get; } = new (int, int)[bucketCount];
    public GpuBuffer<uint> InstanceBatch { get; } = Storage<uint>(BufferUsage.Storage);
    public GpuBuffer<uint> Batches { get; } = Storage<uint>(BufferUsage.Storage);

    /// <summary>Per batch, the smallest screen size its mesh draws at before its next level takes over; 0 for none.</summary>
    public GpuBuffer<float> LodSizes { get; } = Storage<float>(BufferUsage.Storage);

    public GpuBuffer<uint> VertexTemplate { get; } = Storage<uint>(BufferUsage.Storage);
    public GpuBuffer<uint> BucketCounts { get; } = Storage<uint>(BufferUsage.Storage | BufferUsage.Indirect);

    /// <summary>Rebuilds the batches when the scene or its instance structure changed. Returns whether it did.</summary>
    public bool Update(ICommandList commands, GpuScene scene, MeshPool pool, MaterialTable materials, MeshLods lods, bool transparent)
    {
        if (ReferenceEquals(scene, _builtScene)
            && scene.StructureVersion == _builtStructureVersion
            && lods.Version == _builtLodVersion) return false;
        _builtScene = scene;
        _builtStructureVersion = scene.StructureVersion;
        _builtLodVersion = lods.Version;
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
            // Every level the instance can draw needs a slot for it.
            var mesh = (int)meshIds[i];
            for (var level = 0; level < MeshLods.MaxChain; level++)
            {
                keySizes[bucket * meshCount + mesh]++;
                if (!lods.TryGetNext(mesh, out mesh, out _)) break;
            }
        }

        var keyBatch = new int[keyCount];
        var batches = new List<uint>();
        var lodSizes = new List<float>();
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
                lodSizes.Add(0f);
                vertexTemplate.AddRange([mesh.IndexCount, 0, mesh.FirstIndex, mesh.FirstVertex, slot]);
                slot += (uint)keySizes[key];
            }
            Buckets[b] = (first, batches.Count / 4 - first);
        }

        // Each batch points at its next level's batch in the same bucket, which the loop above made.
        for (var key = 0; key < keyCount; key++)
        {
            if (keySizes[key] == 0 || !lods.TryGetNext(key % meshCount, out var next, out var minScreenSize)) continue;
            var batch = keyBatch[key];
            batches[batch * 4 + 1] = (uint)keyBatch[key - key % meshCount + next] + 1;
            lodSizes[batch] = minScreenSize;
        }

        var instanceBatch = new uint[meshIds.Length];
        for (var i = 0; i < instanceBatch.Length; i++) instanceBatch[i] = (uint)keyBatch[keys[i]];

        BatchCount = batches.Count / 4;
        SlotCount = (int)slot;
        var bucketCounts = new uint[Buckets.Length];
        for (var b = 0; b < Buckets.Length; b++) bucketCounts[b] = (uint)Buckets[b].Count;

        // Empty storage buffers can't be bound, so each holds at least one element.
        InstanceBatch.SetData(instanceBatch.Length > 0 ? instanceBatch : new uint[1]);
        Batches.SetData(batches.Count > 0 ? batches.ToArray() : new uint[4]);
        LodSizes.SetData(lodSizes.Count > 0 ? lodSizes.ToArray() : new float[1]);
        VertexTemplate.SetData(vertexTemplate.Count > 0 ? vertexTemplate.ToArray() : new uint[5]);
        BucketCounts.SetData(bucketCounts);
        // Binding uploads them and sets their device addresses.
        commands.SetStorageBuffer(3, InstanceBatch, writable: false);
        commands.SetStorageBuffer(4, Batches, writable: false);
        commands.SetStorageBuffer(5, BucketCounts, writable: false);
        commands.SetStorageBuffer(6, LodSizes, writable: false);
        return true;
    }

    private static GpuBuffer<T> Storage<T>(BufferUsage usage) where T : unmanaged =>
        new(usage) { Placement = MemoryPlacement.DeviceMapped };

    public void Dispose()
    {
        InstanceBatch.Dispose();
        Batches.Dispose();
        LodSizes.Dispose();
        VertexTemplate.Dispose();
        BucketCounts.Dispose();
    }
}
